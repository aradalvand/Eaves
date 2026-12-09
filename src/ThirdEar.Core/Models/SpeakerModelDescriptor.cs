namespace ThirdEar.Core.Models;

public sealed record SpeakerModelDescriptor(
    string Id,
    string DisplayName,
    string FileName,
    string DownloadUrl,
    long ApproximateDownloadBytes,
    float DefaultThreshold)
{
    public string FormattedSize => $"{ApproximateDownloadBytes / (1024.0 * 1024.0):F0} MB";

    public static SpeakerModelDescriptor Default { get; } = new(
        Id: "wespeaker-en-resnet34-lm",
        DisplayName: "WeSpeaker ResNet34-LM (Voice ID)",
        FileName: "wespeaker_en_voxceleb_resnet34_LM.onnx",
        DownloadUrl: "https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/wespeaker_en_voxceleb_resnet34_LM.onnx",
        ApproximateDownloadBytes: 26_530_589,
        DefaultThreshold: 0.48f);
}
