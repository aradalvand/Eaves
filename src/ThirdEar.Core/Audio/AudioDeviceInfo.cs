namespace ThirdEar.Core.Audio;

public sealed record AudioDeviceInfo(
    string Id,
    string FriendlyName,
    AudioSourceKind Kind,
    bool IsDefault = false)
{
    public const string DefaultDeviceId = "__default__";
    public const string DefaultCommunicationsDeviceId = "__default_comm__";

    public static AudioDeviceInfo SystemDefault(AudioSourceKind kind) =>
        new(DefaultDeviceId,
            kind == AudioSourceKind.System ? "Default Output (System Audio)" : "Default Microphone",
            kind,
            IsDefault: true);

    public static AudioDeviceInfo CommunicationsDefault(AudioSourceKind kind) =>
        new(DefaultCommunicationsDeviceId,
            kind == AudioSourceKind.System
                ? "Default Communications Output (Teams / Calls)"
                : "Default Communications Microphone",
            kind,
            IsDefault: false);

    public override string ToString() => FriendlyName;
}
