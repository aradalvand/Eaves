namespace ThirdEar.Core.Speakers;

public readonly record struct SpeakerIdentity(
    int Number,
    string Label,
    float Confidence)
{
    public string ShortBadge => $"S{Number}";
}

public interface ISpeakerIdentifier : IDisposable
{
    bool IsLoaded { get; }
    int DiscoveredSpeakerCount { get; }
    float SimilarityThreshold { get; set; }

    Task LoadModelAsync(string onnxModelPath, int numThreads = 2, CancellationToken cancellationToken = default);
    void Unload();

    SpeakerIdentity? Identify(ReadOnlySpan<float> samples16kMono, bool allowNewSpeaker);
    void ResetSession();
}
