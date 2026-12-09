namespace ThirdEar.Core.Transcript;

public sealed record TranscriptCopyOptions(
    bool IncludeSourceLabels = true,
    bool QuoteUtterances = true,
    bool IncludeTimestamps = false,
    int RecentWindowSeconds = 30,
    string SystemLabel = "System",
    string MicLabel = "You");
