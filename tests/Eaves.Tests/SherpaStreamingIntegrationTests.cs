using System.Diagnostics;
using Eaves.Core.Audio;
using Eaves.Core.Models;
using Eaves.Core.Transcript;
using Eaves.Core.Transcription;
using Xunit;
using Xunit.Abstractions;

namespace Eaves.Tests;

public sealed class SherpaStreamingIntegrationTests(ITestOutputHelper output)
{
    private static string ResolveTestModelsRoot() =>
        Environment.GetEnvironmentVariable("EAVES_TEST_MODELS_DIR")
        ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Eaves",
            "models");

    private static (byte[] PcmBytes, AudioSampleFormat Format, double DurationSeconds) LoadWav(string wavPath)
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
        var pcm = new byte[len];
        Array.Copy(all, dataOffset, pcm, 0, len);

        var enc = bitsPerSample switch
        {
            16 => AudioEncodingKind.Pcm16,
            24 => AudioEncodingKind.Pcm24,
            32 => AudioEncodingKind.IeeeFloat32,
            _ => AudioEncodingKind.Pcm16
        };
        var fmt = new AudioSampleFormat(sampleRate, channels, enc);
        double duration = (double)len / (fmt.BlockAlign * sampleRate);
        return (pcm, fmt, duration);
    }

    [Fact]
    public async Task RealNemo80msModelTranscribesSimultaneousSystemAndMicStreamsFasterThanRealTime()
    {
        var manager = new ModelManager(ResolveTestModelsRoot());
        var nemoModel = AsrModelCatalog.FindOrDefault("nemo-fastconformer-80ms-int8");
        var files = manager.ResolveInstalledModel(nemoModel);
        if (files is null)
        {
            output.WriteLine("Skipping live NeMo 80ms test: model not pre-cached in scratch.");
            return;
        }

        // Also test auto-detection on the same folder
        var detected = ModelManager.TryDetectCustomModel(files.DirectoryPath);
        Assert.NotNull(detected);
        Assert.Equal(AsrModelArchitecture.NemoCtc, detected!.Architecture);

        string wav0 = Path.Combine(files.DirectoryPath, "test_wavs", "0.wav");
        string wav1 = Path.Combine(files.DirectoryPath, "test_wavs", "1.wav");
        Assert.True(File.Exists(wav0) && File.Exists(wav1));

        var (pcmSys, fmtSys, durSys) = LoadWav(wav0);
        var (pcmMic, fmtMic, durMic) = LoadWav(wav1);

        using var engine = new SherpaStreamingEngine();
        var swLoad = Stopwatch.StartNew();
        await engine.LoadModelAsync(files, numThreads: 4, endpointTrailingSilenceSeconds: 0.7f);
        swLoad.Stop();
        output.WriteLine($"NeMo 80ms loaded in {swLoad.ElapsedMilliseconds} ms");

        var resamplerSys = new AudioResampler();
        var resamplerMic = new AudioResampler();
        var sysSamples = resamplerSys.Process(pcmSys, fmtSys).Samples;
        var micSamples = resamplerMic.Process(pcmMic, fmtMic).Samples;

        var sw = Stopwatch.StartNew();
        const int chunkSamples = 640; // 40 ms chunks at 16 kHz
        int maxLen = Math.Max(sysSamples.Length, micSamples.Length);
        int partialEmissions = 0;

        for (int pos = 0; pos < maxLen; pos += chunkSamples)
        {
            if (pos < sysSamples.Length)
            {
                int n = Math.Min(chunkSamples, sysSamples.Length - pos);
                var slice = new float[n];
                Array.Copy(sysSamples, pos, slice, 0, n);
                var r = engine.ProcessAudio(AudioSourceKind.System, slice);
                if (r.HasTextChanged) partialEmissions++;
            }

            if (pos < micSamples.Length)
            {
                int n = Math.Min(chunkSamples, micSamples.Length - pos);
                var slice = new float[n];
                Array.Copy(micSamples, pos, slice, 0, n);
                var r = engine.ProcessAudio(AudioSourceKind.Microphone, slice);
                if (r.HasTextChanged) partialEmissions++;
            }
        }

        string finalSys = engine.DrainFinalText(AudioSourceKind.System);
        string finalMic = engine.DrainFinalText(AudioSourceKind.Microphone);
        sw.Stop();

        double totalAudioSec = durSys + durMic;
        double rtf = sw.Elapsed.TotalSeconds / totalAudioSec;
        output.WriteLine($"System ({durSys:F2}s): \"{finalSys}\"");
        output.WriteLine($"Mic    ({durMic:F2}s): \"{finalMic}\"");
        output.WriteLine($"Dual-stream compute: {sw.ElapsedMilliseconds} ms for {totalAudioSec:F2}s combined audio => RTF={rtf:F4}, {partialEmissions} live partial updates");

        Assert.Contains("yellow lamps", finalSys, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(finalMic));
        Assert.True(char.IsUpper(finalSys[0]), "Smart post-processor should capitalize sentence start");
        Assert.True(partialEmissions > 15, $"Expected crisp incremental streaming updates, got {partialEmissions}");
        Assert.True(rtf < 0.5, $"Expected significantly faster than real-time, got RTF={rtf:F3}");
    }

    [Fact]
    public async Task RealKrokoZipformerModelProducesPunctuatedCapitalizedTranscriptAtExtremeSpeed()
    {
        var manager = new ModelManager(ResolveTestModelsRoot());
        var krokoModel = AsrModelCatalog.FindOrDefault("kroko-zipformer-en");
        var files = manager.ResolveInstalledModel(krokoModel);
        if (files is null)
        {
            output.WriteLine("Skipping live Kroko test: model not pre-cached in scratch.");
            return;
        }

        var detected = ModelManager.TryDetectCustomModel(files.DirectoryPath);
        Assert.NotNull(detected);
        Assert.Equal(AsrModelArchitecture.Transducer, detected!.Architecture);
        Assert.True(detected.HasNativePunctuationAndCasing);

        string wav0 = Path.Combine(files.DirectoryPath, "test_wavs", "0.wav");
        var (pcm, fmt, dur) = LoadWav(wav0);

        using var engine = new SherpaStreamingEngine();
        await engine.LoadModelAsync(files, numThreads: 4, endpointTrailingSilenceSeconds: 0.8f);

        // Resample 24 kHz WAV -> 16 kHz via our AudioResampler
        var resampler = new AudioResampler();
        var samples16k = resampler.Process(pcm, fmt).Samples;

        var sw = Stopwatch.StartNew();
        const int chunkSamples = 1600; // 100 ms chunks
        var segments = new List<string>();
        for (int pos = 0; pos < samples16k.Length; pos += chunkSamples)
        {
            int n = Math.Min(chunkSamples, samples16k.Length - pos);
            var slice = new float[n];
            Array.Copy(samples16k, pos, slice, 0, n);
            var step = engine.ProcessAudio(AudioSourceKind.Microphone, slice);
            if (step.IsEndpoint && !string.IsNullOrWhiteSpace(step.Text))
                segments.Add(step.Text);
        }

        string drained = engine.DrainFinalText(AudioSourceKind.Microphone);
        if (!string.IsNullOrWhiteSpace(drained))
            segments.Add(drained);
        string final = string.Join(" ", segments);
        sw.Stop();

        double rtf = sw.Elapsed.TotalSeconds / dur;
        output.WriteLine($"Kroko ({dur:F2}s -> {sw.ElapsedMilliseconds}ms, RTF={rtf:F4}): \"{final}\"");

        Assert.Contains("Ask not what your", final, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("country can do for you.", final, StringComparison.OrdinalIgnoreCase);
        Assert.True(rtf < 0.15, $"Expected blazing fast RTF for Kroko, got {rtf:F4}");
    }

    [Fact]
    public async Task RealParakeetTdtV2WithSileroVadStreamsPreviewsAndFinalizesPunctuatedSentencesEvenAtLowVolume()
    {
        var modelsRoot = ResolveTestModelsRoot();
        var manager = new ModelManager(modelsRoot);
        var parakeet = AsrModelCatalog.FindOrDefault("parakeet-tdt-0.6b-v2-int8");
        var files = manager.ResolveInstalledModel(parakeet);

        string vadCandidate = Path.Combine(modelsRoot, "silero_vad.onnx");
        if (files is not null && string.IsNullOrEmpty(files.SileroVadPath) && File.Exists(vadCandidate))
            files = files with { SileroVadPath = vadCandidate };

        if (files is null || string.IsNullOrEmpty(files.SileroVadPath) || !File.Exists(files.SileroVadPath))
        {
            output.WriteLine("Skipping live Parakeet TDT v2 + Silero VAD test: model not pre-cached.");
            return;
        }

        string wav0 = Path.Combine(files.DirectoryPath, "test_wavs", "0.wav");
        var (pcm, fmt, dur) = LoadWav(wav0);

        // Simulate quiet 6% volume Teams audio -> feed through our Speech AGC resampler!
        var quietPcm = new byte[pcm.Length];
        for (int i = 0; i + 1 < pcm.Length; i += 2)
        {
            short s = (short)(BitConverter.ToInt16(pcm, i) * 0.06f);
            BitConverter.TryWriteBytes(quietPcm.AsSpan(i, 2), s);
        }

        var resampler = new AudioResampler { EnableAutoGain = true };
        var samples16k = resampler.Process(quietPcm, fmt).Samples;

        // Append 1.0s trailing silence so Silero VAD naturally finalizes the speech segments
        var padded = new float[samples16k.Length + 16000];
        Array.Copy(samples16k, padded, samples16k.Length);

        using var engine = new SherpaStreamingEngine();
        await engine.LoadModelAsync(files, numThreads: 4, endpointTrailingSilenceSeconds: 0.7f);
        Assert.True(engine.UsesInternalVad);

        var sw = Stopwatch.StartNew();
        const int chunkSamples = 1280; // 80 ms chunks (matching WasapiCaptureSource!)
        int previews = 0;
        var finals = new List<string>();

        for (int pos = 0; pos < padded.Length; pos += chunkSamples)
        {
            int n = Math.Min(chunkSamples, padded.Length - pos);
            var slice = new float[n];
            Array.Copy(padded, pos, slice, 0, n);
            var step = engine.ProcessAudio(AudioSourceKind.System, slice);
            if (step.IsEndpoint && !string.IsNullOrWhiteSpace(step.Text))
                finals.Add(step.Text);
            else if (step.HasTextChanged && !string.IsNullOrWhiteSpace(step.Text))
                previews++;
        }

        string drained = engine.DrainFinalText(AudioSourceKind.System);
        if (!string.IsNullOrWhiteSpace(drained))
            finals.Add(drained);
        sw.Stop();

        string combined = string.Join(" ", finals);
        output.WriteLine($"Parakeet TDT v2 + Silero VAD @ 6% vol ({dur:F2}s -> {sw.ElapsedMilliseconds}ms, {previews} live previews, {finals.Count} final segments): \"{combined}\"");

        Assert.True(previews >= 2, $"Expected live rolling previews while speaking, got {previews}");
        Assert.Contains("turning away her eyes", combined, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("old portrait", combined, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RealNemotron560msPreservesIsolatedFirstWordBeforeAndAfterLongSilence()
    {
        var manager = new ModelManager(ResolveTestModelsRoot());
        var nemotron = AsrModelCatalog.FindOrDefault("nemotron-speech-0.6b-560ms-int8");
        var files = manager.ResolveInstalledModel(nemotron);
        if (files is null)
        {
            output.WriteLine("Skipping live Nemotron 560ms test: model not pre-cached in scratch.");
            return;
        }

        string wav0 = Path.Combine(files.DirectoryPath, "test_wavs", "0.wav");
        var (pcm, fmt, _) = LoadWav(wav0);
        var resampler = new AudioResampler { EnableAutoGain = false };
        var wav = resampler.Process(pcm, fmt).Samples;

        // Split into isolated word-1 ("After", 0.45s) + remainder ("early nightfall...")
        int speechStart = (int)(0.37 * 16000);
        int w1Len = (int)(0.45 * 16000);
        var word1 = wav.AsSpan(speechStart, w1Len).ToArray();
        var rest = wav.AsSpan(speechStart + w1Len).ToArray();

        using var engine = new SherpaStreamingEngine();
        await engine.LoadModelAsync(files, numThreads: 4, endpointTrailingSilenceSeconds: 0.85f);

        // Test the exact two timings that previously wiped out "After" (Rule1 at 2.1s) and "Early" (Rule2 at 0.8s gap)
        foreach (var (leadSec, gapSec) in new[] { (2.1, 0.8), (2.0, 1.5) })
        {
            engine.ResetStream(AudioSourceKind.Microphone);
            var rng = new Random(7);
            int sLead = (int)(leadSec * 16000);
            int sGap = (int)(gapSec * 16000);
            int sTail = 32000;
            var seq = new float[sLead + word1.Length + sGap + rest.Length + sTail];
            for (int i = 0; i < seq.Length; i++)
                seq[i] = (float)(rng.NextDouble() * 2 - 1) * 0.002f; // Realistic ambient mic floor
            for (int i = 0; i < word1.Length; i++) seq[sLead + i] += word1[i];
            for (int i = 0; i < rest.Length; i++) seq[sLead + word1.Length + sGap + i] += rest[i];

            var finals = new List<string>();
            for (int pos = 0; pos < seq.Length; pos += 1280)
            {
                int n = Math.Min(1280, seq.Length - pos);
                var slice = new float[n];
                Array.Copy(seq, pos, slice, 0, n);
                var step = engine.ProcessAudio(AudioSourceKind.Microphone, slice);
                if (step.IsEndpoint && !string.IsNullOrWhiteSpace(step.Text))
                    finals.Add(step.Text);
            }

            string drained = engine.DrainFinalText(AudioSourceKind.Microphone);
            if (!string.IsNullOrWhiteSpace(drained))
                finals.Add(drained);

            string combined = string.Join(" | ", finals);
            output.WriteLine($"Nemotron 560ms (lead={leadSec:F1}s, gap={gapSec:F1}s): \"{combined}\"");

            Assert.Contains("After", combined, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("early", combined, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("yellow lamps", combined, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task RealNemotron560msNeverDropsOpeningWordsAcrossLineItemBoundaries()
    {
        var manager = new ModelManager(ResolveTestModelsRoot());
        var nemotron = AsrModelCatalog.FindOrDefault("nemotron-speech-0.6b-560ms-int8");
        var files = manager.ResolveInstalledModel(nemotron);
        if (files is null)
        {
            output.WriteLine("Skipping live Nemotron boundary test: model not pre-cached in scratch.");
            return;
        }

        static float[] TrimSilence(float[] x)
        {
            int s = 0, e = x.Length - 1;
            while (s < e && MathF.Abs(x[s]) < 0.015f) s++;
            while (e > s && MathF.Abs(x[e]) < 0.015f) e--;
            s = Math.Max(0, s - 800);
            e = Math.Min(x.Length - 1, e + 800);
            return x.AsSpan(s, e - s + 1).ToArray();
        }

        var r0 = new AudioResampler { EnableAutoGain = false };
        var (p0, f0, _) = LoadWav(Path.Combine(files.DirectoryPath, "test_wavs", "0.wav"));
        var s0 = TrimSilence(r0.Process(p0, f0).Samples);

        var r1 = new AudioResampler { EnableAutoGain = false };
        var (p1, f1, _) = LoadWav(Path.Combine(files.DirectoryPath, "test_wavs", "1.wav"));
        var s1 = TrimSilence(r1.Process(p1, f1).Samples);

        // 4 turns separated by natural line-item pauses, including soft 20% and 15% opening words + ambient noise + AGC
        var rng = new Random(99);
        var turns = new (float[] Audio, float Scale, double PauseAfterSec)[]
        {
            (s0, 0.80f, 0.95),
            (s1, 0.70f, 1.15),
            (s0, 0.20f, 1.40),
            (s1, 0.15f, 2.00)
        };

        int totalLen = 16000 + turns.Sum(t => t.Audio.Length + (int)(t.PauseAfterSec * 16000));
        var convo = new float[totalLen];
        for (int i = 0; i < totalLen; i++)
            convo[i] = (float)(rng.NextDouble() * 2 - 1) * 0.004f;

        int cursor = 16000;
        foreach (var t in turns)
        {
            for (int i = 0; i < t.Audio.Length; i++) convo[cursor + i] += t.Audio[i] * t.Scale;
            cursor += t.Audio.Length + (int)(t.PauseAfterSec * 16000);
        }

        var agc = new SpeechGainNormalizer(AudioSourceKind.Microphone);
        for (int pos = 0; pos < convo.Length; pos += 1280)
        {
            int n = Math.Min(1280, convo.Length - pos);
            var sp = convo.AsSpan(pos, n);
            double sq = 0;
            for (int i = 0; i < n; i++) sq += sp[i] * sp[i];
            agc.ProcessInPlace(sp, MathF.Sqrt((float)(sq / n)), 16000);
        }

        using var engine = new SherpaStreamingEngine();
        await engine.LoadModelAsync(files, numThreads: 4, endpointTrailingSilenceSeconds: 0.85f);

        static int CountAlnum(string s)
        {
            int c = 0;
            for (int i = 0; i < s.Length; i++)
                if (char.IsLetterOrDigit(s[i])) c++;
            return c;
        }

        var lines = new List<string>();
        int displayedPartialAlnum = 0;
        for (int pos = 0; pos < convo.Length; pos += 1280)
        {
            int n = Math.Min(1280, convo.Length - pos);
            var slice = convo.AsSpan(pos, n).ToArray();
            var step = engine.ProcessAudio(AudioSourceKind.Microphone, slice);
            if (step.IsEndpoint)
            {
                if (!string.IsNullOrWhiteSpace(step.Text))
                {
                    // Zero-jump invariant: already-displayed words on the current line must never jump to the next line
                    Assert.True(
                        CountAlnum(step.Text) >= displayedPartialAlnum,
                        $"Endpoint yanked already-displayed text to next line: committed=\"{step.Text}\" next=\"{step.NextPartialText}\"");
                    lines.Add(step.Text);
                }

                displayedPartialAlnum = string.IsNullOrWhiteSpace(step.NextPartialText)
                    ? 0
                    : CountAlnum(step.NextPartialText);
            }
            else if (!string.IsNullOrWhiteSpace(step.Text))
            {
                displayedPartialAlnum = Math.Max(displayedPartialAlnum, CountAlnum(step.Text));
            }
        }

        string tail = engine.DrainFinalText(AudioSourceKind.Microphone);
        if (!string.IsNullOrWhiteSpace(tail))
            lines.Add(tail);

        for (int i = 0; i < lines.Count; i++)
            output.WriteLine($"Line {i + 1}: \"{lines[i]}\"");

        string all = string.Join(" ", lines);
        int afterCount = all.Split("after", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length - 1;
        int godCount = all.Split("god", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length - 1;
        // Count case-insensitive occurrences cleanly
        afterCount = System.Text.RegularExpressions.Regex.Matches(all, @"\bafter\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count;
        godCount = System.Text.RegularExpressions.Regex.Matches(all, @"\bgod\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count;

        Assert.True(lines.Count >= 3, $"Expected separate line items at sentence boundaries, got {lines.Count}");
        Assert.Equal(2, afterCount);
        Assert.Equal(2, godCount);
        Assert.All(lines, l => Assert.True(char.IsLetterOrDigit(l[0]), $"Line should not begin with stray punctuation: \"{l}\""));
        // Every auto-committed line (before final DrainFinalText) must end on sentence-ending punctuation
        for (int i = 0; i < lines.Count - 1; i++)
            Assert.True(TextPostProcessor.EndsWithSentencePunctuation(lines[i]), $"Mid-sentence line break should not occur on punctuated model: \"{lines[i]}\"");
    }

    [Fact]
    public async Task RealNemotronModelsRecoverColdStartLookaheadTrailingWordPostHumAnd10msAgcShortWords()
    {
        var modelsRoot = ResolveTestModelsRoot();
        var manager = new ModelManager(modelsRoot);
        var files560 = manager.ResolveInstalledModel(AsrModelCatalog.FindOrDefault("nemotron-speech-0.6b-560ms-int8"));
        if (files560 is null)
        {
            output.WriteLine("Skipping live Nemotron missed-speech regression test: 560ms model not pre-cached.");
            return;
        }

        var (p0, f0, _) = LoadWav(Path.Combine(files560.DirectoryPath, "test_wavs", "0.wav"));
        var wav0 = new AudioResampler { EnableAutoGain = false }.Process(p0, f0).Samples;

        static float ComputeRms(ReadOnlySpan<float> x)
        {
            double sq = 0;
            for (int i = 0; i < x.Length; i++) sq += x[i] * x[i];
            return x.Length > 0 ? MathF.Sqrt((float)(sq / x.Length)) : 0f;
        }

        static float[] ScaleToRms(float[] x, float targetRms)
        {
            float g = targetRms / MathF.Max(1e-7f, ComputeRms(x));
            var y = new float[x.Length];
            for (int i = 0; i < x.Length; i++) y[i] = Math.Clamp(x[i] * g, -0.98f, 0.98f);
            return y;
        }

        static byte[] Mono16kTo48kStereoFloatBytes(float[] mono16k)
        {
            var stereo = new float[mono16k.Length * 3 * 2];
            for (int i = 0; i < mono16k.Length; i++)
            {
                float a = mono16k[i];
                float b = i + 1 < mono16k.Length ? mono16k[i + 1] : a;
                int idx = i * 6;
                stereo[idx] = a; stereo[idx + 1] = a;
                stereo[idx + 2] = a + (b - a) / 3f; stereo[idx + 3] = stereo[idx + 2];
                stereo[idx + 4] = a + (b - a) * (2f / 3f); stereo[idx + 5] = stereo[idx + 4];
            }
            return System.Runtime.InteropServices.MemoryMarshal.AsBytes(stereo.AsSpan()).ToArray();
        }

        var wordAfter = wav0.AsSpan((int)(0.36 * 16000), (int)(0.42 * 16000)).ToArray();
        var wordYellow = wav0.AsSpan((int)(1.98 * 16000), (int)(0.40 * 16000)).ToArray();
        int sStart = 0, sEnd = wav0.Length - 1;
        while (sStart < sEnd && MathF.Abs(wav0[sStart]) < 0.012f) sStart++;
        while (sEnd > sStart && MathF.Abs(wav0[sEnd]) < 0.012f) sEnd--;
        var s0 = wav0.AsSpan(Math.Max(0, sStart - 480), Math.Min(wav0.Length, sEnd + 480) - Math.Max(0, sStart - 480)).ToArray();

        using var engine = new SherpaStreamingEngine();
        await engine.LoadModelAsync(files560, numThreads: 4, endpointTrailingSilenceSeconds: 0.85f);

        // 1. Bug #1 (Cold-start 0 ms word followed immediately by WASAPI Loopback stop -> Watchdog flush)
        {
            var fakeSys = new InlineFakeCaptureSource(AudioSourceKind.System);
            var fakeMic = new InlineFakeCaptureSource(AudioSourceKind.Microphone);
            var store = new TranscriptStore();
            await using var coord = new DualTranscriptionCoordinator(engine, fakeSys, fakeMic, store);
            coord.ConfigureSources(true, null, false, null);

            for (int pos = 0; pos < wordAfter.Length; pos += 1280)
            {
                var chunk = new float[1280];
                Array.Copy(wordAfter, pos, chunk, 0, Math.Min(1280, wordAfter.Length - pos));
                fakeSys.Push(chunk, ComputeRms(chunk));
                await Task.Delay(10);
            }

            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline && store.GetSnapshot(includePartials: false).Count == 0)
                await Task.Delay(50);

            var snap = store.GetSnapshot(includePartials: true);
            string coldText = string.Join(" ", snap.Select(e => e.Text));
            output.WriteLine($"Cold 0ms Loopback-stop recovery: \"{coldText}\"");
            Assert.Contains("After", coldText, StringComparison.OrdinalIgnoreCase);

            // 2. Bug #3 (Line-commit while new word sits 450 ms inside 670 ms lookahead -> Loopback stops)
            store.Clear();
            coord.ResetTranscriptionState();
            var seq = new float[s0.Length + 8000 + wordAfter.Length + 7200];
            Array.Copy(s0, 0, seq, 0, s0.Length);
            Array.Copy(wordAfter, 0, seq, s0.Length + 8000, wordAfter.Length);
            for (int pos = 0; pos < seq.Length; pos += 1280)
            {
                var chunk = new float[1280];
                Array.Copy(seq, pos, chunk, 0, Math.Min(1280, seq.Length - pos));
                fakeSys.Push(chunk, ComputeRms(chunk));
                await Task.Delay(5);
            }

            deadline = DateTime.UtcNow.AddSeconds(4);
            while (DateTime.UtcNow < deadline && store.GetSnapshot(includePartials: false).Count < 2)
                await Task.Delay(50);

            var snap2 = store.GetSnapshot(includePartials: true);
            string combined2 = string.Join(" | ", snap2.Select(e => e.Text));
            output.WriteLine($"Lookahead-buffered trailing word recovery: \"{combined2}\"");
            int afterOccurrences = System.Text.RegularExpressions.Regex.Matches(
                combined2, @"\bafter\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count;
            Assert.True(afterOccurrences >= 2, $"Expected BOTH 'After' occurrences preserved across lookahead commit, got: \"{combined2}\"");
        }

        // 3. Bug #2 (10 ms WASAPI packet AGC overdrive after -55 dBFS hum must NOT erase "yellow")
        {
            engine.ResetStream(AudioSourceKind.System);
            var loudYellow = ScaleToRms(wordYellow, 0.16f);
            var rng = new Random(55);
            int lead = 16000 * 2, tail = 16000 * 2;
            var raw = new float[lead + loudYellow.Length + tail];
            float humAmp = 0.0018f * MathF.Sqrt(3f);
            for (int i = 0; i < raw.Length; i++) raw[i] = (float)(rng.NextDouble() * 2 - 1) * humAmp;
            for (int i = 0; i < loudYellow.Length; i++) raw[lead + i] = Math.Clamp(raw[lead + i] + loudYellow[i], -1f, 1f);

            byte[] b48 = Mono16kTo48kStereoFloatBytes(raw);
            var fmt48 = new AudioSampleFormat(48000, 2, AudioEncodingKind.IeeeFloat32);
            var resampler = new AudioResampler(AudioSourceKind.System) { EnableAutoGain = true };
            int pktBytes = 480 * fmt48.BlockAlign; // Real 10 ms WASAPI packet
            var outList = new List<float>(raw.Length);
            var scratch = new float[4096];
            int clipped = 0;
            for (int off = 0; off < b48.Length; off += pktBytes)
            {
                int n = resampler.ProcessInto(b48.AsSpan(off, Math.Min(pktBytes, b48.Length - off)), fmt48, scratch, out _);
                for (int j = 0; j < n; j++)
                {
                    if (outList.Count >= lead && outList.Count < lead + loudYellow.Length && MathF.Abs(scratch[j]) > 0.92f)
                        clipped++;
                    outList.Add(scratch[j]);
                }
            }

            var arr = outList.ToArray();
            var lines = new List<string>();
            for (int pos = 0; pos < arr.Length; pos += 1280)
            {
                var step = engine.ProcessAudio(AudioSourceKind.System, arr.AsSpan(pos, Math.Min(1280, arr.Length - pos)).ToArray());
                if (step.IsEndpoint && !string.IsNullOrWhiteSpace(step.Text)) lines.Add(step.Text);
            }
            string dr = engine.DrainFinalText(AudioSourceKind.System);
            if (!string.IsNullOrWhiteSpace(dr)) lines.Add(dr);
            string yellowOut = string.Join(" ", lines);
            output.WriteLine($"10ms AGC + -55dB hum 'yellow' recovery (clipped={clipped}): \"{yellowOut}\"");
            Assert.Equal(0, clipped);
            Assert.Contains("yellow", yellowOut, StringComparison.OrdinalIgnoreCase);
        }

        // 4. Bug #4 (sherpa-onnx 2.0.4 NeMo additive log-zero guard at -65 dBFS without AGC)
        {
            engine.ResetStream(AudioSourceKind.System);
            var quiet65 = ScaleToRms(s0, (float)Math.Pow(10.0, -65.0 / 20.0));
            var lines = new List<string>();
            for (int pos = 0; pos < quiet65.Length; pos += 1280)
            {
                var step = engine.ProcessAudio(AudioSourceKind.System, quiet65.AsSpan(pos, Math.Min(1280, quiet65.Length - pos)).ToArray());
                if (step.IsEndpoint && !string.IsNullOrWhiteSpace(step.Text)) lines.Add(step.Text);
            }
            string dr = engine.DrainFinalText(AudioSourceKind.System);
            if (!string.IsNullOrWhiteSpace(dr)) lines.Add(dr);
            string qOut = string.Join(" ", lines);
            output.WriteLine($"-65 dBFS (no AGC, v2.0.4 log guard): \"{qOut}\"");
            Assert.Contains("squalid quarter of the brothels", qOut, StringComparison.OrdinalIgnoreCase);
        }

        // 5. Verify Nemotron 160ms too (cold 0ms recovery + 10ms AGC post-hum "yellow" recovery) when cached
        var files160 = manager.ResolveInstalledModel(AsrModelCatalog.FindOrDefault("nemotron-speech-0.6b-160ms-int8"));
        if (files160 is not null)
        {
            using var engine160 = new SherpaStreamingEngine();
            await engine160.LoadModelAsync(files160, numThreads: 4, endpointTrailingSilenceSeconds: 0.85f);

            // Cold 0ms word -> immediate drain
            var lines160 = new List<string>();
            for (int pos = 0; pos < wordAfter.Length; pos += 1280)
            {
                var step = engine160.ProcessAudio(AudioSourceKind.System, wordAfter.AsSpan(pos, Math.Min(1280, wordAfter.Length - pos)).ToArray());
                if (step.IsEndpoint && !string.IsNullOrWhiteSpace(step.Text)) lines160.Add(step.Text);
            }
            string d160 = engine160.DrainFinalText(AudioSourceKind.System);
            if (!string.IsNullOrWhiteSpace(d160)) lines160.Add(d160);
            string cold160 = string.Join(" ", lines160);
            output.WriteLine($"Nemotron 160ms cold 0ms recovery: \"{cold160}\"");
            Assert.Contains("After", cold160, StringComparison.OrdinalIgnoreCase);

            // 10ms AGC + -55 dB hum "yellow" recovery
            engine160.ResetStream(AudioSourceKind.System);
            var loudYellow = ScaleToRms(wordYellow, 0.16f);
            var rng = new Random(55);
            int lead = 16000 * 2, tail = 16000 * 2;
            var raw = new float[lead + loudYellow.Length + tail];
            float humAmp = 0.0018f * MathF.Sqrt(3f);
            for (int i = 0; i < raw.Length; i++) raw[i] = (float)(rng.NextDouble() * 2 - 1) * humAmp;
            for (int i = 0; i < loudYellow.Length; i++) raw[lead + i] = Math.Clamp(raw[lead + i] + loudYellow[i], -1f, 1f);

            byte[] b48 = Mono16kTo48kStereoFloatBytes(raw);
            var fmt48 = new AudioSampleFormat(48000, 2, AudioEncodingKind.IeeeFloat32);
            var resampler = new AudioResampler(AudioSourceKind.System) { EnableAutoGain = true };
            int pktBytes = 480 * fmt48.BlockAlign;
            var outList = new List<float>(raw.Length);
            var scratch = new float[4096];
            for (int off = 0; off < b48.Length; off += pktBytes)
            {
                int n = resampler.ProcessInto(b48.AsSpan(off, Math.Min(pktBytes, b48.Length - off)), fmt48, scratch, out _);
                for (int j = 0; j < n; j++) outList.Add(scratch[j]);
            }

            var arr = outList.ToArray();
            var yLines = new List<string>();
            for (int pos = 0; pos < arr.Length; pos += 1280)
            {
                var step = engine160.ProcessAudio(AudioSourceKind.System, arr.AsSpan(pos, Math.Min(1280, arr.Length - pos)).ToArray());
                if (step.IsEndpoint && !string.IsNullOrWhiteSpace(step.Text)) yLines.Add(step.Text);
            }
            string yDr = engine160.DrainFinalText(AudioSourceKind.System);
            if (!string.IsNullOrWhiteSpace(yDr)) yLines.Add(yDr);
            string y160 = string.Join(" ", yLines);
            output.WriteLine($"Nemotron 160ms 10ms AGC + -55dB hum 'yellow': \"{y160}\"");
            Assert.Contains("yellow", y160, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task RealNemotron35MultilingualStreamsAutoAndLivePinnedLanguagesFast()
    {
        var modelsRoot = ResolveTestModelsRoot();
        var manager = new ModelManager(modelsRoot);
        var model = AsrModelCatalog.FindOrDefault("nemotron-3.5-asr-0.6b-560ms-int8");
        var files = manager.ResolveInstalledModel(model);
        if (files is null)
        {
            output.WriteLine("Skipping live Nemotron 3.5 test: model not pre-cached in scratch.");
            return;
        }

        using var engine = new SherpaStreamingEngine();
        await engine.LoadModelAsync(files, numThreads: 4, endpointTrailingSilenceSeconds: 0.85f, streamingLanguage: "auto");
        Assert.True(engine.SupportsStreamingLanguage);
        Assert.False(engine.UsesInternalVad);

        string StreamWav(string wavPath)
        {
            var (pcm, fmt, dur) = LoadWav(wavPath);
            var samples = new AudioResampler { EnableAutoGain = false }.Process(pcm, fmt).Samples;
            var sw = Stopwatch.StartNew();
            var lines = new List<string>();
            for (int pos = 0; pos < samples.Length; pos += 1280)
            {
                var step = engine.ProcessAudio(AudioSourceKind.System, samples.AsSpan(pos, Math.Min(1280, samples.Length - pos)).ToArray());
                if (step.IsEndpoint && !string.IsNullOrWhiteSpace(step.Text))
                    lines.Add(step.Text);
            }
            string tail = engine.DrainFinalText(AudioSourceKind.System);
            if (!string.IsNullOrWhiteSpace(tail))
                lines.Add(tail);
            sw.Stop();
            double rtf = sw.Elapsed.TotalSeconds / Math.Max(0.1, dur);
            string text = string.Join(" ", lines);
            output.WriteLine($"Nemotron 3.5 [{Path.GetFileName(wavPath)}] ({dur:F2}s, RTF={rtf:F3}): \"{text}\"");
            Assert.True(rtf < 0.5, $"Expected fast cache-aware RTF < 0.5, got {rtf:F3}");
            return text;
        }

        // Auto-detect across Spanish, German, and Mandarin without changing any setting
        string esAuto = StreamWav(Path.Combine(files.DirectoryPath, "test_wavs", "es.wav"));
        Assert.Contains("país", esAuto, StringComparison.OrdinalIgnoreCase);

        string deAuto = StreamWav(Path.Combine(files.DirectoryPath, "test_wavs", "de.wav"));
        Assert.Contains("Wurst", deAuto, StringComparison.OrdinalIgnoreCase);

        string zhAuto = StreamWav(Path.Combine(files.DirectoryPath, "test_wavs", "zh.wav"));
        Assert.Contains("国家", zhAuto, StringComparison.Ordinal);

        // Live runtime language pinning (zero model reload!)
        engine.SetStreamingLanguage("fr");
        string frPinned = StreamWav(Path.Combine(files.DirectoryPath, "test_wavs", "fr.wav"));
        Assert.Contains("pays", frPinned, StringComparison.OrdinalIgnoreCase);

        // Also verify 160ms Nemotron 3.5 variant when cached
        var files160 = manager.ResolveInstalledModel(AsrModelCatalog.FindOrDefault("nemotron-3.5-asr-0.6b-160ms-int8"));
        if (files160 is not null)
        {
            using var engine160 = new SherpaStreamingEngine();
            await engine160.LoadModelAsync(files160, numThreads: 4, endpointTrailingSilenceSeconds: 0.85f, streamingLanguage: "auto");
            Assert.True(engine160.SupportsStreamingLanguage);

            var (pcmEs, fmtEs, durEs) = LoadWav(Path.Combine(files160.DirectoryPath, "test_wavs", "es.wav"));
            var samplesEs = new AudioResampler { EnableAutoGain = false }.Process(pcmEs, fmtEs).Samples;
            var sw160 = Stopwatch.StartNew();
            var lines160 = new List<string>();
            for (int pos = 0; pos < samplesEs.Length; pos += 1280)
            {
                var step = engine160.ProcessAudio(AudioSourceKind.System, samplesEs.AsSpan(pos, Math.Min(1280, samplesEs.Length - pos)).ToArray());
                if (step.IsEndpoint && !string.IsNullOrWhiteSpace(step.Text))
                    lines160.Add(step.Text);
            }
            string tail160 = engine160.DrainFinalText(AudioSourceKind.System);
            if (!string.IsNullOrWhiteSpace(tail160))
                lines160.Add(tail160);
            sw160.Stop();

            double rtf160 = sw160.Elapsed.TotalSeconds / Math.Max(0.1, durEs);
            string es160 = string.Join(" ", lines160);
            output.WriteLine($"Nemotron 3.5 160ms [es.wav] ({durEs:F2}s, RTF={rtf160:F3}): \"{es160}\"");
            Assert.Contains("país", es160, StringComparison.OrdinalIgnoreCase);
            Assert.True(rtf160 < 0.6, $"Expected fast Nemotron 3.5 160ms RTF < 0.6, got {rtf160:F3}");
        }
    }

    [Fact]
    public async Task RealParakeetUnified1120msStreamsHighAccuracyEnglishAndPreservesTurns()
    {
        var modelsRoot = ResolveTestModelsRoot();
        var manager = new ModelManager(modelsRoot);
        var model = AsrModelCatalog.FindOrDefault("parakeet-unified-en-0.6b-1120ms-int8");
        var files = manager.ResolveInstalledModel(model);
        if (files is null)
        {
            output.WriteLine("Skipping live Parakeet Unified 1120ms test: model not pre-cached in scratch.");
            return;
        }

        using var engine = new SherpaStreamingEngine();
        await engine.LoadModelAsync(files, numThreads: 4, endpointTrailingSilenceSeconds: 0.85f);
        Assert.False(engine.UsesInternalVad);
        Assert.False(engine.SupportsStreamingLanguage);

        // 1. Primary test wav (Phoebe / old portrait)
        string wav0 = Path.Combine(files.DirectoryPath, "test_wavs", "0.wav");
        var (pcm0, fmt0, dur0) = LoadWav(wav0);
        var samples0 = new AudioResampler { EnableAutoGain = false }.Process(pcm0, fmt0).Samples;

        var sw = Stopwatch.StartNew();
        var lines0 = new List<string>();
        for (int pos = 0; pos < samples0.Length; pos += 1280)
        {
            var step = engine.ProcessAudio(AudioSourceKind.System, samples0.AsSpan(pos, Math.Min(1280, samples0.Length - pos)).ToArray());
            if (step.IsEndpoint && !string.IsNullOrWhiteSpace(step.Text))
                lines0.Add(step.Text);
        }
        string tail0 = engine.DrainFinalText(AudioSourceKind.System);
        if (!string.IsNullOrWhiteSpace(tail0))
            lines0.Add(tail0);
        sw.Stop();

        double rtf0 = sw.Elapsed.TotalSeconds / dur0;
        string text0 = string.Join(" ", lines0);
        output.WriteLine($"Parakeet Unified 1120ms ({dur0:F2}s, RTF={rtf0:F3}): \"{text0}\"");
        Assert.Contains("turning away her eyes", text0, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("old portrait", text0, StringComparison.OrdinalIgnoreCase);
        Assert.True(char.IsUpper(text0[0]), $"Expected uppercase sentence start, got: \"{text0}\"");
        Assert.True(rtf0 < 0.9, $"Expected real-time streaming RTF < 0.9, got {rtf0:F3}");

        // 2. If Nemotron 560ms test wavs are also cached, verify multi-turn boundary & cold-start recall
        var nemFiles = manager.ResolveInstalledModel(AsrModelCatalog.FindOrDefault("nemotron-speech-0.6b-560ms-int8"));
        if (nemFiles is not null)
        {
            var (pn, fn, _) = LoadWav(Path.Combine(nemFiles.DirectoryPath, "test_wavs", "0.wav"));
            var wavN = new AudioResampler { EnableAutoGain = false }.Process(pn, fn).Samples;
            var wordAfter = wavN.AsSpan((int)(0.36 * 16000), (int)(0.42 * 16000)).ToArray();

            engine.ResetStream(AudioSourceKind.Microphone);
            for (int pos = 0; pos < wordAfter.Length; pos += 1280)
                engine.ProcessAudio(AudioSourceKind.Microphone, wordAfter.AsSpan(pos, Math.Min(1280, wordAfter.Length - pos)).ToArray());
            string cold = engine.DrainFinalText(AudioSourceKind.Microphone);
            output.WriteLine($"Parakeet Unified 1120ms cold 0ms 'After': \"{cold}\"");
            Assert.Contains("After", cold, StringComparison.OrdinalIgnoreCase);

            // 3. Verify waking from Silero neural MIC IDLE preserves starting phonemes (even on unvoiced 'squalid' & 'Well')
            string? vadPath = manager.ResolveInstalledSileroVad();
            if (vadPath is null && File.Exists("/mnt/c/Users/Arad/AppData/Local/Eaves/models/vad/silero_vad.onnx"))
                vadPath = "/mnt/c/Users/Arad/AppData/Local/Eaves/models/vad/silero_vad.onnx";
            if (vadPath is not null)
            {
                engine.ResetStream(AudioSourceKind.Microphone);
                var fakeSys = new InlineFakeCaptureSource(AudioSourceKind.System);
                var fakeMic = new InlineFakeCaptureSource(AudioSourceKind.Microphone);
                var store = new TranscriptStore();
                using var micGate = new SileroMicVoiceGate();
                await using var coord = new DualTranscriptionCoordinator(engine, fakeSys, fakeMic, store, micVoiceGate: micGate);
                coord.ConfigureMicVoiceGate(vadPath, 0.70f); // High sensitivity (Strict)
                coord.ConfigureSources(false, null, true, null);

                // Push 3 s of quiet room noise so Mic enters IDLE via Silero VAD
                var rng = new Random(77);
                for (int c = 0; c < 38; c++)
                {
                    var noise = new float[1280];
                    for (int i = 0; i < noise.Length; i++) noise[i] = (float)(rng.NextDouble() * 2 - 1) * 0.002f;
                    fakeMic.Push(noise, 0.0012f);
                }
                var idleDeadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < idleDeadline && !coord.IsMicIdleGated)
                    await Task.Delay(25);
                Assert.True(coord.IsMicIdleGated, "Mic should have entered IDLE via Silero VAD");

                // Now push the exact start of "Well, I don't wish to see it any more" (leading silence + "Well...")
                for (int pos = 0; pos < Math.Min(samples0.Length, 16000 * 4); pos += 1280)
                {
                    var slice = samples0.AsSpan(pos, Math.Min(1280, samples0.Length - pos)).ToArray();
                    double ss = 0;
                    for (int i = 0; i < slice.Length; i++) ss += slice[i] * slice[i];
                    fakeMic.Push(slice, MathF.Sqrt((float)(ss / slice.Length)));
                }
                // Trailing silence to commit
                var tailSil = new float[1280];
                for (int c = 0; c < 25; c++)
                    fakeMic.Push(tailSil, 0f);

                var wakeDeadline = DateTime.UtcNow.AddSeconds(15);
                while (DateTime.UtcNow < wakeDeadline && store.GetSnapshot(includePartials: true).Count == 0)
                    await Task.Delay(50);
                await Task.Delay(1500);
                coord.SetPaused(true);

                string wokeText = string.Join(" ", store.GetSnapshot(includePartials: true).Select(e => e.Text));
                output.WriteLine($"Parakeet Unified wake-from-IDLE (Strict 0.70): \"{wokeText}\"");
                Assert.StartsWith("Well", wokeText.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private sealed class InlineFakeCaptureSource(AudioSourceKind kind) : IAudioCaptureSource
    {
        public AudioSourceKind SourceKind => kind;
        public bool IsCapturing { get; private set; }
        public string? ActiveDeviceName => "InlineFake";
        public event EventHandler<AudioChunkEventArgs>? AudioChunkAvailable;
        public event EventHandler<string>? CaptureError { add { } remove { } }
        public void Start(string? deviceId = null) => IsCapturing = true;
        public void Stop() => IsCapturing = false;
        public void Push(float[] samples, float rms) =>
            AudioChunkAvailable?.Invoke(this, new AudioChunkEventArgs(kind, samples, rms, DateTimeOffset.Now));
        public void Dispose() => Stop();
    }
}
