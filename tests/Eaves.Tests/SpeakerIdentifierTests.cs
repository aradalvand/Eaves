using Eaves.Core.Audio;
using Eaves.Core.Models;
using Eaves.Core.Speakers;
using Eaves.Core.Transcript;
using Xunit;
using Xunit.Abstractions;

namespace Eaves.Tests;

public sealed class SpeakerIdentifierTests(ITestOutputHelper output)
{
    private static string ResolveTestModelsRoot() =>
        Environment.GetEnvironmentVariable("EAVES_TEST_MODELS_DIR")
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Eaves",
            "models");

    private static string? ResolveSpeakerModelPath()
    {
        string? envPath = Environment.GetEnvironmentVariable("EAVES_TEST_SPEAKER_MODEL");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
            return envPath;

        return new ModelManager(ResolveTestModelsRoot()).ResolveInstalledSpeakerModel();
    }

    private static float[] LoadWav16k(string wavPath)
    {
        byte[] all = File.ReadAllBytes(wavPath);
        int channels = BitConverter.ToInt16(all, 22);
        int sampleRate = BitConverter.ToInt32(all, 24);
        int bitsPerSample = BitConverter.ToInt16(all, 34);

        int dataOffset = 44;
        int dataSize = all.Length - 44;
        for (int i = 12; i < all.Length - 8; i++)
        {
            if (all[i] == 'd' && all[i + 1] == 'a' && all[i + 2] == 't' && all[i + 3] == 'a')
            {
                dataSize = BitConverter.ToInt32(all, i + 4);
                dataOffset = i + 8;
                break;
            }
        }

        int len = Math.Min(dataSize, all.Length - dataOffset);
        var enc = bitsPerSample == 16 ? AudioEncodingKind.Pcm16 : AudioEncodingKind.IeeeFloat32;
        var resampler = new AudioResampler();
        return resampler.Process(all.AsSpan(dataOffset, len), new AudioSampleFormat(sampleRate, channels, enc)).Samples;
    }

    [Fact]
    public void TranscriptStoreFormatsMultiSpeakerSystemEntriesCleanly()
    {
        var store = new TranscriptStore();
        store.CommitFinal(AudioSourceKind.System, "Did you review the PR?", speakerNumber: 1, speakerLabel: "Speaker 1");
        store.CommitFinal(AudioSourceKind.Microphone, "Yes, looks great.");
        store.CommitFinal(AudioSourceKind.System, "I will merge it now.", speakerNumber: 2, speakerLabel: "Speaker 2");

        var (text, count) = store.GetCopyText(TranscriptCopyMode.All);
        Assert.Equal(3, count);
        Assert.Equal(
            $"Speaker 1: \"Did you review the PR?\"{Environment.NewLine}You: \"Yes, looks great.\"{Environment.NewLine}Speaker 2: \"I will merge it now.\"",
            text);
    }

    [Fact]
    public async Task RealWeSpeakerModelDistinguishesMultipleSystemVoicesAccurately()
    {
        string? speakerModel = ResolveSpeakerModelPath();
        var modelsRoot = ResolveTestModelsRoot();
        var nemoFiles = new ModelManager(modelsRoot).ResolveInstalledModel(AsrModelCatalog.FindOrDefault("nemo-fastconformer-80ms-int8"));
        var krokoFiles = new ModelManager(modelsRoot).ResolveInstalledModel(AsrModelCatalog.FindOrDefault("kroko-zipformer-en"));

        if (speakerModel is null || nemoFiles is null || krokoFiles is null)
        {
            output.WriteLine("Skipping live WeSpeaker multi-voice test: models not pre-cached.");
            return;
        }

        float[] speakerAFull = LoadWav16k(Path.Combine(nemoFiles.DirectoryPath, "test_wavs", "0.wav"));
        float[] speakerA1 = speakerAFull[..(speakerAFull.Length / 2)];
        float[] speakerA2 = speakerAFull[(speakerAFull.Length / 2)..];
        float[] speakerB = LoadWav16k(Path.Combine(nemoFiles.DirectoryPath, "test_wavs", "1.wav"))[..48000];
        float[] speakerC = LoadWav16k(Path.Combine(krokoFiles.DirectoryPath, "test_wavs", "0.wav"));

        using var identifier = new SherpaSpeakerIdentifier { SimilarityThreshold = 0.48f };
        await identifier.LoadModelAsync(speakerModel, numThreads: 2);

        var idA1 = identifier.Identify(speakerA1, allowNewSpeaker: true);
        var idB = identifier.Identify(speakerB, allowNewSpeaker: true);
        var idA2 = identifier.Identify(speakerA2, allowNewSpeaker: true);
        var idC = identifier.Identify(speakerC, allowNewSpeaker: true);

        Assert.NotNull(idA1);
        Assert.NotNull(idB);
        Assert.NotNull(idA2);
        Assert.NotNull(idC);

        output.WriteLine($"A1={idA1}, B={idB}, A2={idA2}, C={idC}, total={identifier.DiscoveredSpeakerCount}");

        Assert.Equal(1, idA1!.Value.Number);
        Assert.Equal(2, idB!.Value.Number);
        Assert.Equal(1, idA2!.Value.Number); // Same speaker A recognized again!
        Assert.Equal(3, idC!.Value.Number);  // Distinct third voice!
        Assert.Equal(3, identifier.DiscoveredSpeakerCount);

        identifier.ResetSession();
        Assert.Equal(0, identifier.DiscoveredSpeakerCount);
    }

    private sealed class ScriptedAudioSource(AudioSourceKind kind) : IAudioCaptureSource
    {
        public AudioSourceKind SourceKind { get; } = kind;
        public string ActiveDeviceName => "Scripted";
        public bool IsCapturing { get; private set; }
        public event EventHandler<AudioChunkEventArgs>? AudioChunkAvailable;
#pragma warning disable CS0067
        public event EventHandler<string>? CaptureError;
#pragma warning restore CS0067
        public void Start(string? deviceId = null) => IsCapturing = true;
        public void Stop() => IsCapturing = false;
        public void Push(float[] samples16k, float rms) =>
            AudioChunkAvailable?.Invoke(this, new AudioChunkEventArgs(SourceKind, samples16k, rms, DateTimeOffset.UtcNow));
        public void Dispose() => Stop();
    }

    [Fact]
    public async Task RealParakeetUnified560msWithWeSpeakerDistinguishesVoicesAcrossShortAndUnpunctuatedPauses()
    {
        string? speakerModel = ResolveSpeakerModelPath();
        var modelsRoot = ResolveTestModelsRoot();
        var mm = new ModelManager(modelsRoot);
        var parakeet = mm.ResolveInstalledModel(AsrModelCatalog.FindOrDefault("parakeet-unified-en-0.6b-560ms-int8"));
        var nemoFiles = mm.ResolveInstalledModel(AsrModelCatalog.FindOrDefault("nemo-fastconformer-80ms-int8"));
        var krokoFiles = mm.ResolveInstalledModel(AsrModelCatalog.FindOrDefault("kroko-zipformer-en"));
        if (speakerModel is null || parakeet is null || nemoFiles is null || krokoFiles is null)
        {
            output.WriteLine("Skipping: models missing");
            return;
        }

        float[] spkA = LoadWav16k(Path.Combine(nemoFiles.DirectoryPath, "test_wavs", "0.wav"));
        float[] spkB = LoadWav16k(Path.Combine(nemoFiles.DirectoryPath, "test_wavs", "1.wav"))[..64000];
        float[] spkC = LoadWav16k(Path.Combine(krokoFiles.DirectoryPath, "test_wavs", "0.wav"));

        using var engine = new Eaves.Core.Transcription.SherpaStreamingEngine();
        await engine.LoadModelAsync(parakeet, numThreads: 4, endpointTrailingSilenceSeconds: 0.85f, computeDevice: Eaves.Core.Settings.ComputeDevicePreference.Cpu);
        using var identifier = new SherpaSpeakerIdentifier { SimilarityThreshold = 0.48f };
        await identifier.LoadModelAsync(speakerModel, numThreads: 2);

        var store = new TranscriptStore();
        store.EntryFinalized += (_, e) => output.WriteLine($"FINAL id={e.Id} spk={e.SpeakerLabel ?? "SYS"} text=\"{e.Text}\"");
        store.EntryUpdated += (_, e) => output.WriteLine($"UPDATED id={e.Id} spk={e.SpeakerLabel ?? "SYS"} text=\"{e.Text}\"");

        var sys = new ScriptedAudioSource(AudioSourceKind.System);
        var mic = new ScriptedAudioSource(AudioSourceKind.Microphone);
        await using var coord = new Eaves.Core.Transcription.DualTranscriptionCoordinator(engine, sys, mic, store, identifier);
        coord.DistinguishSystemSpeakers = true;
        coord.ConfigureSources(systemEnabled: true, systemDeviceId: null, micEnabled: false, micDeviceId: null);

        void Feed(float[] wav, double pauseSec)
        {
            int silence = (int)(pauseSec * 16000);
            var combined = new float[wav.Length + silence];
            Array.Copy(wav, combined, wav.Length);
            for (int pos = 0; pos < combined.Length; pos += 1280)
            {
                int n = Math.Min(1280, combined.Length - pos);
                var slice = combined.AsSpan(pos, n).ToArray();
                double sq = 0;
                for (int i = 0; i < n; i++) sq += slice[i] * slice[i];
                sys.Push(slice, MathF.Sqrt((float)(sq / n)));
            }
        }

        async Task WaitForFinalKeyword(string keyword)
        {
            var deadline = DateTime.UtcNow.AddSeconds(70);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(300);
                var snap = store.GetSnapshot(includePartials: true);
                if (snap.Count > 0
                    && snap.All(e => e.IsFinal)
                    && snap.Any(e => e.Text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    && snap.All(e => e.SpeakerNumber is > 0))
                {
                    await Task.Delay(300);
                    return;
                }
            }
        }

        output.WriteLine("=== CASE 1: 3 distinct speakers with 0.4s conversational pauses (even without periods!) ===");
        Feed(spkA, 0.4);
        Feed(spkB, 0.4);
        Feed(spkC, 2.6);
        await WaitForFinalKeyword("country");

        var snap1 = store.GetSnapshot(includePartials: true);
        output.WriteLine($"CASE 1 snapshot ({snap1.Count} entries, discovered={coord.DiscoveredSpeakerCount}):");
        foreach (var e in snap1)
            output.WriteLine($"  id={e.Id} final={e.IsFinal} spk={e.SpeakerLabel ?? "SYS"} text=\"{e.Text}\"");

        Assert.Equal(3, snap1.Count);
        Assert.Equal(3, coord.DiscoveredSpeakerCount);
        Assert.Equal(1, snap1[0].SpeakerNumber);
        Assert.Equal(2, snap1[1].SpeakerNumber);
        Assert.Equal(3, snap1[2].SpeakerNumber);
        Assert.All(snap1, e => Assert.True(e.IsFinal));

        output.WriteLine("=== CASE 2: Same speaker pausing 0.5s mid-sentence MUST stay on one line ===");
        coord.ResetTranscriptionState();
        store.Clear();
        float[] spkA1 = spkA[..(spkA.Length / 2)];
        float[] spkA2 = spkA[(spkA.Length / 2)..];
        Feed(spkA1, 0.5);
        Feed(spkA2, 2.6);
        await WaitForFinalKeyword("brothels");

        var snap2 = store.GetSnapshot(includePartials: true);
        output.WriteLine($"CASE 2 snapshot ({snap2.Count} entries, discovered={coord.DiscoveredSpeakerCount}):");
        foreach (var e in snap2)
            output.WriteLine($"  id={e.Id} final={e.IsFinal} spk={e.SpeakerLabel ?? "SYS"} text=\"{e.Text}\"");

        Assert.Single(snap2);
        Assert.Equal(1, coord.DiscoveredSpeakerCount);
        Assert.Equal(1, snap2[0].SpeakerNumber);
        Assert.True(snap2[0].IsFinal);
    }
}
