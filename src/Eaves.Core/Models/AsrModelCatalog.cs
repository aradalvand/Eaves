namespace Eaves.Core.Models;

public static class AsrModelCatalog
{
    public const string DefaultModelId = "parakeet-unified-en-0.6b-560ms-int8";
    public const string DefaultStreamingLanguageCode = "auto";
    public const string SileroVadFileName = "silero_vad.onnx";
    public const string SileroVadDownloadUrl =
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx";

    /// <summary>
    /// Out-of-the-box languages supported by NVIDIA Nemotron 3.5 ASR Streaming 0.6B (32 locales).
    /// Codes match the model's embedded ONNX prompt_dictionary directly.
    /// </summary>
    public static IReadOnlyList<StreamingLanguageOption> StreamingLanguages { get; } =
    [
        new StreamingLanguageOption("auto", "Auto-detect (32 languages)", "Auto"),
        new StreamingLanguageOption("en", "English", "EN"),
        new StreamingLanguageOption("ar", "Arabic", "AR"),
        new StreamingLanguageOption("bg", "Bulgarian", "BG"),
        new StreamingLanguageOption("zh-CN", "Chinese (Mandarin)", "ZH"),
        new StreamingLanguageOption("hr", "Croatian", "HR"),
        new StreamingLanguageOption("cs", "Czech", "CS"),
        new StreamingLanguageOption("da", "Danish", "DA"),
        new StreamingLanguageOption("nl", "Dutch", "NL"),
        new StreamingLanguageOption("et", "Estonian", "ET"),
        new StreamingLanguageOption("fi", "Finnish", "FI"),
        new StreamingLanguageOption("fr", "French", "FR"),
        new StreamingLanguageOption("de", "German", "DE"),
        new StreamingLanguageOption("hi", "Hindi", "HI"),
        new StreamingLanguageOption("hu", "Hungarian", "HU"),
        new StreamingLanguageOption("it", "Italian", "IT"),
        new StreamingLanguageOption("ja-JP", "Japanese", "JA"),
        new StreamingLanguageOption("ko-KR", "Korean", "KO"),
        new StreamingLanguageOption("nb-NO", "Norwegian (Bokmål)", "NO"),
        new StreamingLanguageOption("pl", "Polish", "PL"),
        new StreamingLanguageOption("pt", "Portuguese", "PT"),
        new StreamingLanguageOption("ro", "Romanian", "RO"),
        new StreamingLanguageOption("ru", "Russian", "RU"),
        new StreamingLanguageOption("sk", "Slovak", "SK"),
        new StreamingLanguageOption("es", "Spanish", "ES"),
        new StreamingLanguageOption("sv", "Swedish", "SV"),
        new StreamingLanguageOption("tr", "Turkish", "TR"),
        new StreamingLanguageOption("uk", "Ukrainian", "UK"),
        new StreamingLanguageOption("vi-VN", "Vietnamese", "VI")
    ];

    public static StreamingLanguageOption FindLanguageOrDefault(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return StreamingLanguages[0];

        string trimmed = code.Trim();
        return StreamingLanguages.FirstOrDefault(l =>
                   string.Equals(l.Code, trimmed, StringComparison.OrdinalIgnoreCase))
               ?? StreamingLanguages.FirstOrDefault(l =>
                   l.Code.StartsWith(trimmed + "-", StringComparison.OrdinalIgnoreCase))
               ?? StreamingLanguages[0];
    }

    public static IReadOnlyList<AsrModelDescriptor> All { get; } =
    [
        // ═══ NVIDIA Parakeet Unified EN 0.6B (Recommended) ═══
        new AsrModelDescriptor(
            Id: "parakeet-unified-en-0.6b-560ms-int8",
            DisplayName: "NVIDIA Parakeet Unified 0.6B 560ms",
            Tagline: "Recommended · Highest-Accuracy Streaming (CUDA GPU · 6.52% WER)",
            Description: "NVIDIA Parakeet Unified 0.6B buffered streaming (560 ms latency, 5.6 s context). Top real-time English accuracy and punctuation on NVIDIA CUDA FP16 GPU (use 1120 ms or Nemotron on CPU-only PCs).",
            Architecture: AsrModelArchitecture.Transducer,
            ArchiveFolderName: "sherpa-onnx-nemo-parakeet-unified-en-0.6b-int8-streaming-560ms",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet-unified-en-0.6b-int8-streaming-560ms.tar.bz2",
            ApproximateDownloadBytes: 501_360_769,
            LatencyBadge: "Recommended · 560 ms",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 128,
            EncoderFile: "encoder.int8.onnx",
            DecoderFile: "decoder.int8.onnx",
            JoinerFile: "joiner.int8.onnx",
            ModelType: "parakeet_unified",
            LookaheadMs: 560,
            HuggingFaceRepoId: "nvidia/parakeet-unified-en-0.6b",
            FamilyId: "parakeet-unified-en-0.6b",
            FamilyDisplayName: "NVIDIA Parakeet Unified 0.6B",
            VariantLabel: "560 ms (Recommended · CUDA GPU)",
            VariantSelectorLabel: "Mode",
            IsFamilyDefault: true),

        new AsrModelDescriptor(
            Id: "parakeet-unified-en-0.6b-240ms-int8",
            DisplayName: "NVIDIA Parakeet Unified 0.6B 240ms",
            Tagline: "Ultra-Low Latency Streaming (CUDA GPU · 7.35% WER)",
            Description: "NVIDIA Parakeet Unified 0.6B buffered streaming (240 ms latency, 80 ms hop, 5.6 s context). Snappiest Parakeet streaming with native punctuation; requires NVIDIA CUDA FP16 GPU (heavy buffered recomputation).",
            Architecture: AsrModelArchitecture.Transducer,
            ArchiveFolderName: "sherpa-onnx-nemo-parakeet-unified-en-0.6b-int8-streaming-240ms",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet-unified-en-0.6b-int8-streaming-240ms.tar.bz2",
            ApproximateDownloadBytes: 501_358_456,
            LatencyBadge: "240 ms · GPU",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 128,
            EncoderFile: "encoder.int8.onnx",
            DecoderFile: "decoder.int8.onnx",
            JoinerFile: "joiner.int8.onnx",
            ModelType: "parakeet_unified",
            LookaheadMs: 240,
            HuggingFaceRepoId: "nvidia/parakeet-unified-en-0.6b",
            FamilyId: "parakeet-unified-en-0.6b",
            FamilyDisplayName: "NVIDIA Parakeet Unified 0.6B",
            VariantLabel: "240 ms (Ultra-Low Latency · GPU)",
            VariantSelectorLabel: "Mode"),

        new AsrModelDescriptor(
            Id: "parakeet-unified-en-0.6b-1120ms-int8",
            DisplayName: "NVIDIA Parakeet Unified 0.6B 1.1s",
            Tagline: "Max-Accuracy English Streaming (6.29% WER)",
            Description: "NVIDIA Parakeet Unified 0.6B buffered streaming (1.12 s latency, 5.6 s context). Highest English streaming accuracy with native punctuation; runs real-time on both CUDA GPU and fast CPUs.",
            Architecture: AsrModelArchitecture.Transducer,
            ArchiveFolderName: "sherpa-onnx-nemo-parakeet-unified-en-0.6b-int8-streaming-1120ms",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet-unified-en-0.6b-int8-streaming-1120ms.tar.bz2",
            ApproximateDownloadBytes: 501_356_335,
            LatencyBadge: "1.1s · Max Acc",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 128,
            EncoderFile: "encoder.int8.onnx",
            DecoderFile: "decoder.int8.onnx",
            JoinerFile: "joiner.int8.onnx",
            ModelType: "parakeet_unified",
            LookaheadMs: 1120,
            HuggingFaceRepoId: "nvidia/parakeet-unified-en-0.6b",
            FamilyId: "parakeet-unified-en-0.6b",
            FamilyDisplayName: "NVIDIA Parakeet Unified 0.6B",
            VariantLabel: "1120 ms Streaming (6.29% WER)",
            VariantSelectorLabel: "Mode"),

        new AsrModelDescriptor(
            Id: "parakeet-unified-en-0.6b-offline-int8",
            DisplayName: "NVIDIA Parakeet Unified 0.6B (VAD)",
            Tagline: "Offline Bidirectional (5.91% WER) · Silero VAD",
            Description: "NVIDIA Parakeet Unified 0.6B non-streaming paired with Silero VAD. Lowest English WER (5.91%) with full-sentence bidirectional context and lower CPU load than buffered streaming.",
            Architecture: AsrModelArchitecture.OfflineNemoTransducer,
            ArchiveFolderName: "sherpa-onnx-nemo-parakeet-unified-en-0.6b-int8-non-streaming",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet-unified-en-0.6b-int8-non-streaming.tar.bz2",
            ApproximateDownloadBytes: 501_350_460,
            LatencyBadge: "VAD · 5.91% WER",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 128,
            EncoderFile: "encoder.int8.onnx",
            DecoderFile: "decoder.int8.onnx",
            JoinerFile: "joiner.int8.onnx",
            ModelType: "nemo_transducer",
            LookaheadMs: 0,
            HuggingFaceRepoId: "nvidia/parakeet-unified-en-0.6b",
            FamilyId: "parakeet-unified-en-0.6b",
            FamilyDisplayName: "NVIDIA Parakeet Unified 0.6B",
            VariantLabel: "Offline VAD (5.91% WER)",
            VariantSelectorLabel: "Mode"),

        // ═══ NVIDIA Nemotron Speech Streaming 0.6B (English) ═══
        new AsrModelDescriptor(
            Id: "nemotron-speech-0.6b-560ms-int8",
            DisplayName: "NVIDIA Nemotron 0.6B 560ms",
            Tagline: "Best Low-CPU Cache-Aware Streaming + Punctuation",
            Description: "Purpose-built NVIDIA cache-aware streaming 0.6B FastConformer (128-mel). Smooth, stable real-time English captions with native punctuation and ultra-low CPU/GPU load.",
            Architecture: AsrModelArchitecture.Transducer,
            ArchiveFolderName: "sherpa-onnx-nemotron-speech-streaming-en-0.6b-560ms-int8-2026-04-25",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemotron-speech-streaming-en-0.6b-560ms-int8-2026-04-25.tar.bz2",
            ApproximateDownloadBytes: 463_945_051,
            LatencyBadge: "560 ms · Fast",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 128,
            EncoderFile: "encoder.int8.onnx",
            DecoderFile: "decoder.int8.onnx",
            JoinerFile: "joiner.int8.onnx",
            ModelType: "nemotron",
            LookaheadMs: 560,
            HuggingFaceRepoId: "nvidia/nemotron-speech-streaming-en-0.6b",
            FamilyId: "nemotron-speech-en-0.6b",
            FamilyDisplayName: "NVIDIA Nemotron 0.6B",
            VariantLabel: "560 ms (Balanced)",
            IsFamilyDefault: true),

        new AsrModelDescriptor(
            Id: "nemotron-speech-0.6b-160ms-int8",
            DisplayName: "NVIDIA Nemotron 0.6B 160ms",
            Tagline: "Ultra-Low Latency True Streaming + Punctuation",
            Description: "NVIDIA cache-aware streaming 0.6B FastConformer INT8 (160 ms lookahead, 128-mel). Snappier word-by-word English streaming with native punctuation.",
            Architecture: AsrModelArchitecture.Transducer,
            ArchiveFolderName: "sherpa-onnx-nemotron-speech-streaming-en-0.6b-160ms-int8-2026-04-25",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemotron-speech-streaming-en-0.6b-160ms-int8-2026-04-25.tar.bz2",
            ApproximateDownloadBytes: 463_945_198,
            LatencyBadge: "160 ms · Stream",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 128,
            EncoderFile: "encoder.int8.onnx",
            DecoderFile: "decoder.int8.onnx",
            JoinerFile: "joiner.int8.onnx",
            ModelType: "nemotron",
            LookaheadMs: 160,
            HuggingFaceRepoId: "nvidia/nemotron-speech-streaming-en-0.6b",
            FamilyId: "nemotron-speech-en-0.6b",
            FamilyDisplayName: "NVIDIA Nemotron 0.6B",
            VariantLabel: "160 ms (Low Latency)"),

        new AsrModelDescriptor(
            Id: "nemotron-speech-0.6b-80ms-int8",
            DisplayName: "NVIDIA Nemotron 0.6B 80ms",
            Tagline: "Instant 80ms True Streaming + Punctuation",
            Description: "NVIDIA cache-aware streaming 0.6B FastConformer INT8 (80 ms lookahead, 128-mel). Fastest word-by-word English response with native punctuation.",
            Architecture: AsrModelArchitecture.Transducer,
            ArchiveFolderName: "sherpa-onnx-nemotron-speech-streaming-en-0.6b-80ms-int8-2026-04-25",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemotron-speech-streaming-en-0.6b-80ms-int8-2026-04-25.tar.bz2",
            ApproximateDownloadBytes: 463_945_379,
            LatencyBadge: "80 ms · Instant",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 128,
            EncoderFile: "encoder.int8.onnx",
            DecoderFile: "decoder.int8.onnx",
            JoinerFile: "joiner.int8.onnx",
            ModelType: "nemotron",
            LookaheadMs: 80,
            HuggingFaceRepoId: "nvidia/nemotron-speech-streaming-en-0.6b",
            FamilyId: "nemotron-speech-en-0.6b",
            FamilyDisplayName: "NVIDIA Nemotron 0.6B",
            VariantLabel: "80 ms (Instant)"),

        new AsrModelDescriptor(
            Id: "nemotron-speech-0.6b-1120ms-int8",
            DisplayName: "NVIDIA Nemotron 0.6B 1120ms",
            Tagline: "Highest-Accuracy Cache-Aware Streaming (6.93% WER)",
            Description: "NVIDIA cache-aware streaming 0.6B FastConformer INT8 (1.12 s lookahead, 128-mel). Highest accuracy tier on Nemotron's low-CPU cache-aware architecture.",
            Architecture: AsrModelArchitecture.Transducer,
            ArchiveFolderName: "sherpa-onnx-nemotron-speech-streaming-en-0.6b-1120ms-int8-2026-04-25",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemotron-speech-streaming-en-0.6b-1120ms-int8-2026-04-25.tar.bz2",
            ApproximateDownloadBytes: 463_945_058,
            LatencyBadge: "1.1s · High Acc",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 128,
            EncoderFile: "encoder.int8.onnx",
            DecoderFile: "decoder.int8.onnx",
            JoinerFile: "joiner.int8.onnx",
            ModelType: "nemotron",
            LookaheadMs: 1120,
            HuggingFaceRepoId: "nvidia/nemotron-speech-streaming-en-0.6b",
            FamilyId: "nemotron-speech-en-0.6b",
            FamilyDisplayName: "NVIDIA Nemotron 0.6B",
            VariantLabel: "1120 ms (Max Accuracy)"),

        // ═══ NVIDIA Nemotron 3.5 ASR Streaming 0.6B (32 Languages) ═══
        new AsrModelDescriptor(
            Id: "nemotron-3.5-asr-0.6b-560ms-int8",
            DisplayName: "NVIDIA Nemotron 3.5 0.6B 560ms",
            Tagline: "Multilingual Streaming (32 Languages) · Auto-Detect",
            Description: "NVIDIA Nemotron 3.5 cache-aware streaming 0.6B FastConformer INT8. True low-latency real-time streaming across 32 languages with automatic language detection or language pinning.",
            Architecture: AsrModelArchitecture.Transducer,
            ArchiveFolderName: "sherpa-onnx-nemotron-3.5-asr-streaming-0.6b-560ms-int8-2026-06-11",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemotron-3.5-asr-streaming-0.6b-560ms-int8-2026-06-11.tar.bz2",
            ApproximateDownloadBytes: 475_271_763,
            LatencyBadge: "32 Langs · 560 ms",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 128,
            EncoderFile: "encoder.int8.onnx",
            DecoderFile: "decoder.int8.onnx",
            JoinerFile: "joiner.int8.onnx",
            ModelType: "nemotron",
            LookaheadMs: 560,
            SupportsLanguagePrompt: true,
            HuggingFaceRepoId: "nvidia/nemotron-3.5-asr-streaming-0.6b",
            FamilyId: "nemotron-3.5-asr-0.6b",
            FamilyDisplayName: "NVIDIA Nemotron 3.5 0.6B",
            VariantLabel: "560 ms (Recommended)",
            IsFamilyDefault: true),

        new AsrModelDescriptor(
            Id: "nemotron-3.5-asr-0.6b-320ms-int8",
            DisplayName: "NVIDIA Nemotron 3.5 0.6B 320ms",
            Tagline: "Balanced Multilingual Streaming (32 Languages)",
            Description: "NVIDIA Nemotron 3.5 cache-aware streaming 0.6B FastConformer INT8 (320 ms lookahead). Balanced responsiveness and accuracy across 32 languages.",
            Architecture: AsrModelArchitecture.Transducer,
            ArchiveFolderName: "sherpa-onnx-nemotron-3.5-asr-streaming-0.6b-320ms-int8-2026-06-11",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemotron-3.5-asr-streaming-0.6b-320ms-int8-2026-06-11.tar.bz2",
            ApproximateDownloadBytes: 475_272_949,
            LatencyBadge: "32 Langs · 320 ms",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 128,
            EncoderFile: "encoder.int8.onnx",
            DecoderFile: "decoder.int8.onnx",
            JoinerFile: "joiner.int8.onnx",
            ModelType: "nemotron",
            LookaheadMs: 320,
            SupportsLanguagePrompt: true,
            HuggingFaceRepoId: "nvidia/nemotron-3.5-asr-streaming-0.6b",
            FamilyId: "nemotron-3.5-asr-0.6b",
            FamilyDisplayName: "NVIDIA Nemotron 3.5 0.6B",
            VariantLabel: "320 ms (Balanced)"),

        new AsrModelDescriptor(
            Id: "nemotron-3.5-asr-0.6b-160ms-int8",
            DisplayName: "NVIDIA Nemotron 3.5 0.6B 160ms",
            Tagline: "Ultra-Low Latency Multilingual Streaming (32 Languages)",
            Description: "NVIDIA Nemotron 3.5 cache-aware streaming 0.6B FastConformer INT8 (160 ms lookahead). Snappier word-by-word real-time streaming across 32 languages with auto language detection.",
            Architecture: AsrModelArchitecture.Transducer,
            ArchiveFolderName: "sherpa-onnx-nemotron-3.5-asr-streaming-0.6b-160ms-int8-2026-06-11",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemotron-3.5-asr-streaming-0.6b-160ms-int8-2026-06-11.tar.bz2",
            ApproximateDownloadBytes: 475_273_363,
            LatencyBadge: "32 Langs · 160 ms",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 128,
            EncoderFile: "encoder.int8.onnx",
            DecoderFile: "decoder.int8.onnx",
            JoinerFile: "joiner.int8.onnx",
            ModelType: "nemotron",
            LookaheadMs: 160,
            SupportsLanguagePrompt: true,
            HuggingFaceRepoId: "nvidia/nemotron-3.5-asr-streaming-0.6b",
            FamilyId: "nemotron-3.5-asr-0.6b",
            FamilyDisplayName: "NVIDIA Nemotron 3.5 0.6B",
            VariantLabel: "160 ms (Low Latency)"),

        new AsrModelDescriptor(
            Id: "nemotron-3.5-asr-0.6b-80ms-int8",
            DisplayName: "NVIDIA Nemotron 3.5 0.6B 80ms",
            Tagline: "Instant 80ms Multilingual Streaming (32 Languages)",
            Description: "NVIDIA Nemotron 3.5 cache-aware streaming 0.6B FastConformer INT8 (80 ms lookahead). Fastest multilingual streaming response across 32 languages.",
            Architecture: AsrModelArchitecture.Transducer,
            ArchiveFolderName: "sherpa-onnx-nemotron-3.5-asr-streaming-0.6b-80ms-int8-2026-06-11",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemotron-3.5-asr-streaming-0.6b-80ms-int8-2026-06-11.tar.bz2",
            ApproximateDownloadBytes: 475_274_007,
            LatencyBadge: "32 Langs · 80 ms",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 128,
            EncoderFile: "encoder.int8.onnx",
            DecoderFile: "decoder.int8.onnx",
            JoinerFile: "joiner.int8.onnx",
            ModelType: "nemotron",
            LookaheadMs: 80,
            SupportsLanguagePrompt: true,
            HuggingFaceRepoId: "nvidia/nemotron-3.5-asr-streaming-0.6b",
            FamilyId: "nemotron-3.5-asr-0.6b",
            FamilyDisplayName: "NVIDIA Nemotron 3.5 0.6B",
            VariantLabel: "80 ms (Instant)"),

        new AsrModelDescriptor(
            Id: "nemotron-3.5-asr-0.6b-1120ms-int8",
            DisplayName: "NVIDIA Nemotron 3.5 0.6B 1120ms",
            Tagline: "Max-Accuracy Multilingual Streaming (32 Languages)",
            Description: "NVIDIA Nemotron 3.5 cache-aware streaming 0.6B FastConformer INT8 (1.12 s lookahead). Highest multilingual streaming accuracy across 32 languages.",
            Architecture: AsrModelArchitecture.Transducer,
            ArchiveFolderName: "sherpa-onnx-nemotron-3.5-asr-streaming-0.6b-1120ms-int8-2026-06-11",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemotron-3.5-asr-streaming-0.6b-1120ms-int8-2026-06-11.tar.bz2",
            ApproximateDownloadBytes: 475_276_334,
            LatencyBadge: "32 Langs · 1.1s",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 128,
            EncoderFile: "encoder.int8.onnx",
            DecoderFile: "decoder.int8.onnx",
            JoinerFile: "joiner.int8.onnx",
            ModelType: "nemotron",
            LookaheadMs: 1120,
            SupportsLanguagePrompt: true,
            HuggingFaceRepoId: "nvidia/nemotron-3.5-asr-streaming-0.6b",
            FamilyId: "nemotron-3.5-asr-0.6b",
            FamilyDisplayName: "NVIDIA Nemotron 3.5 0.6B",
            VariantLabel: "1120 ms (Max Accuracy)"),

        // ═══ Single-Variant Models ═══
        new AsrModelDescriptor(
            Id: "parakeet-tdt-0.6b-v2-int8",
            DisplayName: "NVIDIA Parakeet TDT 0.6B v2",
            Tagline: "Offline Bidirectional (Silero VAD) · English",
            Description: "Top-ranked offline English ASR (Silero VAD + bidirectional 0.6B FastConformer TDT INT8). Highest accuracy on complete sentences.",
            Architecture: AsrModelArchitecture.OfflineNemoTransducer,
            ArchiveFolderName: "sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8.tar.bz2",
            ApproximateDownloadBytes: 482_440_461,
            LatencyBadge: "VAD · Offline",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 128,
            EncoderFile: "encoder.int8.onnx",
            DecoderFile: "decoder.int8.onnx",
            JoinerFile: "joiner.int8.onnx",
            ModelType: "nemo_transducer",
            LookaheadMs: 0,
            HuggingFaceRepoId: "nvidia/parakeet-tdt-0.6b-v2"),

        new AsrModelDescriptor(
            Id: "parakeet-tdt-0.6b-v3-int8",
            DisplayName: "NVIDIA Parakeet TDT 0.6B v3",
            Tagline: "Multilingual (25 European Languages) · Silero VAD",
            Description: "Multilingual 0.6B FastConformer TDT INT8 with Silero VAD. Auto-handles English + 24 European languages with native punctuation.",
            Architecture: AsrModelArchitecture.OfflineNemoTransducer,
            ArchiveFolderName: "sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8.tar.bz2",
            ApproximateDownloadBytes: 487_211_443,
            LatencyBadge: "25 Languages",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 128,
            EncoderFile: "encoder.int8.onnx",
            DecoderFile: "decoder.int8.onnx",
            JoinerFile: "joiner.int8.onnx",
            ModelType: "nemo_transducer",
            LookaheadMs: 0,
            HuggingFaceRepoId: "nvidia/parakeet-tdt-0.6b-v3"),

        new AsrModelDescriptor(
            Id: "moonshine-base-en-int8",
            DisplayName: "Moonshine Base EN INT8",
            Tagline: "Compact Bidirectional Edge Model (251 MB)",
            Description: "Useful Sensors Moonshine Base INT8 paired with Silero VAD. Strong accuracy and punctuation with half the download size of 0.6B models.",
            Architecture: AsrModelArchitecture.OfflineMoonshine,
            ArchiveFolderName: "sherpa-onnx-moonshine-base-en-int8",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-moonshine-base-en-int8.tar.bz2",
            ApproximateDownloadBytes: 250_807_309,
            LatencyBadge: "Compact · VAD",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 80,
            EncoderFile: "encode.int8.onnx",
            MoonshinePreprocessorFile: "preprocess.onnx",
            MoonshineUncachedDecoderFile: "uncached_decode.int8.onnx",
            MoonshineCachedDecoderFile: "cached_decode.int8.onnx",
            LookaheadMs: 0,
            HuggingFaceRepoId: "moonshine-ai/moonshine-base"),

        new AsrModelDescriptor(
            Id: "whisper-distil-small-en",
            DisplayName: "Whisper Distil-Small EN",
            Tagline: "Strong on Accents & Noisy Meetings",
            Description: "Distilled OpenAI Whisper Small.en INT8 with Silero VAD. Resilient to heavy background noise, crosstalk, and diverse accents.",
            Architecture: AsrModelArchitecture.OfflineWhisper,
            ArchiveFolderName: "sherpa-onnx-whisper-distil-small.en",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-whisper-distil-small.en.tar.bz2",
            ApproximateDownloadBytes: 453_710_017,
            LatencyBadge: "Noise-Resilient",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 80,
            TokensFile: "distil-small.en-tokens.txt",
            EncoderFile: "distil-small.en-encoder.int8.onnx",
            DecoderFile: "distil-small.en-decoder.int8.onnx",
            LookaheadMs: 0,
            HuggingFaceRepoId: "distil-whisper/distil-small.en"),

        new AsrModelDescriptor(
            Id: "nemo-fastconformer-80ms-int8",
            DisplayName: "NeMo FastConformer 80ms",
            Tagline: "Instant 80ms Subword Streaming (99 MB)",
            Description: "Lightweight NVIDIA FastConformer CTC INT8 (99 MB). Ultra-snappy 80 ms streaming for low-spec PCs.",
            Architecture: AsrModelArchitecture.NemoCtc,
            ArchiveFolderName: "sherpa-onnx-nemo-streaming-fast-conformer-ctc-en-80ms-int8",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemo-streaming-fast-conformer-ctc-en-80ms-int8.tar.bz2",
            ApproximateDownloadBytes: 99_459_493,
            LatencyBadge: "80 ms · Light",
            HasNativePunctuationAndCasing: false,
            FeatureDim: 80,
            CtcModelFile: "model.int8.onnx",
            LookaheadMs: 80,
            HuggingFaceRepoId: "nvidia/stt_en_fastconformer_hybrid_large_streaming_multi"),

        new AsrModelDescriptor(
            Id: "kroko-zipformer-en",
            DisplayName: "Kroko Zipformer EN",
            Tagline: "Smallest & Lightest CPU (57 MB) + Punctuation",
            Description: "Ultra-compact 65M streaming Zipformer (57 MB). Runs >50x real-time on CPU with built-in capitalization and punctuation.",
            Architecture: AsrModelArchitecture.Transducer,
            ArchiveFolderName: "sherpa-onnx-streaming-zipformer-en-kroko-2025-08-06",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-streaming-zipformer-en-kroko-2025-08-06.tar.bz2",
            ApproximateDownloadBytes: 57_267_600,
            LatencyBadge: "57 MB · Tiny",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 80,
            EncoderFile: "encoder.onnx",
            DecoderFile: "decoder.onnx",
            JoinerFile: "joiner.onnx",
            LookaheadMs: 240,
            HuggingFaceRepoId: "Banafo/Kroko-ASR")
    ];

    public static IReadOnlyList<AsrModelFamily> Families { get; } = BuildFamilies();

    private static IReadOnlyList<AsrModelFamily> BuildFamilies()
    {
        var order = new List<string>();
        var grouped = new Dictionary<string, List<AsrModelDescriptor>>(StringComparer.OrdinalIgnoreCase);

        foreach (var model in All)
        {
            string familyId = model.EffectiveFamilyId;
            if (!grouped.TryGetValue(familyId, out var list))
            {
                list = [];
                grouped[familyId] = list;
                order.Add(familyId);
            }
            list.Add(model);
        }

        var families = new List<AsrModelFamily>(order.Count);
        foreach (string familyId in order)
        {
            var variants = grouped[familyId];
            // Sort multi-chunk variants cleanly from lowest latency to highest (with offline VAD last)
            var orderedVariants = variants.Count > 1
                ? variants
                    .OrderBy(v => v.Architecture.UsesOfflineVadEngine() ? 1 : 0)
                    .ThenBy(v => v.LookaheadMs)
                    .ToList()
                : variants;
            var defaultVariant = orderedVariants.FirstOrDefault(v => v.IsFamilyDefault) ?? orderedVariants[0];
            families.Add(new AsrModelFamily(
                FamilyId: familyId,
                DisplayName: defaultVariant.EffectiveFamilyDisplayName,
                VariantSelectorLabel: defaultVariant.VariantSelectorLabel,
                Variants: orderedVariants,
                DefaultVariantId: defaultVariant.Id));
        }

        return families;
    }

    public static AsrModelDescriptor FindOrDefault(string? id) =>
        All.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? All[0];
}
