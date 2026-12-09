using ThirdEar.Core.Audio;

namespace ThirdEar.Core.Transcript;

public sealed record TranscriptEntry(
    long Id,
    AudioSourceKind Source,
    DateTimeOffset Timestamp,
    string Text,
    bool IsFinal,
    int? SpeakerNumber = null,
    string? SpeakerLabel = null);
