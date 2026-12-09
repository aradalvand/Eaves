using Eaves.Core.Audio;

namespace Eaves.Core.Transcript;

public sealed record TranscriptEntry(
    long Id,
    AudioSourceKind Source,
    DateTimeOffset Timestamp,
    string Text,
    bool IsFinal,
    int? SpeakerNumber = null,
    string? SpeakerLabel = null);
