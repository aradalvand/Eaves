namespace ThirdEar.Core.Models;

public static class AsrModelCatalog
{
    public const string DefaultModelId = "nemotron-speech-0.6b-560ms-int8";
    public const string SileroVadFileName = "silero_vad.onnx";
    public const string SileroVadDownloadUrl =
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx";

    public static IReadOnlyList<AsrModelDescriptor> All { get; } =
    [
        new AsrModelDescriptor(
            Id: "nemotron-speech-0.6b-560ms-int8",
            DisplayName: "NVIDIA Nemotron 0.6B 560ms",
            Tagline: "Recommended · True Real-Time Streaming + Punctuation",
            Description: "Purpose-built NVIDIA cache-aware streaming 0.6B FastConformer INT8 (560 ms lookahead, 128-mel). Smooth, stable real-time captions with native punctuation and zero preview flip-flopping.",
            Architecture: AsrModelArchitecture.Transducer,
            ArchiveFolderName: "sherpa-onnx-nemotron-speech-streaming-en-0.6b-560ms-int8-2026-04-25",
            DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-nemotron-speech-streaming-en-0.6b-560ms-int8-2026-04-25.tar.bz2",
            ApproximateDownloadBytes: 463_945_051,
            LatencyBadge: "Recommended · 560 ms",
            HasNativePunctuationAndCasing: true,
            FeatureDim: 128,
            EncoderFile: "encoder.int8.onnx",
            DecoderFile: "decoder.int8.onnx",
            JoinerFile: "joiner.int8.onnx",
            ModelType: "nemotron",
            LookaheadMs: 560),

        new AsrModelDescriptor(
            Id: "nemotron-speech-0.6b-160ms-int8",
            DisplayName: "NVIDIA Nemotron 0.6B 160ms",
            Tagline: "Ultra-Low Latency True Streaming + Punctuation",
            Description: "NVIDIA Nemotron Speech Streaming 0.6B INT8 (160 ms lookahead, 128-mel). Snappier word-by-word streaming with native punctuation.",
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
            LookaheadMs: 160),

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
            LookaheadMs: 0),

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
            LookaheadMs: 0),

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
            LookaheadMs: 0),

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
            LookaheadMs: 0),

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
            LookaheadMs: 80),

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
            LookaheadMs: 240)
    ];

    public static AsrModelDescriptor FindOrDefault(string? id) =>
        All.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? All[0];
}
