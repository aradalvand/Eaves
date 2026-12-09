namespace ThirdEar.Core.Audio;

public interface IAudioDeviceProvider : IDisposable
{
    void StartMonitoring() { }
    IReadOnlyList<AudioDeviceInfo> GetDevices(AudioSourceKind kind);
    string? GetDefaultDeviceId(AudioSourceKind kind, bool communicationsRole = false) => null;
    event EventHandler<AudioSourceKind>? DefaultDeviceChanged;
    event EventHandler? DevicesChanged;
}
