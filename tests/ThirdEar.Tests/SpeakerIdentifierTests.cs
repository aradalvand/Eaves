using ThirdEar.Core.Audio;
using ThirdEar.Core.Models;
using ThirdEar.Core.Speakers;
using ThirdEar.Core.Transcript;
using Xunit;
using Xunit.Abstractions;

namespace ThirdEar.Tests;

public sealed class SpeakerIdentifierTests(ITestOutputHelper output)
{
    private static string ResolveTestModelsRoot() =>
        Environment.GetEnvironmentVariable("THIRDEAR_TEST_MODELS_DIR")
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ThirdEar",
            "models");

    private static string? ResolveSpeakerModelPath()
    {
        string? envPath = Environment.GetEnvironmentVariable("THIRDEAR_TEST_SPEAKER_MODEL");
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
}
