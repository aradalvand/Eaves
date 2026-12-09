using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace ThirdEar.App.Audio;

internal enum EDataFlow : uint
{
    Render = 0,
    Capture = 1,
    All = 2
}

internal enum ERole : uint
{
    Console = 0,
    Multimedia = 1,
    Communications = 2
}

internal enum AudioClientShareMode : uint
{
    Shared = 0,
    Exclusive = 1
}

[StructLayout(LayoutKind.Sequential)]
internal struct PropertyKey
{
    public Guid FmtId;
    public uint Pid;

    public PropertyKey(Guid fmtId, uint pid)
    {
        FmtId = fmtId;
        Pid = pid;
    }
}

/// <summary>
/// 64-bit Windows PROPVARIANT layout (24 bytes on x64).
/// Only VT_LPWSTR (31) is read; PropVariantClear always releases native storage.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct PropVariant
{
    public ushort Vt;
    public ushort Reserved1;
    public ushort Reserved2;
    public ushort Reserved3;
    public IntPtr ValuePtr;
    public IntPtr ExtraPtr;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct WaveFormatEx
{
    public ushort FormatTag;
    public ushort Channels;
    public uint SamplesPerSec;
    public uint AvgBytesPerSec;
    public ushort BlockAlign;
    public ushort BitsPerSample;
    public ushort ExtraSize;
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct WaveFormatExtensible
{
    public WaveFormatEx Format;
    public ushort ValidBitsPerSample;
    public uint ChannelMask;
    public Guid SubFormat;
}

[GeneratedComInterface]
[Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IMMNotificationClient
{
    [PreserveSig]
    int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, uint dwNewState);

    [PreserveSig]
    int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

    [PreserveSig]
    int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);

    [PreserveSig]
    int OnDefaultDeviceChanged(EDataFlow flow, ERole role, [MarshalAs(UnmanagedType.LPWStr)] string? pwstrDefaultDeviceId);

    [PreserveSig]
    int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PropertyKey key);
}

[GeneratedComInterface]
[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IMMDeviceEnumerator
{
    [PreserveSig]
    int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IntPtr ppDevices);

    [PreserveSig]
    int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IntPtr ppEndpoint);

    [PreserveSig]
    int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IntPtr ppDevice);

    [PreserveSig]
    int RegisterEndpointNotificationCallback(IMMNotificationClient pClient);

    [PreserveSig]
    int UnregisterEndpointNotificationCallback(IMMNotificationClient pClient);
}

[GeneratedComInterface]
[Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IMMDeviceCollection
{
    [PreserveSig]
    int GetCount(out uint pcDevices);

    [PreserveSig]
    int Item(uint nDevice, out IntPtr ppDevice);
}

[GeneratedComInterface]
[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IMMDevice
{
    [PreserveSig]
    int Activate(in Guid iid, uint dwClsCtx, IntPtr pActivationParams, out IntPtr ppInterface);

    [PreserveSig]
    int OpenPropertyStore(uint stgmAccess, out IntPtr ppProperties);

    [PreserveSig]
    int GetId(out IntPtr ppstrId);

    [PreserveSig]
    int GetState(out uint pdwState);
}

[GeneratedComInterface]
[Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IPropertyStore
{
    [PreserveSig]
    int GetCount(out uint cProps);

    [PreserveSig]
    int GetAt(uint iProp, out PropertyKey pkey);

    [PreserveSig]
    int GetValue(in PropertyKey key, out PropVariant pv);

    [PreserveSig]
    int SetValue(in PropertyKey key, in PropVariant propvar);

    [PreserveSig]
    int Commit();
}

[GeneratedComInterface]
[Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IAudioClient
{
    [PreserveSig]
    int Initialize(
        AudioClientShareMode shareMode,
        uint streamFlags,
        long hnsBufferDuration,
        long hnsPeriodicity,
        IntPtr pFormat,
        in Guid audioSessionGuid);

    [PreserveSig]
    int GetBufferSize(out uint pNumBufferFrames);

    [PreserveSig]
    int GetStreamLatency(out long phnsLatency);

    [PreserveSig]
    int GetCurrentPadding(out uint pNumPaddingFrames);

    [PreserveSig]
    int IsFormatSupported(AudioClientShareMode shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);

    [PreserveSig]
    int GetMixFormat(out IntPtr ppDeviceFormat);

    [PreserveSig]
    int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);

    [PreserveSig]
    int Start();

    [PreserveSig]
    int Stop();

    [PreserveSig]
    int Reset();

    [PreserveSig]
    int SetEventHandle(IntPtr eventHandle);

    [PreserveSig]
    int GetService(in Guid riid, out IntPtr ppv);
}

[GeneratedComInterface]
[Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal partial interface IAudioCaptureClient
{
    [PreserveSig]
    int GetBuffer(
        out IntPtr ppData,
        out uint pNumFramesToRead,
        out uint pdwFlags,
        out ulong pu64DevicePosition,
        out ulong pu64QPCPosition);

    [PreserveSig]
    int ReleaseBuffer(uint numFramesRead);

    [PreserveSig]
    int GetNextPacketSize(out uint pNumFramesInNextPacket);
}

[GeneratedComClass]
internal sealed partial class WasapiNotificationSink : IMMNotificationClient
{
    private readonly Action<EDataFlow, ERole, string?> _onDefaultChanged;
    private readonly Action _onTopologyChanged;

    public WasapiNotificationSink(Action<EDataFlow, ERole, string?> onDefaultChanged, Action onTopologyChanged)
    {
        _onDefaultChanged = onDefaultChanged;
        _onTopologyChanged = onTopologyChanged;
    }

    public int OnDeviceStateChanged(string pwstrDeviceId, uint dwNewState)
    {
        try { _onTopologyChanged(); } catch { }
        return 0;
    }

    public int OnDeviceAdded(string pwstrDeviceId)
    {
        try { _onTopologyChanged(); } catch { }
        return 0;
    }

    public int OnDeviceRemoved(string pwstrDeviceId)
    {
        try { _onTopologyChanged(); } catch { }
        return 0;
    }

    public int OnDefaultDeviceChanged(EDataFlow flow, ERole role, string? pwstrDefaultDeviceId)
    {
        try { _onDefaultChanged(flow, role, pwstrDefaultDeviceId); } catch { }
        return 0;
    }

    public int OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) => 0;
}

internal static partial class WasapiNative
{
    public const uint ClsCtxAll = 0x17;
    public const uint StgmRead = 0x0;
    public const uint DeviceStateActive = 0x00000001;
    public const ushort VtLpwstr = 31;

    public const ushort WaveFormatPcm = 1;
    public const ushort WaveFormatIeeeFloat = 3;
    public const ushort WaveFormatExtensibleTag = 0xFFFE;

    public const uint AudclntStreamFlagsLoopback = 0x00020000;
    public const uint AudclntStreamFlagsEventCallback = 0x00040000;
    public const uint AudclntBufferFlagsDataDiscontinuity = 0x1;
    public const uint AudclntBufferFlagsSilent = 0x2;
    public const int AudclntSBufferEmpty = 0x08890001;

    public static readonly Guid ClsidMMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid IidMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    public static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    public static readonly Guid IidAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");

    public static readonly PropertyKey PkeyDeviceFriendlyName = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
    public static readonly PropertyKey PkeyDeviceDesc = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 2);

    private const uint CoInitMultiThreaded = 0x0;

    private static readonly StrategyBasedComWrappers Wrappers = new();

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(
        in Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        out IntPtr ppv);

    [LibraryImport("ole32.dll")]
    public static partial void CoTaskMemFree(IntPtr pv);

    [LibraryImport("ole32.dll")]
    public static partial int PropVariantClear(ref PropVariant pvar);

    public static void EnsureComInitialized()
    {
        // Ignore S_FALSE (already initialized) and RPC_E_CHANGED_MODE (STA UI thread already initialized)
        _ = CoInitializeEx(IntPtr.Zero, CoInitMultiThreaded);
    }

    public static IMMDeviceEnumerator CreateDeviceEnumerator()
    {
        EnsureComInitialized();
        int hr = CoCreateInstance(ClsidMMDeviceEnumerator, IntPtr.Zero, ClsCtxAll, IidMMDeviceEnumerator, out IntPtr raw);
        ThrowIfFailed(hr, "CoCreateInstance(MMDeviceEnumerator)");
        return WrapUnique<IMMDeviceEnumerator>(raw);
    }

    public static T WrapUnique<T>(IntPtr rawPtr) where T : class
    {
        if (rawPtr == IntPtr.Zero)
            throw new InvalidOperationException($"COM returned a null pointer for {typeof(T).Name}.");

        try
        {
            return (T)Wrappers.GetOrCreateObjectForComInstance(rawPtr, CreateObjectFlags.UniqueInstance);
        }
        finally
        {
            Marshal.Release(rawPtr);
        }
    }

    public static void ReleaseCom(object? comObject)
    {
        if (comObject is ComObject co)
            co.FinalRelease();
    }

    public static void ThrowIfFailed(int hr, string operation)
    {
        if (hr < 0)
            throw new COMException($"{operation} failed (HRESULT 0x{hr:X8}).", hr);
    }

    public static string GetDeviceId(IMMDevice device)
    {
        int hr = device.GetId(out IntPtr ptr);
        ThrowIfFailed(hr, "IMMDevice.GetId");
        try
        {
            return Marshal.PtrToStringUni(ptr) ?? string.Empty;
        }
        finally
        {
            if (ptr != IntPtr.Zero)
                CoTaskMemFree(ptr);
        }
    }

    public static string GetDeviceFriendlyName(IMMDevice device)
    {
        int hr = device.OpenPropertyStore(StgmRead, out IntPtr storePtr);
        if (hr < 0 || storePtr == IntPtr.Zero)
            return "Audio Device";

        var store = WrapUnique<IPropertyStore>(storePtr);
        try
        {
            string? name = TryReadStringProperty(store, PkeyDeviceFriendlyName)
                           ?? TryReadStringProperty(store, PkeyDeviceDesc);
            return string.IsNullOrWhiteSpace(name) ? "Audio Device" : name;
        }
        finally
        {
            ReleaseCom(store);
        }
    }

    private static string? TryReadStringProperty(IPropertyStore store, PropertyKey key)
    {
        int hr = store.GetValue(in key, out PropVariant pv);
        if (hr < 0)
            return null;

        try
        {
            if (pv.Vt == VtLpwstr && pv.ValuePtr != IntPtr.Zero)
                return Marshal.PtrToStringUni(pv.ValuePtr);
            return null;
        }
        finally
        {
            _ = PropVariantClear(ref pv);
        }
    }

    public static bool TryGetDefaultEndpoint(IMMDeviceEnumerator enumerator, EDataFlow flow, ERole role, out IMMDevice? device)
    {
        int hr = enumerator.GetDefaultAudioEndpoint(flow, role, out IntPtr raw);
        if (hr >= 0 && raw != IntPtr.Zero)
        {
            device = WrapUnique<IMMDevice>(raw);
            return true;
        }

        device = null;
        return false;
    }
}
