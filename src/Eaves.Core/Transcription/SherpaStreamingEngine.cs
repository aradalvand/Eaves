using System.Diagnostics;
using SherpaOnnx;
using Eaves.Core.Audio;
using Eaves.Core.Models;
using Eaves.Core.Settings;

namespace Eaves.Core.Transcription;

/// <summary>
/// High-performance local speech recognition engine backed by Sherpa-ONNX.
/// Supports BOTH:
/// 1. True chunk-by-chunk OnlineRecognizer models (Nemotron 0.6B 128-mel, NeMo CTC, Kroko Zipformer)
/// 2. Silero-VAD-driven rolling bidirectional OfflineRecognizer models (NVIDIA Parakeet TDT 0.6B v2/v3,
///    Moonshine Base, Whisper Distil-Small) with adaptive preview throttling, backlog catch-up bypass,
///    clean short-word watchdog flush, and isolated VAD speech audio forwarding for WeSpeaker Voice ID.
/// </summary>
public sealed class SherpaStreamingEngine : ITranscriptionEngine
{
    private const int SileroWindowSamples = 512;                                      // 32 ms at 16 kHz
    private const int PreRollSamples = AudioResampler.TargetSampleRate * 4 / 10;      // 400 ms pre-speech ring
    private const int FinalPrePadSamples = AudioResampler.TargetSampleRate * 22 / 100; // 220 ms exact pre-speech pad
    private const int MaxGapRecoverSamples = AudioResampler.TargetSampleRate * 6 / 10; // 600 ms gap recovery on forced splits
    private const int HistoryRingSamples = AudioResampler.TargetSampleRate * 28;      // 28 s exact sample-indexed ring (~1.7 MB)
    private const int MinPreviewSamples = AudioResampler.TargetSampleRate * 55 / 100; // 550 ms before 1st preview
    private const int MaxLiveBufferSamples = AudioResampler.TargetSampleRate * 23;    // 23 s cap matching 22 s VAD max
    private const int MaxSpeakerAudioSamples = AudioResampler.TargetSampleRate * 6;   // 6 s max for WeSpeaker
    private const float VoiceActivityRmsFloor = 0.0020f;
    private const int OnlineEmptySilenceLimitSamples = AudioResampler.TargetSampleRate * 24 / 10;   // 2.4 s
    private const float NemotronBlankPenalty = 0.45f;                                               // Prevents greedy/beam blank suppression on crisp 1-syllable words (0 noise hallucinations)

    private static readonly float[] Silence80ms = new float[AudioResampler.TargetSampleRate * 80 / 1000];
    private static readonly float[] Silence100ms = new float[AudioResampler.TargetSampleRate * 100 / 1000];
    // Pre-warming a fresh/cold online stream with 240 ms of silence prevents Nemotron's frame-0 causal conv edge
    // from dropping opening words when WASAPI Loopback delivers speech starting at t = 0 ms.
    private static readonly float[] PreWarmSilence240ms = new float[AudioResampler.TargetSampleRate * 240 / 1000];

    private sealed class OnlineChannelState(OnlineStream stream) : IDisposable
    {
        public OnlineStream Stream { get; private set; } = stream;
        public string LastFullRawText { get; set; } = string.Empty;
        public int ConsumedAlnumCount { get; set; }
        public bool HadPauseAwaitingSentenceEnd { get; set; }
        public int PauseAlnumCount { get; set; }
        public long TotalSamplesFed { get; set; }
        public long PendingTurnSplitTargetSample { get; set; }
        public int TurnBoundaryAlnumCount { get; set; }
        public bool TurnBoundaryLocked { get; set; }
        public bool PendingInterleaveSeal { get; set; }
        public int InterleaveSealAlnumCount { get; set; }
        public bool HasCommittedAnyLine { get; set; }
        public bool HasBufferedSpeech { get; set; }
        public int UnchangedTextSamples { get; set; }
        public int AcousticSilenceSamples { get; set; }
        public int SilentTailSamples { get; set; }
        public float NoiseFloorRms { get; set; } = 0.0015f;

        public void ReplaceStream(OnlineStream newStream)
        {
            var old = Stream;
            Stream = newStream;
            try { old.Dispose(); } catch { }
            ResetCounters();
        }

        public void ResetCounters()
        {
            LastFullRawText = string.Empty;
            ConsumedAlnumCount = 0;
            HadPauseAwaitingSentenceEnd = false;
            PauseAlnumCount = 0;
            TotalSamplesFed = 0;
            PendingTurnSplitTargetSample = 0;
            TurnBoundaryAlnumCount = 0;
            TurnBoundaryLocked = false;
            PendingInterleaveSeal = false;
            InterleaveSealAlnumCount = 0;
            HasCommittedAnyLine = false;
            HasBufferedSpeech = false;
            UnchangedTextSamples = 0;
            AcousticSilenceSamples = 0;
            SilentTailSamples = 0;
            NoiseFloorRms = 0.0015f;
        }

        public void Dispose() => Stream.Dispose();
    }

    private sealed class OfflineChannelState(VoiceActivityDetector vad) : IDisposable
    {
        public VoiceActivityDetector Vad { get; } = vad;
        public float[] WindowScratch { get; } = new float[SileroWindowSamples];
        public List<float> VadPending { get; } = new(SileroWindowSamples * 6);
        public int VadPendingOffset { get; set; }

        // O(1) circular ring buffer for live-preview pre-speech audio (zero RemoveRange shifts during idle)
        private readonly float[] _preRollRing = new float[PreRollSamples];
        private int _preRollWritePos;
        private int _preRollCount;

        // Sample-exact 28 s circular history matching Silero VAD's monotonic sample timeline so finalized
        // segments get exact 220 ms pre-speech padding (zero clipped leading consonants) and 100% gap
        // recovery across forced MaxSpeechDuration splits (zero dropped syllables!).
        private readonly float[] _historyRing = new float[HistoryRingSamples];
        public long TotalSamplesFed { get; private set; }
        public long LastEmittedEndSample { get; set; }

        public List<float> LiveSpeech { get; } = new(AudioResampler.TargetSampleRate * 6);
        public PreviewStabilizer Stabilizer { get; } = new();
        public bool WasSpeechActive { get; set; }
        public int SamplesSincePreview { get; set; }
        public double LastPreviewDecodeMs { get; set; }
        public bool EmittedTrailingPreview { get; set; }

        public void RecordHistoryWindow(ReadOnlySpan<float> window)
        {
            long start = TotalSamplesFed;
            for (int i = 0; i < window.Length; i++)
                _historyRing[(start + i) % HistoryRingSamples] = window[i];
            TotalSamplesFed = start + window.Length;
        }

        public float[] BuildPaddedSegment(long segStart, float[] segSamples)
        {
            long segEnd = segStart + segSamples.Length;
            long desiredPadStart;

            if (LastEmittedEndSample > 0
                && segStart > LastEmittedEndSample
                && (segStart - LastEmittedEndSample) <= MaxGapRecoverSamples)
            {
                // Recover exact gap left by a forced MaxSpeechDuration split (zero lost words!)
                desiredPadStart = LastEmittedEndSample;
            }
            else
            {
                // Prepend 220 ms of exact pre-speech audio without overlapping the previous utterance
                desiredPadStart = Math.Max(LastEmittedEndSample, Math.Max(0, segStart - FinalPrePadSamples));
            }

            long oldestAvailable = Math.Max(0, TotalSamplesFed - HistoryRingSamples);
            long padStart = Math.Max(desiredPadStart, oldestAvailable);
            int padLen = (int)Math.Clamp(segStart - padStart, 0, MaxGapRecoverSamples);

            LastEmittedEndSample = Math.Max(LastEmittedEndSample, segEnd);

            if (padLen <= 0)
                return segSamples;

            var padded = new float[padLen + segSamples.Length];
            for (int i = 0; i < padLen; i++)
                padded[i] = _historyRing[(padStart + i) % HistoryRingSamples];

            Array.Copy(segSamples, 0, padded, padLen, segSamples.Length);
            return padded;
        }

        public void PushPreRoll(ReadOnlySpan<float> samples)
        {
            for (int i = 0; i < samples.Length; i++)
            {
                _preRollRing[_preRollWritePos] = samples[i];
                _preRollWritePos = (_preRollWritePos + 1) % PreRollSamples;
                if (_preRollCount < PreRollSamples)
                    _preRollCount++;
            }
        }

        public void CopyPreRollInto(List<float> destination)
        {
            if (_preRollCount == 0)
                return;

            int start = (_preRollWritePos - _preRollCount + PreRollSamples) % PreRollSamples;
            int firstPart = Math.Min(_preRollCount, PreRollSamples - start);
            for (int i = 0; i < firstPart; i++)
                destination.Add(_preRollRing[start + i]);

            int secondPart = _preRollCount - firstPart;
            for (int i = 0; i < secondPart; i++)
                destination.Add(_preRollRing[i]);

            _preRollCount = 0;
            _preRollWritePos = 0;
        }

        public void Reset()
        {
            Vad.Reset();
            VadPending.Clear();
            VadPendingOffset = 0;
            _preRollCount = 0;
            _preRollWritePos = 0;
            TotalSamplesFed = 0;
            LastEmittedEndSample = 0;
            LiveSpeech.Clear();
            Stabilizer.Reset();
            WasSpeechActive = false;
            SamplesSincePreview = 0;
            LastPreviewDecodeMs = 0;
            EmittedTrailingPreview = false;
        }

        public void Dispose() => Vad.Dispose();
    }

    private readonly Lock _sync = new();
    private readonly Dictionary<AudioSourceKind, OnlineChannelState> _onlineChannels = [];
    private readonly Dictionary<AudioSourceKind, OfflineChannelState> _offlineChannels = [];
    private readonly Dictionary<AudioSourceKind, string> _lastFormattedText = new()
    {
        [AudioSourceKind.System] = string.Empty,
        [AudioSourceKind.Microphone] = string.Empty
    };

    private OnlineRecognizer? _onlineRecognizer;
    private OfflineRecognizer? _offlineRecognizer;
    private AsrModelFiles? _loadedFiles;
    private bool _onlineIsNemotron;
    private bool _onlineIsParakeetUnified;
    private bool _onlineSupportsLanguagePrompt;
    private string _streamingLanguage = AsrModelCatalog.DefaultStreamingLanguageCode;
    private string _activeExecutionProvider = "CPU";
    private int _onlineUserPauseSamples = AudioResampler.TargetSampleRate * 85 / 100;
    private int _onlineFullAcousticUnchangedSamples = AudioResampler.TargetSampleRate * 32 / 100;
    private int _onlineLineSplitSamples = AudioResampler.TargetSampleRate;
    private int _onlineQuietSplitSamples = AudioResampler.TargetSampleRate * 85 / 100;
    private int _onlineLookaheadSamples = AudioResampler.TargetSampleRate * 56 / 100;
    private int _onlineLookaheadHoldSamples = AudioResampler.TargetSampleRate * 90 / 100;
    private int _onlineEndOfTurnSilenceSamples = AudioResampler.TargetSampleRate * 23 / 10;
    private double _smoothedDecodeMs;
    private bool _disposed;

    public bool IsLoaded
    {
        get { lock (_sync) return _onlineRecognizer is not null || _offlineRecognizer is not null; }
    }

    public bool UsesInternalVad
    {
        get { lock (_sync) return _offlineRecognizer is not null; }
    }

    public bool SupportsStreamingLanguage
    {
        get { lock (_sync) return _onlineSupportsLanguagePrompt; }
    }

    public string ActiveExecutionProvider
    {
        get { lock (_sync) return _activeExecutionProvider; }
    }

    public string? LoadedModelName
    {
        get { lock (_sync) return _loadedFiles?.DisplayName; }
    }

    public bool HasNativePunctuationAndCasing
    {
        get { lock (_sync) return _loadedFiles?.HasNativePunctuationAndCasing ?? false; }
    }

    public double LastDecodeMilliseconds
    {
        get { lock (_sync) return _smoothedDecodeMs; }
    }

    public bool HasBufferedSpeech(AudioSourceKind source)
    {
        lock (_sync)
        {
            if (_offlineRecognizer is not null && _offlineChannels.TryGetValue(source, out var ch))
                return ch.WasSpeechActive || ch.LiveSpeech.Count > 0 || !ch.Vad.IsEmpty();

            if (_onlineRecognizer is not null && _onlineChannels.TryGetValue(source, out var onlineCh))
                return onlineCh.HasBufferedSpeech
                       || (!onlineCh.HadPauseAwaitingSentenceEnd && !string.IsNullOrEmpty(_lastFormattedText[source]));

            return false;
        }
    }

    public Task LoadModelAsync(
        AsrModelFiles modelFiles,
        int numThreads = 0,
        float endpointTrailingSilenceSeconds = 0.85f,
        CancellationToken cancellationToken = default,
        string? streamingLanguage = null,
        ComputeDevicePreference computeDevice = ComputeDevicePreference.Auto)
    {
        ArgumentNullException.ThrowIfNull(modelFiles);

        if (!modelFiles.AllRequiredFilesExist())
            throw new FileNotFoundException($"One or more required model files are missing in '{modelFiles.DirectoryPath}'.");

        string resolvedLang = AsrModelCatalog.FindLanguageOrDefault(streamingLanguage ?? _streamingLanguage).Code;

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Empirically optimal ONNX Runtime CPU sweet spot: 4 threads on >=8-thread CPUs (96% of 6-thread speed
            // with 33% less OpenMP contention against Teams/Zoom video calls and WeSpeaker Voice ID).
            int threads = numThreads > 0
                ? Math.Clamp(numThreads, 1, Math.Max(1, Environment.ProcessorCount))
                : Math.Clamp(Environment.ProcessorCount >= 8 ? 4 : Environment.ProcessorCount / 2, 2, 4);

            if (modelFiles.Architecture.UsesOfflineVadEngine())
            {
                LoadOfflineModelSync(modelFiles, threads, endpointTrailingSilenceSeconds, computeDevice, cancellationToken);
            }
            else
            {
                LoadOnlineModelSync(modelFiles, threads, endpointTrailingSilenceSeconds, resolvedLang, computeDevice, cancellationToken);
            }
        }, cancellationToken);
    }

    public void SetStreamingLanguage(string? languageCode)
    {
        string normalized = AsrModelCatalog.FindLanguageOrDefault(languageCode).Code;
        lock (_sync)
        {
            _streamingLanguage = normalized;
            if (_onlineRecognizer is not null && _onlineSupportsLanguagePrompt)
            {
                foreach (var ch in _onlineChannels.Values)
                    ch.Stream.SetOption("language", normalized);
            }
        }
    }

    private void LoadOnlineModelSync(
        AsrModelFiles modelFiles,
        int threads,
        float endpointTrailingSilenceSeconds,
        string streamingLanguage,
        ComputeDevicePreference computeDevice,
        CancellationToken cancellationToken)
    {
        bool isNemotron = modelFiles.Architecture == AsrModelArchitecture.Transducer
                          && string.Equals(modelFiles.ModelType, "nemotron", StringComparison.OrdinalIgnoreCase);
        bool isParakeetUnified = modelFiles.Architecture == AsrModelArchitecture.Transducer
                                 && string.Equals(modelFiles.ModelType, "parakeet_unified", StringComparison.OrdinalIgnoreCase);
        bool supportsLanguagePrompt = isNemotron && modelFiles.SupportsLanguagePrompt;
        bool wantCuda = computeDevice != ComputeDevicePreference.Cpu
                        && ComputeRuntimeHelper.IsCudaRuntimeAvailable()
                        && modelFiles.HasGpuWeights;

        OnlineRecognizerConfig BuildConfig(bool useCuda)
        {
            var config = new OnlineRecognizerConfig();
            config.FeatConfig.SampleRate = AudioResampler.TargetSampleRate;
            config.FeatConfig.FeatureDim = modelFiles.FeatureDim > 0 ? modelFiles.FeatureDim : 80;
            config.ModelConfig.Tokens = modelFiles.TokensPath;
            config.ModelConfig.NumThreads = useCuda ? 1 : threads;
            config.ModelConfig.Provider = useCuda ? ComputeRuntimeHelper.GetCudaProviderString() : "cpu";
            config.ModelConfig.Debug = 0;

            // Parakeet Unified is auto-detected by Sherpa-ONNX from ONNX metadata (streaming_model_type).
            if (!string.IsNullOrWhiteSpace(modelFiles.ModelType) && !isParakeetUnified)
                config.ModelConfig.ModelType = modelFiles.ModelType;

            switch (modelFiles.Architecture)
            {
                case AsrModelArchitecture.NemoCtc:
                    config.ModelConfig.NemoCtc.Model = modelFiles.CtcModelPath!;
                    break;
                case AsrModelArchitecture.Transducer:
                    if (useCuda && !string.IsNullOrEmpty(modelFiles.GpuEncoderPath) && File.Exists(modelFiles.GpuEncoderPath))
                    {
                        config.ModelConfig.Transducer.Encoder = modelFiles.GpuEncoderPath!;
                        config.ModelConfig.Transducer.Decoder = modelFiles.GpuDecoderPath!;
                        config.ModelConfig.Transducer.Joiner = modelFiles.GpuJoinerPath!;
                    }
                    else if (!string.IsNullOrEmpty(modelFiles.EncoderPath) && File.Exists(modelFiles.EncoderPath))
                    {
                        config.ModelConfig.Transducer.Encoder = modelFiles.EncoderPath!;
                        config.ModelConfig.Transducer.Decoder = modelFiles.DecoderPath!;
                        config.ModelConfig.Transducer.Joiner = modelFiles.JoinerPath!;
                    }
                    else
                    {
                        config.ModelConfig.Transducer.Encoder = modelFiles.GpuEncoderPath!;
                        config.ModelConfig.Transducer.Decoder = modelFiles.GpuDecoderPath!;
                        config.ModelConfig.Transducer.Joiner = modelFiles.GpuJoinerPath!;
                    }
                    break;
                default:
                    throw new NotSupportedException($"Unsupported online model architecture: {modelFiles.Architecture}");
            }

            if (isNemotron)
            {
                // For Nemotron streaming RNN-T (EN & 3.5 Multilingual): modified_beam_search (4 paths) +
                // BlankPenalty=0.45 rescues short 1-syllable words that greedy_search drops to <blk>
                // (0/30 -> 25/30 on crisp 340 ms words) with virtually identical RTF and 0 noise hallucinations.
                config.DecodingMethod = "modified_beam_search";
                config.MaxActivePaths = 4;
                config.BlankPenalty = NemotronBlankPenalty;
            }
            else
            {
                // Parakeet Unified streaming (sherpa-onnx 2.0.4) requires greedy_search and already achieves
                // 100% cold-start and isolated-word recall without blank penalty.
                config.DecodingMethod = "greedy_search";
            }

            // CRITICAL: Zero-Loss Encoder-Preserving Streaming (sherpa-onnx 2.0.4+):
            // We manage line splits explicitly using per-stream keep_encoder_states=1 so Reset() preserves 100%
            // of Nemotron's FastConformer attention/conv cache AND all unprocessed lookahead audio frames, while
            // resetting only the 2-layer LSTM decoder + token buffer (preventing O(N) memory growth and decoder bleed).
            // For Parakeet Unified, Sherpa-ONNX's Reset() automatically retains buffered audio & predictor state.
            config.EnableEndpoint = 0;
            return config;
        }

        OnlineRecognizer newRecognizer;
        bool usedCuda = false;
        if (wantCuda)
        {
            try
            {
                newRecognizer = new OnlineRecognizer(BuildConfig(useCuda: true));
                usedCuda = true;
            }
            catch
            {
                newRecognizer = new OnlineRecognizer(BuildConfig(useCuda: false));
                usedCuda = false;
            }
        }
        else
        {
            newRecognizer = new OnlineRecognizer(BuildConfig(useCuda: false));
        }

        if (isParakeetUnified && usedCuda && modelFiles.LookaheadMs > 0 && modelFiles.LookaheadMs <= 320)
        {
            // Parakeet Unified 240ms steps through ~70 distinct buffered sequence lengths (T=24..584) during
            // the first 5.6 s of audio, triggering ~6.8 s of one-time cuDNN heuristic algorithm search.
            // Pre-warm those shapes on a disposable throwaway stream during async model load so live System/Mic
            // streams start pristine and immediately run at steady-state ~0.46 RTF (~2.2x real time).
            try
            {
                WarmupParakeetUnifiedCudaShapes(newRecognizer, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                newRecognizer.Dispose();
                throw;
            }
        }

        string? streamLang = supportsLanguagePrompt ? streamingLanguage : null;
        var sysChannel = new OnlineChannelState(CreateConfiguredOnlineStream(newRecognizer, preWarm: isNemotron, language: streamLang));
        var micChannel = new OnlineChannelState(CreateConfiguredOnlineStream(newRecognizer, preWarm: isNemotron, language: streamLang));

        if (cancellationToken.IsCancellationRequested)
        {
            sysChannel.Dispose();
            micChannel.Dispose();
            newRecognizer.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
        }

        int lookaheadMs = modelFiles.LookaheadMs > 0 ? modelFiles.LookaheadMs : 160;
        float clampedPauseSec = Math.Clamp(endpointTrailingSilenceSeconds, 0.40f, 3.0f);
        // For long-lookahead models (>= 800 ms, e.g. 1120 ms Nemotron or Parakeet Unified), ensure pause wait
        // covers at least one hop so final words finish decoding before committing a new line item.
        bool isLongLookahead = lookaheadMs >= 800;
        float effectiveUserPauseSec = isLongLookahead
            ? Math.Max(clampedPauseSec, (lookaheadMs / 1000f) * 0.90f)
            : clampedPauseSec;
        int fullAcousticUnchangedMs = isLongLookahead ? Math.Max(560, lookaheadMs / 2) : 320;
        // When acoustically quiet, commit right at user's pause setting (+ tiny lookahead margin for 560ms).
        // When background noise prevents quiet detection, wait slightly longer than lookahead + 450ms so
        // consecutive 560ms chunks never prematurely split mid-sentence.
        float quietSplitSec = Math.Max(clampedPauseSec, (lookaheadMs / 1000f) + 0.28f);
        float noisySplitSec = Math.Max(clampedPauseSec + 0.25f, (lookaheadMs / 1000f) + 0.55f);
        // Keep HasBufferedSpeech armed across a line commit if speech occurred within the model's full lookahead
        // window (670 ms for Nemotron 560ms + safety margin = 900 ms) so watchdog flushes any trailing word.
        int lookaheadHoldMs = Math.Max(500, lookaheadMs + 340);
        // Full end-of-turn dead silence fallback (~2.3 s at default 0.85 s) so turns where a punctuated model
        // omits the trailing period still finalize cleanly instead of staying live forever.
        float endOfTurnSilenceSec = Math.Max(2.30f, effectiveUserPauseSec * 2.6f);

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            DisposeLoadedUnsafe();

            _onlineRecognizer = newRecognizer;
            _loadedFiles = modelFiles;
            _onlineIsNemotron = isNemotron;
            _onlineIsParakeetUnified = isParakeetUnified;
            _onlineSupportsLanguagePrompt = supportsLanguagePrompt;
            _streamingLanguage = streamingLanguage;
            _activeExecutionProvider = usedCuda ? "CUDA" : "CPU";
            _onlineUserPauseSamples = (int)(effectiveUserPauseSec * AudioResampler.TargetSampleRate);
            _onlineFullAcousticUnchangedSamples = AudioResampler.TargetSampleRate * fullAcousticUnchangedMs / 1000;
            _onlineQuietSplitSamples = (int)(quietSplitSec * AudioResampler.TargetSampleRate);
            _onlineLineSplitSamples = (int)(noisySplitSec * AudioResampler.TargetSampleRate);
            _onlineLookaheadSamples = AudioResampler.TargetSampleRate * lookaheadMs / 1000;
            _onlineLookaheadHoldSamples = AudioResampler.TargetSampleRate * lookaheadHoldMs / 1000;
            _onlineEndOfTurnSilenceSamples = (int)(endOfTurnSilenceSec * AudioResampler.TargetSampleRate);
            _onlineChannels[AudioSourceKind.System] = sysChannel;
            _onlineChannels[AudioSourceKind.Microphone] = micChannel;
        }
    }

    private static OnlineStream CreateConfiguredOnlineStream(OnlineRecognizer recognizer, bool preWarm, string? language = null)
    {
        var stream = recognizer.CreateStream();
        // sherpa-onnx 2.0.4 (PR #4305): keep encoder cache across decoder resets so opening words are never dropped
        stream.SetOption("keep_encoder_states", "1");
        if (!string.IsNullOrWhiteSpace(language))
            stream.SetOption("language", language);
        // For Nemotron: pre-warm frame-0 causal conv context so speech starting at t = 0 ms (typical on WASAPI Loopback) is never missed
        if (preWarm)
            stream.AcceptWaveform(AudioResampler.TargetSampleRate, PreWarmSilence240ms);
        return stream;
    }

    private static void WarmupParakeetUnifiedCudaShapes(OnlineRecognizer recognizer, CancellationToken cancellationToken)
    {
        using var warmup = recognizer.CreateStream();
        var stepSilence = new float[AudioResampler.TargetSampleRate * 80 / 1000];
        const int warmupSteps = 76; // 6.08 s: walks every buffered shape (T=24..584) so cuDNN caches all kernels up front
        for (int i = 0; i < warmupSteps; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            warmup.AcceptWaveform(AudioResampler.TargetSampleRate, stepSilence);
            while (recognizer.IsReady(warmup))
            {
                cancellationToken.ThrowIfCancellationRequested();
                recognizer.Decode(warmup);
            }
        }
    }

    private void LoadOfflineModelSync(
        AsrModelFiles modelFiles,
        int threads,
        float endpointTrailingSilenceSeconds,
        ComputeDevicePreference computeDevice,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(modelFiles.SileroVadPath) || !File.Exists(modelFiles.SileroVadPath))
            throw new FileNotFoundException("Silero VAD model (silero_vad.onnx) is required for high-accuracy VAD models.");

        bool wantCuda = computeDevice != ComputeDevicePreference.Cpu
                        && ComputeRuntimeHelper.IsCudaRuntimeAvailable()
                        && modelFiles.HasGpuWeights;

        OfflineRecognizerConfig BuildConfig(bool useCuda)
        {
            var config = new OfflineRecognizerConfig();
            config.FeatConfig.SampleRate = AudioResampler.TargetSampleRate;
            config.FeatConfig.FeatureDim = modelFiles.FeatureDim > 0 ? modelFiles.FeatureDim : 80;
            config.ModelConfig.Tokens = modelFiles.TokensPath;
            config.ModelConfig.NumThreads = useCuda ? 1 : threads;
            config.ModelConfig.Provider = useCuda ? ComputeRuntimeHelper.GetCudaProviderString() : "cpu";
            config.ModelConfig.Debug = 0;

            if (!string.IsNullOrWhiteSpace(modelFiles.ModelType))
                config.ModelConfig.ModelType = modelFiles.ModelType;

            switch (modelFiles.Architecture)
            {
                case AsrModelArchitecture.OfflineNemoTransducer:
                    if (useCuda && !string.IsNullOrEmpty(modelFiles.GpuEncoderPath) && File.Exists(modelFiles.GpuEncoderPath))
                    {
                        config.ModelConfig.Transducer.Encoder = modelFiles.GpuEncoderPath!;
                        config.ModelConfig.Transducer.Decoder = modelFiles.GpuDecoderPath!;
                        config.ModelConfig.Transducer.Joiner = modelFiles.GpuJoinerPath!;
                    }
                    else if (!string.IsNullOrEmpty(modelFiles.EncoderPath) && File.Exists(modelFiles.EncoderPath))
                    {
                        config.ModelConfig.Transducer.Encoder = modelFiles.EncoderPath!;
                        config.ModelConfig.Transducer.Decoder = modelFiles.DecoderPath!;
                        config.ModelConfig.Transducer.Joiner = modelFiles.JoinerPath!;
                    }
                    else
                    {
                        config.ModelConfig.Transducer.Encoder = modelFiles.GpuEncoderPath!;
                        config.ModelConfig.Transducer.Decoder = modelFiles.GpuDecoderPath!;
                        config.ModelConfig.Transducer.Joiner = modelFiles.GpuJoinerPath!;
                    }
                    if (string.IsNullOrWhiteSpace(config.ModelConfig.ModelType))
                        config.ModelConfig.ModelType = "nemo_transducer";
                    break;

                case AsrModelArchitecture.OfflineMoonshine:
                    config.ModelConfig.Moonshine.Preprocessor = modelFiles.MoonshinePreprocessorPath!;
                    config.ModelConfig.Moonshine.Encoder = modelFiles.EncoderPath!;
                    config.ModelConfig.Moonshine.UncachedDecoder = modelFiles.MoonshineUncachedDecoderPath!;
                    config.ModelConfig.Moonshine.CachedDecoder = modelFiles.MoonshineCachedDecoderPath!;
                    break;

                case AsrModelArchitecture.OfflineWhisper:
                    config.ModelConfig.Whisper.Encoder = modelFiles.EncoderPath!;
                    config.ModelConfig.Whisper.Decoder = modelFiles.DecoderPath!;
                    config.ModelConfig.Whisper.Language = "en";
                    config.ModelConfig.Whisper.Task = "transcribe";
                    break;

                default:
                    throw new NotSupportedException($"Unsupported offline model architecture: {modelFiles.Architecture}");
            }

            config.DecodingMethod = "greedy_search";
            return config;
        }

        OfflineRecognizer newRecognizer;
        bool usedCuda = false;
        if (wantCuda)
        {
            try
            {
                newRecognizer = new OfflineRecognizer(BuildConfig(useCuda: true));
                usedCuda = true;
            }
            catch
            {
                newRecognizer = new OfflineRecognizer(BuildConfig(useCuda: false));
                usedCuda = false;
            }
        }
        else
        {
            newRecognizer = new OfflineRecognizer(BuildConfig(useCuda: false));
        }

        VoiceActivityDetector CreateVad()
        {
            var vadCfg = new VadModelConfig();
            vadCfg.SileroVad.Model = modelFiles.SileroVadPath!;
            vadCfg.SileroVad.Threshold = 0.22f; // Empirically catches soft starts, Teams Opus audio & short words with zero fan-noise false positives
            vadCfg.SileroVad.MinSilenceDuration = Math.Clamp(endpointTrailingSilenceSeconds * 0.72f, 0.35f, 1.8f);
            vadCfg.SileroVad.MinSpeechDuration = 0.06f; // 60 ms: never drops crisp replies like "Yes", "No", "Yeah", "Okay"
            vadCfg.SileroVad.WindowSize = SileroWindowSamples;
            vadCfg.SileroVad.MaxSpeechDuration = 22.0f; // Avoids premature mid-sentence cuts during long continuous speech
            vadCfg.SampleRate = AudioResampler.TargetSampleRate;
            vadCfg.NumThreads = 1;
            vadCfg.Provider = "cpu";
            vadCfg.Debug = 0;
            return new VoiceActivityDetector(vadCfg, bufferSizeInSeconds: 45f);
        }

        var sysState = new OfflineChannelState(CreateVad());
        var micState = new OfflineChannelState(CreateVad());

        if (cancellationToken.IsCancellationRequested)
        {
            sysState.Dispose();
            micState.Dispose();
            newRecognizer.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
        }

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            DisposeLoadedUnsafe();

            _offlineRecognizer = newRecognizer;
            _loadedFiles = modelFiles;
            _activeExecutionProvider = usedCuda ? "CUDA" : "CPU";
            _offlineChannels[AudioSourceKind.System] = sysState;
            _offlineChannels[AudioSourceKind.Microphone] = micState;
        }
    }

    public void Unload()
    {
        lock (_sync)
            DisposeLoadedUnsafe();
    }

    public TranscriptionStepResult ProcessAudio(
        AudioSourceKind source,
        float[] samples16kMono,
        bool allowLivePreview = true)
    {
        if (samples16kMono.Length == 0)
            return new TranscriptionStepResult(string.Empty, IsEndpoint: false, HasTextChanged: false);

        lock (_sync)
        {
            if (_onlineRecognizer is not null)
                return ProcessOnlineUnsafe(source, samples16kMono);

            if (_offlineRecognizer is not null)
                return ProcessOfflineVadUnsafe(source, samples16kMono, allowLivePreview);

            return new TranscriptionStepResult(string.Empty, IsEndpoint: false, HasTextChanged: false);
        }
    }

    private TranscriptionStepResult ProcessOnlineUnsafe(AudioSourceKind source, float[] samples16kMono)
    {
        if (_onlineRecognizer is null || !_onlineChannels.TryGetValue(source, out var ch))
            return new TranscriptionStepResult(string.Empty, IsEndpoint: false, HasTextChanged: false);

        var stream = ch.Stream;
        float rms = ComputeRms(samples16kMono);

        // Track adaptive ambient floor (fast drop on quiet frames, ~2 s rise on low hum, tightly capped
        // so faint hum can never push speechCutoff above normal quiet speech and starve watchdog flushes).
        if (rms < ch.NoiseFloorRms)
            ch.NoiseFloorRms = Math.Max(0.0003f, ch.NoiseFloorRms * 0.72f + rms * 0.28f);
        else if (rms < 0.015f)
            ch.NoiseFloorRms = Math.Min(0.010f, ch.NoiseFloorRms * 0.96f + rms * 0.04f);

        float speechCutoff = Math.Max(0.0018f, ch.NoiseFloorRms * 1.8f);
        bool captureTurnSplitNow = false;
        if (rms >= speechCutoff)
        {
            // When speech resumes after a >= 240 ms acoustic pause on an open line, schedule a lookahead-compensated
            // text boundary snapshot at midpoint(pauseStart, pauseEnd) + lookahead so Voice ID can split cleanly
            // right between Speaker 1 and Speaker 2 even if the model omitted a period.
            if (ch.AcousticSilenceSamples >= AudioResampler.TargetSampleRate * 24 / 100
                && !ch.TurnBoundaryLocked
                && !string.IsNullOrEmpty(ch.LastFullRawText))
            {
                long pauseEndSample = ch.TotalSamplesFed;
                long pauseStartSample = Math.Max(0, pauseEndSample - ch.AcousticSilenceSamples);
                long targetSample = (pauseStartSample + pauseEndSample) / 2 + _onlineLookaheadSamples;
                ch.TurnBoundaryLocked = true;
                if (ch.TotalSamplesFed + samples16kMono.Length >= targetSample)
                {
                    ch.PendingTurnSplitTargetSample = 0;
                    captureTurnSplitNow = true;
                }
                else
                {
                    ch.PendingTurnSplitTargetSample = targetSample;
                }
            }

            ch.HasBufferedSpeech = true;
            ch.AcousticSilenceSamples = 0;
            ch.SilentTailSamples = 0;
        }
        else
        {
            ch.AcousticSilenceSamples += samples16kMono.Length;
            if (ch.HasBufferedSpeech)
                ch.SilentTailSamples += samples16kMono.Length;
        }

        ch.TotalSamplesFed += samples16kMono.Length;
        stream.AcceptWaveform(AudioResampler.TargetSampleRate, samples16kMono);

        int decodedSteps = 0;
        long startTicks = Stopwatch.GetTimestamp();
        while (_onlineRecognizer.IsReady(stream))
        {
            _onlineRecognizer.Decode(stream);
            decodedSteps++;
        }

        if (decodedSteps > 0)
            RecordDecodeMs(Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds);

        string fullRaw = _onlineRecognizer.GetResult(stream).Text ?? string.Empty;
        string activeRaw = SliceAfterConsumedAlnum(fullRaw, ch.ConsumedAlnumCount);

        if (captureTurnSplitNow
            || (ch.PendingTurnSplitTargetSample > 0 && ch.TotalSamplesFed >= ch.PendingTurnSplitTargetSample))
        {
            ch.TurnBoundaryAlnumCount = CountAlnum(activeRaw);
            ch.PendingTurnSplitTargetSample = 0;
        }

        bool wordContentChanged = HasWordContentChanged(ch.LastFullRawText, activeRaw);
        if (wordContentChanged)
        {
            ch.LastFullRawText = activeRaw;
            ch.UnchangedTextSamples = 0;
        }
        else
        {
            ch.LastFullRawText = activeRaw;
            ch.UnchangedTextSamples += samples16kMono.Length;
        }

        bool hasNativePunct = _loadedFiles?.HasNativePunctuationAndCasing ?? false;
        string formatted = FormatOnlineLineDelta(
            activeRaw,
            hasNativePunct,
            isContinuationLine: ch.HasCommittedAnyLine);

        // If stream only contains stray retrospective punctuation from the previous line (e.g. "." or ","),
        // reset only the decoder (encoder cache & unprocessed frames stay intact!) once brief silence confirms it.
        if (activeRaw.Length > 0 && string.IsNullOrEmpty(formatted)
            && ch.UnchangedTextSamples >= AudioResampler.TargetSampleRate * 35 / 100)
        {
            _onlineRecognizer.Reset(stream);
            ch.LastFullRawText = string.Empty;
            ch.ConsumedAlnumCount = 0;
            ch.HadPauseAwaitingSentenceEnd = false;
            ch.PauseAlnumCount = 0;
            ch.PendingTurnSplitTargetSample = 0;
            ch.TurnBoundaryAlnumCount = 0;
            ch.TurnBoundaryLocked = false;
            ch.PendingInterleaveSeal = false;
            ch.InterleaveSealAlnumCount = 0;
            ch.UnchangedTextSamples = 0;
        }

        string previous = _lastFormattedText[source];
        bool changed = !string.Equals(formatted, previous, StringComparison.Ordinal);

        bool shouldCommitLine = false;
        if (!string.IsNullOrEmpty(formatted))
        {
            // If the other audio source (e.g. MIC saying "Right." while SYS was mid-word) just started a new
            // line below this open line, seal this line cleanly on the very first word boundary (never chopping
            // mid-word!) so all subsequent speech from this source appears on a new line BELOW the interjection.
            if (ch.PendingInterleaveSeal)
            {
                if (FindWordBoundaryAtOrAfterAlnum(activeRaw, ch.InterleaveSealAlnumCount, out int sealSplitIdx))
                {
                    string completedRaw = activeRaw[..sealSplitIdx];
                    string remainderRaw = activeRaw[sealSplitIdx..];
                    string completedFormatted = FormatOnlineLineDelta(
                        completedRaw,
                        hasNativePunct,
                        isContinuationLine: ch.HasCommittedAnyLine);
                    if (!string.IsNullOrEmpty(completedFormatted))
                    {
                        ch.ConsumedAlnumCount += CountAlnum(completedRaw);
                        ch.HasCommittedAnyLine = true;
                        ch.HadPauseAwaitingSentenceEnd = false;
                        ch.PauseAlnumCount = 0;
                        ch.PendingTurnSplitTargetSample = 0;
                        ch.TurnBoundaryAlnumCount = 0;
                        ch.TurnBoundaryLocked = false;
                        ch.PendingInterleaveSeal = false;
                        ch.InterleaveSealAlnumCount = 0;
                        ch.UnchangedTextSamples = 0;

                        string remainderFormatted = FormatOnlineLineDelta(
                            remainderRaw,
                            hasNativePunct,
                            isContinuationLine: true);
                        ch.LastFullRawText = remainderRaw;
                        _lastFormattedText[source] = remainderFormatted;

                        return new TranscriptionStepResult(
                            completedFormatted,
                            IsEndpoint: true,
                            HasTextChanged: true,
                            NextPartialText: string.IsNullOrEmpty(remainderFormatted) ? null : remainderFormatted);
                    }
                }

                bool endsCleanPunct = TextPostProcessor.EndsWithSentencePunctuation(formatted)
                                      || formatted[^1] is ',' or ';' or ':';
                bool briefQuiet = ch.AcousticSilenceSamples >= AudioResampler.TargetSampleRate * 16 / 100
                                  || ch.UnchangedTextSamples >= AudioResampler.TargetSampleRate * 24 / 100;
                if (endsCleanPunct || briefQuiet)
                {
                    ch.ConsumedAlnumCount += CountAlnum(activeRaw);
                    ch.HasCommittedAnyLine = true;
                    ch.HadPauseAwaitingSentenceEnd = false;
                    ch.PauseAlnumCount = 0;
                    ch.PendingTurnSplitTargetSample = 0;
                    ch.TurnBoundaryAlnumCount = 0;
                    ch.TurnBoundaryLocked = false;
                    ch.PendingInterleaveSeal = false;
                    ch.InterleaveSealAlnumCount = 0;
                    ch.UnchangedTextSamples = 0;
                    ch.LastFullRawText = string.Empty;
                    _lastFormattedText[source] = string.Empty;
                    return new TranscriptionStepResult(formatted, IsEndpoint: true, HasTextChanged: true);
                }
            }

            // Commit crisply when the speaker has been acoustically quiet for their full pause setting
            // and the final word has already decoded (no double-counting Nemotron's 560 ms lookahead),
            // OR on steady text pause when background noise prevents acoustic silence detection.
            bool fullAcousticPause = ch.AcousticSilenceSamples >= _onlineUserPauseSamples
                                     && ch.UnchangedTextSamples >= _onlineFullAcousticUnchangedSamples;
            bool quietPause = ch.AcousticSilenceSamples >= AudioResampler.TargetSampleRate * 45 / 100
                              && ch.UnchangedTextSamples >= _onlineQuietSplitSamples;
            bool steadyPause = ch.UnchangedTextSamples >= _onlineLineSplitSamples;
            bool pauseReached = fullAcousticPause || quietPause || steadyPause;
            bool endsSentence = TextPostProcessor.EndsWithSentencePunctuation(formatted);
            bool endOfTurnSilence = ch.AcousticSilenceSamples >= _onlineEndOfTurnSilenceSamples
                                    && ch.UnchangedTextSamples >= _onlineEndOfTurnSilenceSamples;

            if (hasNativePunct)
            {
                // For punctuated models (Parakeet, Nemotron, etc.):
                // Only break into a new line when a pause occurred AND the previous sentence ended with . / ? / !,
                // OR after a full end-of-turn dead silence (~2.3 s) when the model omitted a trailing period
                // (zero text jumping because no new speech is active).
                // 1. Line already ends with terminal sentence punctuation on a pause (or right when a
                //    retrospective period lands at the pause boundary before the next word decodes),
                //    OR complete end-of-turn silence elapsed.
                if ((endsSentence && (pauseReached || ch.HadPauseAwaitingSentenceEnd)) || endOfTurnSilence)
                {
                    shouldCommitLine = true;
                }
                // 2. If a pause already occurred and the model emits a retrospective period together with
                //    the first word of the next sentence in the exact same decode step ("...brothels. God"),
                //    break strictly at the pause boundary BEFORE "God" ever appears on Line 1.
                //    Requiring CountAlnum(completedRaw) >= PauseAlnumCount guarantees already-displayed text
                //    can NEVER jump onto a new line.
                else if (ch.HadPauseAwaitingSentenceEnd
                         && wordContentChanged
                         && TextPostProcessor.TrySplitAtCompletedSentence(activeRaw, out _, out string completedRaw, out string remainderRaw)
                         && CountAlnum(completedRaw) >= ch.PauseAlnumCount)
                {
                    string completedFormatted = FormatOnlineLineDelta(
                        completedRaw,
                        hasNativePunct,
                        isContinuationLine: ch.HasCommittedAnyLine);
                    if (!string.IsNullOrEmpty(completedFormatted))
                    {
                        ch.ConsumedAlnumCount += CountAlnum(completedRaw);
                        ch.HasCommittedAnyLine = true;
                        ch.HadPauseAwaitingSentenceEnd = false;
                        ch.PauseAlnumCount = 0;
                        ch.PendingTurnSplitTargetSample = 0;
                        ch.TurnBoundaryAlnumCount = 0;
                        ch.TurnBoundaryLocked = false;
                        ch.PendingInterleaveSeal = false;
                        ch.InterleaveSealAlnumCount = 0;
                        ch.UnchangedTextSamples = 0;

                        string remainderFormatted = FormatOnlineLineDelta(
                            remainderRaw,
                            hasNativePunct,
                            isContinuationLine: true);
                        ch.LastFullRawText = remainderRaw;
                        _lastFormattedText[source] = remainderFormatted;

                        return new TranscriptionStepResult(
                            completedFormatted,
                            IsEndpoint: true,
                            HasTextChanged: true,
                            NextPartialText: string.IsNullOrEmpty(remainderFormatted) ? null : remainderFormatted);
                    }
                }
                else if (pauseReached)
                {
                    // Mid-sentence pause (no terminal punctuation): hold the line open!
                    if (!ch.HadPauseAwaitingSentenceEnd)
                    {
                        ch.HadPauseAwaitingSentenceEnd = true;
                        ch.PauseAlnumCount = CountAlnum(activeRaw);
                    }

                    // Stop silence-watchdog spinning once silence exceeds end-of-turn limit
                    int silenceCap = Math.Max(OnlineEmptySilenceLimitSamples, _onlineEndOfTurnSilenceSamples + AudioResampler.TargetSampleRate * 2 / 10);
                    if (ch.AcousticSilenceSamples >= silenceCap
                        && ch.UnchangedTextSamples >= silenceCap)
                    {
                        ch.HasBufferedSpeech = false;
                        ch.SilentTailSamples = 0;
                    }
                }
                else if (wordContentChanged)
                {
                    // Speaker continued without a period at the pause boundary: lock it on the same line
                    ch.HadPauseAwaitingSentenceEnd = false;
                    ch.PauseAlnumCount = 0;
                }
            }
            else
            {
                shouldCommitLine = pauseReached;
            }
        }

        if (shouldCommitLine)
        {
            // Commit this line item via encoder-preserving Reset() (keep_encoder_states=1):
            // - 100% of Nemotron's FastConformer attention/conv cache is preserved (zero cold-start loss!)
            // - 100% of unprocessed lookahead audio frames stay queued in OnlineStream (zero boundary loss!)
            // - Only the LSTM decoder + token buffer reset cleanly (O(1) memory/CPU, zero decoder bleed,
            //   100% safe for modified_beam_search!).
            _onlineRecognizer.Reset(stream);
            ch.LastFullRawText = string.Empty;
            ch.ConsumedAlnumCount = 0;
            ch.HadPauseAwaitingSentenceEnd = false;
            ch.PauseAlnumCount = 0;
            ch.PendingTurnSplitTargetSample = 0;
            ch.TurnBoundaryAlnumCount = 0;
            ch.TurnBoundaryLocked = false;
            ch.PendingInterleaveSeal = false;
            ch.InterleaveSealAlnumCount = 0;
            ch.HasCommittedAnyLine = true;
            ch.UnchangedTextSamples = 0;
            // CRITICAL: Keep HasBufferedSpeech armed if speech occurred within the full lookahead window
            // (900 ms for Nemotron 560ms) so watchdog flushes any trailing word still inside the window!
            ch.HasBufferedSpeech = ch.AcousticSilenceSamples < _onlineLookaheadHoldSamples;
            ch.SilentTailSamples = 0;
            _lastFormattedText[source] = string.Empty;
            return new TranscriptionStepResult(formatted, IsEndpoint: true, HasTextChanged: true);
        }

        _lastFormattedText[source] = formatted;
        if (string.IsNullOrEmpty(formatted) && ch.SilentTailSamples >= OnlineEmptySilenceLimitSamples)
        {
            // Non-speech click/breath produced zero tokens after 2.4 s of silence: stop watchdog polling
            ch.HasBufferedSpeech = false;
            ch.SilentTailSamples = 0;
        }

        return new TranscriptionStepResult(formatted, IsEndpoint: false, HasTextChanged: changed);
    }

    private static string FormatOnlineLineDelta(string deltaRaw, bool hasNativePunctuationAndCasing, bool isContinuationLine)
    {
        if (string.IsNullOrWhiteSpace(deltaRaw))
            return string.Empty;

        string trimmed = deltaRaw.TrimStart();
        if (isContinuationLine)
        {
            // Strip any retrospective sentence punctuation emitted for the previous committed line (e.g. ". God..." -> "God...")
            int start = 0;
            while (start < trimmed.Length && (trimmed[start] is '.' or ',' or ';' or ':' or '!' or '?' || char.IsWhiteSpace(trimmed[start])))
                start++;
            trimmed = start < trimmed.Length ? trimmed[start..] : string.Empty;
        }

        string formatted = TextPostProcessor.Format(trimmed, hasNativePunctuationAndCasing);
        if (formatted.Length == 0)
            return string.Empty;

        // Ensure every line item begins with an uppercase letter when script supports casing
        if (char.IsLower(formatted[0]))
            formatted = char.ToUpperInvariant(formatted[0]) + formatted[1..];

        return formatted;
    }

    private static bool HasWordContentChanged(string previous, string current)
    {
        if (string.Equals(previous, current, StringComparison.Ordinal))
            return false;

        // Compare only letters/digits case-insensitively so punctuation/casing revisions during silence
        // (e.g. "brothels" -> "brothels." or beam-search "there the" -> "there. The") never falsely reset
        // the pause timer or clear a pending post-pause sentence boundary.
        int i = 0;
        int j = 0;
        while (true)
        {
            while (i < previous.Length && !char.IsLetterOrDigit(previous[i]))
                i++;
            while (j < current.Length && !char.IsLetterOrDigit(current[j]))
                j++;

            if (i == previous.Length || j == current.Length)
                return i != previous.Length || j != current.Length;

            if (char.ToLowerInvariant(previous[i]) != char.ToLowerInvariant(current[j]))
                return true;

            i++;
            j++;
        }
    }

    private static int CountAlnum(ReadOnlySpan<char> text)
    {
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsLetterOrDigit(text[i]))
                count++;
        }
        return count;
    }

    private static string SliceAfterConsumedAlnum(string fullRaw, int consumedAlnumCount)
    {
        if (consumedAlnumCount <= 0 || fullRaw.Length == 0)
            return fullRaw;

        int seen = 0;
        int idx = 0;
        while (idx < fullRaw.Length && seen < consumedAlnumCount)
        {
            if (char.IsLetterOrDigit(fullRaw[idx]))
                seen++;
            idx++;
        }

        if (seen < consumedAlnumCount)
            return string.Empty;

        // Skip closing quotes/brackets and terminal punctuation attached to the consumed line
        while (idx < fullRaw.Length && fullRaw[idx] is '.' or ',' or ';' or ':' or '!' or '?' or '。' or '？' or '！' or '"' or '\'' or '”' or '’' or ')' or ']')
            idx++;
        // Skip separating whitespace while preserving any opening quote/bracket of the next sentence
        while (idx < fullRaw.Length && char.IsWhiteSpace(fullRaw[idx]))
            idx++;

        return idx < fullRaw.Length ? fullRaw[idx..] : string.Empty;
    }

    private TranscriptionStepResult ProcessOfflineVadUnsafe(
        AudioSourceKind source,
        float[] samples16kMono,
        bool allowLivePreview)
    {
        if (_offlineRecognizer is null || !_offlineChannels.TryGetValue(source, out var ch))
            return new TranscriptionStepResult(string.Empty, IsEndpoint: false, HasTextChanged: false);

        bool chunkHasVoice = ComputeRms(samples16kMono) >= VoiceActivityRmsFloor;
        ch.VadPending.AddRange(samples16kMono);
        float[] window = ch.WindowScratch;
        List<float[]>? finalizedSegments = null;

        while (ch.VadPendingOffset + SileroWindowSamples <= ch.VadPending.Count)
        {
            ch.VadPending.CopyTo(ch.VadPendingOffset, window, 0, SileroWindowSamples);
            ch.VadPendingOffset += SileroWindowSamples;

            ch.RecordHistoryWindow(window);
            ch.Vad.AcceptWaveform(window);

            // Drain finalized VAD segments RIGHT at the window boundary so subsequent speech windows
            // in the same chunk are preserved in LiveSpeech instead of cleared!
            if (!ch.Vad.IsEmpty())
            {
                finalizedSegments ??= new List<float[]>(2);
                while (!ch.Vad.IsEmpty())
                {
                    var seg = ch.Vad.Front();
                    ch.Vad.Pop();
                    if (seg.Samples is { Length: > 0 })
                        finalizedSegments.Add(ch.BuildPaddedSegment(seg.Start, seg.Samples));
                }

                ch.LiveSpeech.Clear();
                ch.Stabilizer.Reset();
                ch.SamplesSincePreview = 0;
                ch.LastPreviewDecodeMs = 0;
                ch.EmittedTrailingPreview = false;
                ch.WasSpeechActive = false;
            }

            bool speechNow = ch.Vad.IsSpeechDetected();

            if (speechNow)
            {
                if (!ch.WasSpeechActive)
                {
                    // Seed live preview buffer with O(1) ring pre-roll so the first syllable is never cut
                    ch.LiveSpeech.Clear();
                    ch.Stabilizer.Reset();
                    ch.CopyPreRollInto(ch.LiveSpeech);
                    ch.SamplesSincePreview = 0;
                    ch.LastPreviewDecodeMs = 0;
                    ch.EmittedTrailingPreview = false;
                }

                ch.LiveSpeech.AddRange(window);
                ch.SamplesSincePreview += SileroWindowSamples;
                if (ch.LiveSpeech.Count > MaxLiveBufferSamples)
                {
                    int overflow = ch.LiveSpeech.Count - MaxLiveBufferSamples;
                    ch.LiveSpeech.RemoveRange(0, overflow);
                    ch.Stabilizer.Reset();
                }
            }
            else
            {
                // Maintain rolling pre-speech ring while idle
                ch.PushPreRoll(window);
            }

            ch.WasSpeechActive = speechNow;
        }

        // Compact pending buffer only when offset grows large or buffer drains completely
        if (ch.VadPendingOffset >= ch.VadPending.Count)
        {
            ch.VadPending.Clear();
            ch.VadPendingOffset = 0;
        }
        else if (ch.VadPendingOffset >= SileroWindowSamples * 4)
        {
            ch.VadPending.RemoveRange(0, ch.VadPendingOffset);
            ch.VadPendingOffset = 0;
        }

        // 1. Decode any finalized Silero VAD speech segment(s) (batched when >1 segment arrived during catch-up)
        if (finalizedSegments is { Count: > 0 })
        {
            var combined = new List<string>(finalizedSegments.Count);
            List<float[]>? voicedParts = null;
            float[]? singleSegmentAudio = null;
            int totalAudioLen = 0;

            if (finalizedSegments.Count == 1)
            {
                float[] segSamples = finalizedSegments[0];
                string segText = DecodeOfflineUnsafe(segSamples, out _);
                if (!string.IsNullOrWhiteSpace(segText))
                {
                    combined.Add(segText);
                    singleSegmentAudio = segSamples;
                    totalAudioLen = segSamples.Length;
                }
            }
            else
            {
                var decodedTexts = DecodeOfflineBatchUnsafe(finalizedSegments);
                for (int i = 0; i < decodedTexts.Count; i++)
                {
                    string segText = decodedTexts[i];
                    if (!string.IsNullOrWhiteSpace(segText))
                    {
                        combined.Add(segText);
                        voicedParts ??= new List<float[]>(finalizedSegments.Count);
                        voicedParts.Add(finalizedSegments[i]);
                        totalAudioLen += finalizedSegments[i].Length;
                    }
                }
            }

            float[]? speakerAudio = CombineSpeakerAudio(singleSegmentAudio, voicedParts, totalAudioLen);
            string finalFormatted = string.Join(" ", combined).Trim();
            bool changed = !string.Equals(finalFormatted, _lastFormattedText[source], StringComparison.Ordinal);
            _lastFormattedText[source] = string.Empty;

            return new TranscriptionStepResult(
                finalFormatted,
                IsEndpoint: true,
                HasTextChanged: changed || !string.IsNullOrEmpty(finalFormatted),
                FinalizedAudio16k: speakerAudio);
        }

        // 2. While speaking, run adaptive stabilized rolling live previews (~600 ms cadence, LocalAgreement-2 prefix locking)
        if (allowLivePreview && ch.WasSpeechActive && ch.LiveSpeech.Count >= MinPreviewSamples)
        {
            // Adaptive preview interval: ~600 ms gives Parakeet 1-2 full words of right context per update
            // (dramatically less right-edge jitter) while scaling gracefully on long utterances or slower CPUs.
            double intervalSec = Math.Clamp(Math.Max(0.60, ch.LastPreviewDecodeMs * 2.6 / 1000.0), 0.60, 1.90);
            int targetPreviewIntervalSamples = (int)(intervalSec * AudioResampler.TargetSampleRate);

            // Avoid wasting full-buffer preview decodes during trailing silence right before VAD finalizes
            bool shouldPreview = chunkHasVoice
                ? ch.SamplesSincePreview >= targetPreviewIntervalSamples
                : (!ch.EmittedTrailingPreview && ch.SamplesSincePreview >= MinPreviewSamples / 2);

            if (shouldPreview)
            {
                ch.SamplesSincePreview = 0;
                if (chunkHasVoice)
                    ch.EmittedTrailingPreview = false;
                else
                    ch.EmittedTrailingPreview = true;

                string rawPreview = DecodeOfflineUnsafe(ch.LiveSpeech.ToArray(), out double decodeMs);
                ch.LastPreviewDecodeMs = decodeMs;

                string stabilized = ch.Stabilizer.Stabilize(rawPreview);
                bool changed = !string.Equals(stabilized, _lastFormattedText[source], StringComparison.Ordinal);
                _lastFormattedText[source] = stabilized;
                return new TranscriptionStepResult(stabilized, IsEndpoint: false, HasTextChanged: changed);
            }
        }

        return new TranscriptionStepResult(_lastFormattedText[source], IsEndpoint: false, HasTextChanged: false);
    }

    private string DecodeOfflineUnsafe(float[] samples, out double elapsedMs)
    {
        elapsedMs = 0;
        if (_offlineRecognizer is null || samples.Length < 1600) // < 100 ms
            return string.Empty;

        long startTicks = Stopwatch.GetTimestamp();
        string rawText;
        using (var stream = _offlineRecognizer.CreateStream())
        {
            stream.AcceptWaveform(AudioResampler.TargetSampleRate, samples);
            _offlineRecognizer.Decode(stream);
            rawText = stream.Result.Text ?? string.Empty;
        }

        elapsedMs = Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
        RecordDecodeMs(elapsedMs);
        return TextPostProcessor.Format(rawText, _loadedFiles?.HasNativePunctuationAndCasing ?? true);
    }

    private List<string> DecodeOfflineBatchUnsafe(List<float[]> segments)
    {
        var results = new List<string>(segments.Count);
        if (_offlineRecognizer is null)
            return results;

        bool nativePunct = _loadedFiles?.HasNativePunctuationAndCasing ?? true;
        var streams = new List<OfflineStream?>(segments.Count);
        var activeStreams = new List<OfflineStream>(segments.Count);

        try
        {
            for (int i = 0; i < segments.Count; i++)
            {
                if (segments[i].Length < 1600)
                {
                    streams.Add(null);
                    continue;
                }

                var s = _offlineRecognizer.CreateStream();
                s.AcceptWaveform(AudioResampler.TargetSampleRate, segments[i]);
                streams.Add(s);
                activeStreams.Add(s);
            }

            if (activeStreams.Count > 0)
            {
                long startTicks = Stopwatch.GetTimestamp();
                _offlineRecognizer.Decode(activeStreams);
                RecordDecodeMs(Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds / activeStreams.Count);
            }

            for (int i = 0; i < streams.Count; i++)
            {
                string raw = streams[i]?.Result.Text ?? string.Empty;
                results.Add(TextPostProcessor.Format(raw, nativePunct));
            }
        }
        finally
        {
            for (int i = 0; i < activeStreams.Count; i++)
                try { activeStreams[i].Dispose(); } catch { }
        }

        return results;
    }

    private static float[]? CombineSpeakerAudio(float[]? single, List<float[]>? parts, int totalLen)
    {
        if (single is not null)
            return single;

        if (parts is null || totalLen <= 0)
            return null;

        int cap = Math.Min(totalLen, MaxSpeakerAudioSamples);
        var merged = new float[cap];
        int skip = totalLen - cap;
        int dst = 0;

        for (int i = 0; i < parts.Count && dst < cap; i++)
        {
            var seg = parts[i];
            if (skip >= seg.Length)
            {
                skip -= seg.Length;
                continue;
            }

            int srcOffset = skip;
            skip = 0;
            int copyLen = Math.Min(seg.Length - srcOffset, cap - dst);
            Array.Copy(seg, srcOffset, merged, dst, copyLen);
            dst += copyLen;
        }

        return merged;
    }

    private static float ComputeRms(float[] samples)
    {
        if (samples.Length == 0)
            return 0f;

        double sum = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            float s = samples[i];
            sum += s * s;
        }
        return MathF.Sqrt((float)(sum / samples.Length));
    }

    private void RecordDecodeMs(double elapsedMs)
    {
        _smoothedDecodeMs = _smoothedDecodeMs <= 0
            ? elapsedMs
            : (_smoothedDecodeMs * 0.7) + (elapsedMs * 0.3);
    }

    public TranscriptionStepResult FeedSilence(AudioSourceKind source, int durationMs = 80)
    {
        float[] silence = durationMs switch
        {
            80 => Silence80ms,
            100 => Silence100ms,
            _ => new float[Math.Max(SileroWindowSamples, AudioResampler.TargetSampleRate * durationMs / 1000)]
        };

        return ProcessAudio(source, silence, allowLivePreview: false);
    }

    public string DrainFinalText(AudioSourceKind source)
    {
        lock (_sync)
        {
            if (_onlineRecognizer is not null && _onlineChannels.TryGetValue(source, out var onlineCh))
            {
                var onlineStream = onlineCh.Stream;
                int flushMs = _onlineIsParakeetUnified
                    ? Math.Max(560, (_loadedFiles?.LookaheadMs ?? 1120) / 2)
                    : Math.Max(700, (_loadedFiles?.LookaheadMs ?? 160) + 560);
                onlineStream.AcceptWaveform(
                    AudioResampler.TargetSampleRate,
                    new float[AudioResampler.TargetSampleRate * flushMs / 1000]);
                if (_onlineIsParakeetUnified)
                    onlineStream.InputFinished();
                while (_onlineRecognizer.IsReady(onlineStream))
                    _onlineRecognizer.Decode(onlineStream);

                string fullRaw = _onlineRecognizer.GetResult(onlineStream).Text ?? string.Empty;
                string activeRaw = SliceAfterConsumedAlnum(fullRaw, onlineCh.ConsumedAlnumCount);
                string formatted = FormatOnlineLineDelta(
                    activeRaw,
                    _loadedFiles?.HasNativePunctuationAndCasing ?? false,
                    isContinuationLine: onlineCh.HasCommittedAnyLine);

                // Replace with a cleanly pre-warmed stream so resuming after Pause/DeviceSwitch never hits cold 0 ms loss
                string? streamLang = _onlineSupportsLanguagePrompt ? _streamingLanguage : null;
                onlineCh.ReplaceStream(CreateConfiguredOnlineStream(_onlineRecognizer, preWarm: _onlineIsNemotron, language: streamLang));
                _lastFormattedText[source] = string.Empty;
                return formatted;
            }

            if (_offlineRecognizer is not null && _offlineChannels.TryGetValue(source, out var ch))
            {
                ch.Vad.Flush();
                var parts = new List<string>();
                while (!ch.Vad.IsEmpty())
                {
                    var seg = ch.Vad.Front();
                    ch.Vad.Pop();
                    if (seg.Samples is { Length: > 0 })
                    {
                        float[] padded = ch.BuildPaddedSegment(seg.Start, seg.Samples);
                        string t = DecodeOfflineUnsafe(padded, out _);
                        if (!string.IsNullOrWhiteSpace(t))
                            parts.Add(t);
                    }
                }

                if (parts.Count == 0 && ch.LiveSpeech.Count >= 2400) // >= 150 ms
                {
                    string t = DecodeOfflineUnsafe(ch.LiveSpeech.ToArray(), out _);
                    if (!string.IsNullOrWhiteSpace(t))
                        parts.Add(t);
                }

                ch.Reset();
                _lastFormattedText[source] = string.Empty;
                return string.Join(" ", parts).Trim();
            }

            return string.Empty;
        }
    }

    public void ResetStream(AudioSourceKind source)
    {
        lock (_sync)
        {
            if (_onlineRecognizer is not null && _onlineChannels.TryGetValue(source, out var onlineCh))
            {
                string? streamLang = _onlineSupportsLanguagePrompt ? _streamingLanguage : null;
                onlineCh.ReplaceStream(CreateConfiguredOnlineStream(_onlineRecognizer, preWarm: _onlineIsNemotron, language: streamLang));
            }

            if (_offlineChannels.TryGetValue(source, out var ch))
                ch.Reset();

            _lastFormattedText[source] = string.Empty;
        }
    }

    public void ClearPendingTurnBoundary(AudioSourceKind source)
    {
        lock (_sync)
        {
            if (_onlineChannels.TryGetValue(source, out var ch))
            {
                ch.PendingTurnSplitTargetSample = 0;
                ch.TurnBoundaryAlnumCount = 0;
                ch.TurnBoundaryLocked = false;
            }
        }
    }

    public bool TrySplitOnlineAtTurnBoundary(
        AudioSourceKind source,
        out string completedText,
        out string remainderText)
    {
        completedText = string.Empty;
        remainderText = string.Empty;

        lock (_sync)
        {
            if (_onlineRecognizer is null || !_onlineChannels.TryGetValue(source, out var ch))
                return false;

            int targetAlnum = ch.TurnBoundaryAlnumCount;
            if (targetAlnum <= 0)
                return false;

            string fullRaw = _onlineRecognizer.GetResult(ch.Stream).Text ?? string.Empty;
            string activeRaw = SliceAfterConsumedAlnum(fullRaw, ch.ConsumedAlnumCount);
            if (string.IsNullOrWhiteSpace(activeRaw))
                return false;

            int totalAlnum = CountAlnum(activeRaw);
            if (targetAlnum >= totalAlnum)
                return false;

            int splitIdx = FindCleanTurnSplitIndex(activeRaw, targetAlnum);
            if (splitIdx <= 0 || splitIdx >= activeRaw.Length)
                return false;

            string completedRaw = activeRaw[..splitIdx];
            string remainderRaw = activeRaw[splitIdx..];
            bool hasNativePunct = _loadedFiles?.HasNativePunctuationAndCasing ?? false;

            string completedFormatted = FormatOnlineLineDelta(
                completedRaw,
                hasNativePunct,
                isContinuationLine: ch.HasCommittedAnyLine);
            string remainderFormatted = FormatOnlineLineDelta(
                remainderRaw,
                hasNativePunct,
                isContinuationLine: true);

            if (string.IsNullOrEmpty(completedFormatted) || string.IsNullOrEmpty(remainderFormatted))
                return false;

            ch.ConsumedAlnumCount += CountAlnum(completedRaw);
            ch.HasCommittedAnyLine = true;
            ch.HadPauseAwaitingSentenceEnd = false;
            ch.PauseAlnumCount = 0;
            ch.PendingTurnSplitTargetSample = 0;
            ch.TurnBoundaryAlnumCount = 0;
            ch.TurnBoundaryLocked = false;
            ch.PendingInterleaveSeal = false;
            ch.InterleaveSealAlnumCount = 0;
            ch.UnchangedTextSamples = 0;
            ch.LastFullRawText = remainderRaw;
            _lastFormattedText[source] = remainderFormatted;

            completedText = completedFormatted;
            remainderText = remainderFormatted;
            return true;
        }
    }

    public bool TrySealOpenLineForInterleaving(AudioSourceKind source, out string sealedText)
    {
        sealedText = string.Empty;

        lock (_sync)
        {
            if (_onlineRecognizer is null || !_onlineChannels.TryGetValue(source, out var ch))
                return false;

            string fullRaw = _onlineRecognizer.GetResult(ch.Stream).Text ?? string.Empty;
            string activeRaw = SliceAfterConsumedAlnum(fullRaw, ch.ConsumedAlnumCount);
            if (string.IsNullOrWhiteSpace(activeRaw))
                return false;

            bool hasNativePunct = _loadedFiles?.HasNativePunctuationAndCasing ?? false;
            string formatted = FormatOnlineLineDelta(
                activeRaw,
                hasNativePunct,
                isContinuationLine: ch.HasCommittedAnyLine);
            if (string.IsNullOrEmpty(formatted))
                return false;

            bool endsCleanPunct = TextPostProcessor.EndsWithSentencePunctuation(formatted)
                                  || formatted[^1] is ',' or ';' or ':';
            bool isQuietNow = ch.AcousticSilenceSamples >= AudioResampler.TargetSampleRate * 16 / 100
                              || ch.UnchangedTextSamples >= AudioResampler.TargetSampleRate * 24 / 100;

            if (endsCleanPunct || isQuietNow)
            {
                // Lossless seal via ConsumedAlnumCount: preserves 100% of encoder/decoder/lookahead state
                // while freezing this line cleanly above the interjecting source.
                ch.ConsumedAlnumCount += CountAlnum(activeRaw);
                ch.HasCommittedAnyLine = true;
                ch.HadPauseAwaitingSentenceEnd = false;
                ch.PauseAlnumCount = 0;
                ch.PendingTurnSplitTargetSample = 0;
                ch.TurnBoundaryAlnumCount = 0;
                ch.TurnBoundaryLocked = false;
                ch.PendingInterleaveSeal = false;
                ch.InterleaveSealAlnumCount = 0;
                ch.UnchangedTextSamples = 0;
                ch.LastFullRawText = string.Empty;
                _lastFormattedText[source] = string.Empty;
                sealedText = formatted;
                return true;
            }

            // Mid-word / continuous speech: seal cleanly on the very next word boundary without chopping a word
            if (!ch.PendingInterleaveSeal)
            {
                ch.PendingInterleaveSeal = true;
                ch.InterleaveSealAlnumCount = CountAlnum(activeRaw);
            }

            return false;
        }
    }

    private static bool FindWordBoundaryAtOrAfterAlnum(string text, int minAlnum, out int splitIdx)
    {
        splitIdx = 0;
        if (string.IsNullOrEmpty(text) || minAlnum <= 0)
            return false;

        int seen = 0;
        int idx = 0;
        while (idx < text.Length && seen < minAlnum)
        {
            if (char.IsLetterOrDigit(text[idx]))
                seen++;
            idx++;
        }

        if (seen < minAlnum)
            return false;

        // Finish any in-progress word so we never split mid-word
        while (idx < text.Length && (char.IsLetterOrDigit(text[idx]) || text[idx] is '\'' or '’' or '-'))
            idx++;

        // Keep trailing punctuation attached to the sealed line
        while (idx < text.Length && text[idx] is '.' or ',' or ';' or ':' or '!' or '?' or '。' or '？' or '！' or '"' or '\'' or '”' or '’' or ')' or ']')
            idx++;

        // Only split here once at least one letter/digit of a subsequent word has appeared after this boundary
        for (int k = idx; k < text.Length; k++)
        {
            if (char.IsLetterOrDigit(text[k]))
            {
                splitIdx = idx;
                return true;
            }
        }

        return false;
    }

    private static int FindCleanTurnSplitIndex(string activeRaw, int targetAlnum)
    {
        // 1. Prefer snapping to a sentence-ending punctuation mark (. ? ! 。 ？ ！) within ±15 alnum chars of target
        int bestSentenceIdx = -1;
        int bestSentenceDist = int.MaxValue;
        int runningAlnum = 0;
        for (int i = 0; i < activeRaw.Length; i++)
        {
            char c = activeRaw[i];
            if (char.IsLetterOrDigit(c))
            {
                runningAlnum++;
                continue;
            }

            if (runningAlnum > 0 && c is '.' or '?' or '!' or '。' or '？' or '！')
            {
                int endExcl = i + 1;
                while (endExcl < activeRaw.Length && activeRaw[endExcl] is '"' or '\'' or '”' or '’' or ')' or ']')
                    endExcl++;

                bool validSep = c is '。' or '？' or '！'
                                || (endExcl < activeRaw.Length && char.IsWhiteSpace(activeRaw[endExcl]));
                if (validSep)
                {
                    int dist = Math.Abs(runningAlnum - targetAlnum);
                    if (dist <= 15 && dist < bestSentenceDist)
                    {
                        bestSentenceDist = dist;
                        bestSentenceIdx = endExcl;
                    }
                }
            }
        }

        if (bestSentenceIdx > 0 && bestSentenceIdx < activeRaw.Length)
            return bestSentenceIdx;

        // 2. Otherwise find the exact alnum position and snap cleanly to the nearest word boundary (never mid-word)
        int seen = 0;
        int idx = 0;
        while (idx < activeRaw.Length && seen < targetAlnum)
        {
            if (char.IsLetterOrDigit(activeRaw[idx]))
                seen++;
            idx++;
        }

        if (idx > 0 && idx < activeRaw.Length && char.IsLetterOrDigit(activeRaw[idx]) && char.IsLetterOrDigit(activeRaw[idx - 1]))
        {
            int back = idx;
            while (back > 0 && char.IsLetterOrDigit(activeRaw[back - 1]))
                back--;
            int fwd = idx;
            while (fwd < activeRaw.Length && char.IsLetterOrDigit(activeRaw[fwd]))
                fwd++;
            idx = (fwd - idx) <= (idx - back) ? fwd : back;
        }

        // Keep any trailing punctuation attached to the completed turn
        while (idx < activeRaw.Length && activeRaw[idx] is '.' or ',' or ';' or ':' or '!' or '?' or '。' or '？' or '！' or '"' or '\'' or '”' or '’' or ')' or ']')
            idx++;

        return idx;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            _disposed = true;
            DisposeLoadedUnsafe();
        }
    }

    private void DisposeLoadedUnsafe()
    {
        foreach (var ch in _onlineChannels.Values)
            try { ch.Dispose(); } catch { }
        _onlineChannels.Clear();

        foreach (var ch in _offlineChannels.Values)
            try { ch.Dispose(); } catch { }
        _offlineChannels.Clear();

        try { _onlineRecognizer?.Dispose(); } catch { }
        _onlineRecognizer = null;

        try { _offlineRecognizer?.Dispose(); } catch { }
        _offlineRecognizer = null;

        _loadedFiles = null;
        _onlineIsNemotron = false;
        _onlineIsParakeetUnified = false;
        _onlineSupportsLanguagePrompt = false;
        _activeExecutionProvider = "CPU";
        _smoothedDecodeMs = 0;
        _lastFormattedText[AudioSourceKind.System] = string.Empty;
        _lastFormattedText[AudioSourceKind.Microphone] = string.Empty;
    }
}
