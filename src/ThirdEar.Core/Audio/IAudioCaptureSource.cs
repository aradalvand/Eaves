namespace ThirdEar.Core.Audio;

public readonly record struct AudioChunkEventArgs(
    AudioSourceKind Source,
    float[] Samples16kMono,
    float RmsLevel,
    DateTimeOffset Timestamp);

public interface IAudioCaptureSource : IDisposable
{
    AudioSourceKind SourceKind { get; }
    bool IsCapturing { get; }
    string? ActiveDeviceName { get; }
    string? ActiveDeviceId => null;
    long DiscontinuityCount => 0;
    string? DiagnosticsSummary => null;

    event EventHandler<AudioChunkEventArgs>? AudioChunkAvailable;
    event EventHandler<string>? CaptureError;

    void Start(string? deviceId = null);
    void Stop();
}
