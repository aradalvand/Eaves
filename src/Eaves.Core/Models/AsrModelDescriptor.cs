namespace Eaves.Core.Models;

public enum AsrModelArchitecture
{
    // True chunk-by-chunk OnlineRecognizer models
    NemoCtc,
    Transducer,

    // Silero-VAD + Rolling Bidirectional OfflineRecognizer models (maximum accuracy!)
    OfflineNemoTransducer,
    OfflineMoonshine,
    OfflineWhisper
}

public static class AsrModelArchitectureExtensions
{
    public static bool UsesOfflineVadEngine(this AsrModelArchitecture arch) =>
        arch is AsrModelArchitecture.OfflineNemoTransducer
            or AsrModelArchitecture.OfflineMoonshine
            or AsrModelArchitecture.OfflineWhisper;
}

public sealed record StreamingLanguageOption(
    string Code,
    string DisplayName,
    string ShortBadge);

public sealed record AsrModelFamily(
    string FamilyId,
    string DisplayName,
    string VariantSelectorLabel,
    IReadOnlyList<AsrModelDescriptor> Variants,
    string DefaultVariantId)
{
    public bool HasMultipleVariants => Variants.Count > 1;
    public bool SupportsLanguagePrompt => Variants.Any(v => v.SupportsLanguagePrompt);
    public AsrModelDescriptor DefaultVariant =>
        Variants.FirstOrDefault(v => string.Equals(v.Id, DefaultVariantId, StringComparison.OrdinalIgnoreCase))
        ?? Variants[0];
}

public sealed record AsrModelDescriptor(
    string Id,
    string DisplayName,
    string Tagline,
    string Description,
    AsrModelArchitecture Architecture,
    string ArchiveFolderName,
    string DownloadUrl,
    long ApproximateDownloadBytes,
    string LatencyBadge,
    bool HasNativePunctuationAndCasing,
    int FeatureDim = 80,
    string TokensFile = "tokens.txt",
    string? CtcModelFile = null,
    string? EncoderFile = null,
    string? DecoderFile = null,
    string? JoinerFile = null,
    string? MoonshinePreprocessorFile = null,
    string? MoonshineUncachedDecoderFile = null,
    string? MoonshineCachedDecoderFile = null,
    string ModelType = "",
    int LookaheadMs = 160,
    bool SupportsLanguagePrompt = false,
    string HuggingFaceRepoId = "",
    string FamilyId = "",
    string FamilyDisplayName = "",
    string VariantLabel = "",
    string VariantSelectorLabel = "Chunk",
    bool IsFamilyDefault = false)
{
    public string EffectiveFamilyId => string.IsNullOrWhiteSpace(FamilyId) ? Id : FamilyId;
    public string EffectiveFamilyDisplayName => string.IsNullOrWhiteSpace(FamilyDisplayName) ? DisplayName : FamilyDisplayName;
    public string EffectiveVariantLabel => string.IsNullOrWhiteSpace(VariantLabel) ? LatencyBadge : VariantLabel;

    public string FormattedSize => ApproximateDownloadBytes >= 1024 * 1024 * 1024
        ? $"{ApproximateDownloadBytes / (1024.0 * 1024.0 * 1024.0):F2} GB"
        : $"{ApproximateDownloadBytes / (1024.0 * 1024.0):F0} MB";

    public string HuggingFaceUrl => string.IsNullOrWhiteSpace(HuggingFaceRepoId)
        ? string.Empty
        : $"https://huggingface.co/{HuggingFaceRepoId}";
}

public sealed record AsrModelFiles(
    string DisplayName,
    AsrModelArchitecture Architecture,
    string DirectoryPath,
    string TokensPath,
    bool HasNativePunctuationAndCasing,
    int FeatureDim = 80,
    string? CtcModelPath = null,
    string? EncoderPath = null,
    string? DecoderPath = null,
    string? JoinerPath = null,
    string? MoonshinePreprocessorPath = null,
    string? MoonshineUncachedDecoderPath = null,
    string? MoonshineCachedDecoderPath = null,
    string? SileroVadPath = null,
    string ModelType = "",
    int LookaheadMs = 160,
    bool SupportsLanguagePrompt = false,
    string? GpuEncoderPath = null,
    string? GpuDecoderPath = null,
    string? GpuJoinerPath = null)
{
    /// <summary>
    /// True when FP16 or native FP32 ONNX weights exist for fast CUDA Tensor Core execution
    /// (dynamic-quantized CPU .int8.onnx models fall back to CPU because CUDA EP bounces QUInt8 ops).
    /// </summary>
    public bool HasGpuWeights =>
        Architecture is AsrModelArchitecture.Transducer or AsrModelArchitecture.OfflineNemoTransducer
        && ((!string.IsNullOrEmpty(GpuEncoderPath) && File.Exists(GpuEncoderPath)
             && !string.IsNullOrEmpty(GpuDecoderPath) && File.Exists(GpuDecoderPath)
             && !string.IsNullOrEmpty(GpuJoinerPath) && File.Exists(GpuJoinerPath))
            || (!string.IsNullOrEmpty(EncoderPath) && File.Exists(EncoderPath)
                && !EncoderPath.EndsWith(".int8.onnx", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(DecoderPath) && File.Exists(DecoderPath)
                && !string.IsNullOrEmpty(JoinerPath) && File.Exists(JoinerPath)));

    public bool AllRequiredFilesExist()
    {
        if (!File.Exists(TokensPath))
            return false;

        return Architecture switch
        {
            AsrModelArchitecture.NemoCtc => !string.IsNullOrEmpty(CtcModelPath) && File.Exists(CtcModelPath),
            AsrModelArchitecture.Transducer or AsrModelArchitecture.OfflineNemoTransducer =>
                (!string.IsNullOrEmpty(EncoderPath) && File.Exists(EncoderPath) &&
                 !string.IsNullOrEmpty(DecoderPath) && File.Exists(DecoderPath) &&
                 !string.IsNullOrEmpty(JoinerPath) && File.Exists(JoinerPath))
                || (!string.IsNullOrEmpty(GpuEncoderPath) && File.Exists(GpuEncoderPath) &&
                    !string.IsNullOrEmpty(GpuDecoderPath) && File.Exists(GpuDecoderPath) &&
                    !string.IsNullOrEmpty(GpuJoinerPath) && File.Exists(GpuJoinerPath)),
            AsrModelArchitecture.OfflineMoonshine =>
                !string.IsNullOrEmpty(MoonshinePreprocessorPath) && File.Exists(MoonshinePreprocessorPath) &&
                !string.IsNullOrEmpty(EncoderPath) && File.Exists(EncoderPath) &&
                !string.IsNullOrEmpty(MoonshineUncachedDecoderPath) && File.Exists(MoonshineUncachedDecoderPath) &&
                !string.IsNullOrEmpty(MoonshineCachedDecoderPath) && File.Exists(MoonshineCachedDecoderPath),
            AsrModelArchitecture.OfflineWhisper =>
                !string.IsNullOrEmpty(EncoderPath) && File.Exists(EncoderPath) &&
                !string.IsNullOrEmpty(DecoderPath) && File.Exists(DecoderPath),
            _ => false
        };
    }
}
