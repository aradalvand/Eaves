using ThirdEar.Core.Audio;

namespace ThirdEar.App.Audio;

/// <summary>
/// NativeAOT-compatible Windows CoreAudio device enumerator and hot-plug monitor
/// built directly on [GeneratedComInterface] IMMDeviceEnumerator &amp; IMMNotificationClient.
/// </summary>
public sealed class WasapiDeviceProvider : IAudioDeviceProvider
{
    private readonly Lock _sync = new();
    private IMMDeviceEnumerator? _enumerator;
    private WasapiNotificationSink? _notificationSink;
    private bool _notificationRegistered;
    private bool _disposed;

    public event EventHandler<AudioSourceKind>? DefaultDeviceChanged;
    public event EventHandler? DevicesChanged;

    /// <summary>
    /// Lazily initializes COM IMMDeviceEnumerator and registers Windows audio endpoint notifications.
    /// Safe to call from a background thread after the main window has rendered its first frame.
    /// </summary>
    public void StartMonitoring() => _ = EnsureEnumerator();

    private IMMDeviceEnumerator? EnsureEnumerator()
    {
        lock (_sync)
        {
            if (_disposed)
                return null;

            if (_enumerator is not null)
                return _enumerator;

            try
            {
                var enumerator = WasapiNative.CreateDeviceEnumerator();
                _enumerator = enumerator;
                try
                {
                    var sink = new WasapiNotificationSink(OnDefaultDeviceChanged, OnDeviceTopologyChanged);
                    if (enumerator.RegisterEndpointNotificationCallback(sink) >= 0)
                    {
                        _notificationSink = sink;
                        _notificationRegistered = true;
                    }
                }
                catch
                {
                    _notificationSink = null;
                    _notificationRegistered = false;
                }

                return enumerator;
            }
            catch
            {
                return null;
            }
        }
    }

    public IReadOnlyList<AudioDeviceInfo> GetDevices(AudioSourceKind kind)
    {
        var result = new List<AudioDeviceInfo>
        {
            AudioDeviceInfo.SystemDefault(kind)
        };

        if (kind == AudioSourceKind.System)
            result.Add(AudioDeviceInfo.CommunicationsDefault(kind));

        var enumerator = EnsureEnumerator();
        if (enumerator is null)
            return result;

        try
        {
            EDataFlow flow = kind == AudioSourceKind.System ? EDataFlow.Render : EDataFlow.Capture;
            int hr = enumerator.EnumAudioEndpoints(flow, WasapiNative.DeviceStateActive, out IntPtr collectionPtr);
            if (hr < 0 || collectionPtr == IntPtr.Zero)
                return result;

            var collection = WasapiNative.WrapUnique<IMMDeviceCollection>(collectionPtr);
            try
            {
                if (collection.GetCount(out uint count) < 0)
                    return result;

                for (uint i = 0; i < count; i++)
                {
                    if (collection.Item(i, out IntPtr devicePtr) < 0 || devicePtr == IntPtr.Zero)
                        continue;

                    var device = WasapiNative.WrapUnique<IMMDevice>(devicePtr);
                    try
                    {
                        string id = WasapiNative.GetDeviceId(device);
                        string name = WasapiNative.GetDeviceFriendlyName(device);
                        if (!string.IsNullOrWhiteSpace(id))
                            result.Add(new AudioDeviceInfo(id, name, kind, IsDefault: false));
                    }
                    finally
                    {
                        WasapiNative.ReleaseCom(device);
                    }
                }
            }
            finally
            {
                WasapiNative.ReleaseCom(collection);
            }
        }
        catch
        {
            // Return default entry even if audio service is temporarily unavailable
        }

        return result;
    }

    public string? GetDefaultDeviceId(AudioSourceKind kind, bool communicationsRole = false)
    {
        var enumerator = EnsureEnumerator();
        if (enumerator is null)
            return null;

        try
        {
            EDataFlow flow = kind == AudioSourceKind.System ? EDataFlow.Render : EDataFlow.Capture;
            if (communicationsRole || kind == AudioSourceKind.Microphone)
            {
                if (WasapiNative.TryGetDefaultEndpoint(enumerator, flow, ERole.Communications, out var commDev) && commDev is not null)
                {
                    try { return WasapiNative.GetDeviceId(commDev); }
                    finally { WasapiNative.ReleaseCom(commDev); }
                }

                if (WasapiNative.TryGetDefaultEndpoint(enumerator, flow, ERole.Console, out var consoleDev) && consoleDev is not null)
                {
                    try { return WasapiNative.GetDeviceId(consoleDev); }
                    finally { WasapiNative.ReleaseCom(consoleDev); }
                }
            }

            if (WasapiNative.TryGetDefaultEndpoint(enumerator, flow, ERole.Multimedia, out var mediaDev) && mediaDev is not null)
            {
                try { return WasapiNative.GetDeviceId(mediaDev); }
                finally { WasapiNative.ReleaseCom(mediaDev); }
            }

            if (WasapiNative.TryGetDefaultEndpoint(enumerator, flow, ERole.Console, out var fallbackDev) && fallbackDev is not null)
            {
                try { return WasapiNative.GetDeviceId(fallbackDev); }
                finally { WasapiNative.ReleaseCom(fallbackDev); }
            }
        }
        catch
        {
            // Device service transiently unavailable
        }

        return null;
    }

    private void OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? defaultDeviceId)
    {
        var kind = flow == EDataFlow.Render ? AudioSourceKind.System : AudioSourceKind.Microphone;
        DefaultDeviceChanged?.Invoke(this, kind);
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnDeviceTopologyChanged()
    {
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        IMMDeviceEnumerator? enumerator;
        WasapiNotificationSink? sink;
        bool registered;

        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            enumerator = _enumerator;
            sink = _notificationSink;
            registered = _notificationRegistered;
            _enumerator = null;
            _notificationSink = null;
            _notificationRegistered = false;
        }

        if (enumerator is not null)
        {
            if (registered && sink is not null)
                try { _ = enumerator.UnregisterEndpointNotificationCallback(sink); } catch { }

            try { WasapiNative.ReleaseCom(enumerator); } catch { }
        }
    }
}
