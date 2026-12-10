using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Eaves.Core.Audio;
using Eaves.Core.Settings;

namespace Eaves.App.Audio;

/// <summary>
/// Direct, zero-drop, 100% NativeAOT Windows WASAPI capture engine built on [GeneratedComInterface]
/// (IMMDeviceEnumerator / IMMDevice / IAudioClient / IAudioCaptureClient — zero NAudio / [ComImport] dependencies):
/// - System Loopback: uses a generous 200 ms shared buffer drained via a Windows High-Resolution Waitable Timer
///   at 4-8 ms cadence (never uses EventCallback on Loopback, since Windows returns S_OK yet never pulses it).
/// - Microphone: uses 200 ms shared buffer with EventCallback + 15 ms safety timeout (instant hardware wakeup AND
///   zero drops on virtual mics like NVIDIA Broadcast / Voicemeeter / Bluetooth), with NO Communications APO gating.
/// - MMCSS "Pro Audio" thread scheduling, zero-copy ReadOnlySpan over WASAPI's GetBuffer pointer, zero-alloc
///   polyphase Sinc 16 kHz resampler, DC blocker, and source-tuned Speech AGC.
/// </summary>
public sealed partial class WasapiCaptureSource : IAudioCaptureSource
{
    private const int RequestedBufferMs = 1000;
    private const int FallbackBufferMs = 200;
    private const long ReftimesPerMillisecond = 10_000L;
    private const int BatchSamples = AudioResampler.TargetSampleRate * 80 / 1000; // 80 ms = 1280 samples (12.5 chunks/sec)

    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerAllAccess = 0x001F0003;
    private const uint WaitObject0 = 0x00000000;
    private const int ProcessPowerThrottling = 4;
    private const uint ProcessPowerThrottlingCurrentVersion = 1;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;
    private const uint ProcessPowerThrottlingIgnoreTimerResolution = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref ProcessPowerThrottlingState processInformation,
        uint processInformationSize);

    /// <summary>
    /// Opts Eaves out of Windows 11 EcoQoS background CPU throttling and background timer-resolution
    /// throttling so unfocused overlay windows never starve WASAPI loopback polling or drop packets.
    /// </summary>
    public static void DisableBackgroundPowerThrottling()
    {
        try
        {
            IntPtr proc = GetCurrentProcess();
            var state = new ProcessPowerThrottlingState
            {
                Version = ProcessPowerThrottlingCurrentVersion,
                ControlMask = ProcessPowerThrottlingExecutionSpeed | ProcessPowerThrottlingIgnoreTimerResolution,
                StateMask = 0
            };

            if (!SetProcessInformation(proc, ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<ProcessPowerThrottlingState>()))
            {
                // Older Windows 10 builds only recognize EXECUTION_SPEED (0x1)
                state.ControlMask = ProcessPowerThrottlingExecutionSpeed;
                _ = SetProcessInformation(proc, ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<ProcessPowerThrottlingState>());
            }
        }
        catch
        {
            // Non-critical optimization
        }
    }

    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");

    [LibraryImport("avrt.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [LibraryImport("avrt.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeWaitHandle CreateWaitableTimerExW(
        IntPtr lpTimerAttributes,
        string? lpTimerName,
        uint dwFlags,
        uint dwDesiredAccess);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWaitableTimer(
        SafeWaitHandle hTimer,
        ref long pDueTime,
        int lPeriod,
        IntPtr pfnCompletionRoutine,
        IntPtr lpArgToCompletionRoutine,
        [MarshalAs(UnmanagedType.Bool)] bool fResume);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial uint WaitForMultipleObjects(
        uint nCount,
        [In] IntPtr[] lpHandles,
        [MarshalAs(UnmanagedType.Bool)] bool bWaitAll,
        uint dwMilliseconds);

    // Lock ordering: _lifecycleLock ONLY used by Start/Stop/Dispose (never acquired on capture thread).
    // _dspLock ONLY protects resampler/batch state briefly (never held while joining capture thread).
    private readonly Lock _lifecycleLock = new();
    private readonly Lock _dspLock = new();
    private readonly AudioResampler _resampler;
    private readonly List<(float[] Samples, float Rms)> _emitScratch = new(4);

    private float[] _resampleScratch = new float[4096];
    private float[] _batchBuffer = new float[BatchSamples * 4];
    private int _batchCount;
    private double _batchEnergySum;
    private int _batchEnergySamples;

    private IMMDevice? _device;
    private IAudioClient? _audioClient;
    private IAudioCaptureClient? _captureClient;
    private Thread? _captureThread;
    private ManualResetEventSlim? _stopSignal;
    private EventWaitHandle? _stopWaitHandle;
    private EventWaitHandle? _frameEvent;
    private AudioSampleFormat _format;
    private int _bytesPerFrame;
    private int _actualBufferMs;
    private int _pollIntervalMs;
    private bool _usingEventSync;
    private long _discontinuityCount;
    private long _packetsRead;
    private volatile bool _isCapturing;
    private volatile string? _activeDeviceName;
    private volatile string? _activeDeviceId;
    private volatile string? _diagnosticsSummary;
    private bool _disposed;

    public WasapiCaptureSource(AudioSourceKind sourceKind)
    {
        SourceKind = sourceKind;
        _resampler = new AudioResampler(sourceKind);
    }

    public AudioSourceKind SourceKind { get; }

    public bool EnableAutoGain
    {
        get { lock (_dspLock) return _resampler.EnableAutoGain; }
        set { lock (_dspLock) _resampler.EnableAutoGain = value; }
    }

    public bool IsCapturing => _isCapturing;
    public string? ActiveDeviceName => _activeDeviceName;
    public string? ActiveDeviceId => _activeDeviceId;
    public long DiscontinuityCount => Volatile.Read(ref _discontinuityCount);
    public string? DiagnosticsSummary => _diagnosticsSummary;

    public event EventHandler<AudioChunkEventArgs>? AudioChunkAvailable;
    public event EventHandler<string>? CaptureError;

    public void Start(string? deviceId = null)
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            StopCore();

            IMMDeviceEnumerator enumerator = WasapiNative.CreateDeviceEnumerator();
            IMMDevice? device;
            try
            {
                device = ResolveDevice(enumerator, SourceKind, deviceId);
            }
            finally
            {
                WasapiNative.ReleaseCom(enumerator);
            }

            if (device is null)
            {
                string label = SourceKind == AudioSourceKind.System ? "output (speaker/headset)" : "microphone";
                throw new InvalidOperationException($"No active Windows {label} device was found.");
            }

            IAudioClient? client = null;
            IAudioCaptureClient? captureClient = null;
            EventWaitHandle? frameEvent = null;
            EventWaitHandle? stopWaitHandle = null;
            ManualResetEventSlim? stopSignal = null;

            try
            {
                bool useEventSync;
                AudioSampleFormat sampleFormat;
                int bytesPerFrame;
                int bitsPerSample;
                ushort rawFormatTag;

                if (SourceKind == AudioSourceKind.System)
                {
                    // NEVER pass EventCallback with Loopback: Windows returns S_OK on Initialize() yet
                    // never pulses the event handle on shared render loopback! Always use high-res polling.
                    client = InitializeAudioClient(
                        device,
                        isLoopback: true,
                        useEventSync: false,
                        out frameEvent,
                        out sampleFormat,
                        out bytesPerFrame,
                        out bitsPerSample,
                        out rawFormatTag);
                    useEventSync = false;
                }
                else
                {
                    // Hardware mics natively pulse EventCallback; fall back to high-res polling if declined.
                    try
                    {
                        client = InitializeAudioClient(
                            device,
                            isLoopback: false,
                            useEventSync: true,
                            out frameEvent,
                            out sampleFormat,
                            out bytesPerFrame,
                            out bitsPerSample,
                            out rawFormatTag);
                        useEventSync = true;
                    }
                    catch
                    {
                        client = InitializeAudioClient(
                            device,
                            isLoopback: false,
                            useEventSync: false,
                            out frameEvent,
                            out sampleFormat,
                            out bytesPerFrame,
                            out bitsPerSample,
                            out rawFormatTag);
                        useEventSync = false;
                    }
                }

                WasapiNative.ThrowIfFailed(client.GetBufferSize(out uint actualBufferFrames), "IAudioClient.GetBufferSize");
                WasapiNative.ThrowIfFailed(client.GetService(in WasapiNative.IidAudioCaptureClient, out IntPtr capturePtr), "IAudioClient.GetService(IAudioCaptureClient)");
                captureClient = WasapiNative.WrapUnique<IAudioCaptureClient>(capturePtr);

                int actualBufferMs = Math.Max(10, (int)(actualBufferFrames * 1000L / Math.Max(1, sampleFormat.SampleRate)));

                // Poll at <= 1/4 of the ACTUAL OS-allocated buffer (4-8 ms), giving 4x-25x overflow headroom!
                int pollMs = Math.Clamp(actualBufferMs / 4, 4, 8);

                stopSignal = new ManualResetEventSlim(false);
                stopWaitHandle = new EventWaitHandle(false, EventResetMode.ManualReset);

                string friendlyName = WasapiNative.GetDeviceFriendlyName(device);
                string resolvedId = WasapiNative.GetDeviceId(device);

                lock (_dspLock)
                {
                    _device = device;
                    _audioClient = client;
                    _captureClient = captureClient;
                    _frameEvent = frameEvent;
                    _stopSignal = stopSignal;
                    _stopWaitHandle = stopWaitHandle;
                    _format = sampleFormat;
                    _bytesPerFrame = bytesPerFrame;
                    _actualBufferMs = actualBufferMs;
                    _pollIntervalMs = pollMs;
                    _usingEventSync = useEventSync;
                    _resampler.Reset();
                    _batchCount = 0;
                    _batchEnergySum = 0;
                    _batchEnergySamples = 0;
                    Volatile.Write(ref _discontinuityCount, 0);
                    Volatile.Write(ref _packetsRead, 0);
                }

                _activeDeviceName = friendlyName;
                _activeDeviceId = resolvedId;
                string modeLabel = useEventSync ? "Event+15ms" : $"HiResPoll {pollMs}ms";
                _diagnosticsSummary = $"{sampleFormat.SampleRate / 1000.0:0.#}kHz {sampleFormat.Channels}ch {sampleFormat.Encoding} · {actualBufferMs}ms buf · {modeLabel}";

                WriteAudioDiagnostic(
                    $"START [{SourceKind}] Device=\"{friendlyName}\" MixFormat=({sampleFormat.SampleRate}Hz, {sampleFormat.Channels}ch, {bitsPerSample}bit, BlockAlign={bytesPerFrame}, Tag=0x{rawFormatTag:X}) -> Mapped={sampleFormat.Encoding} | ReqBuf={RequestedBufferMs}ms ActualBuf={actualBufferMs}ms ({actualBufferFrames} frames) | Mode={modeLabel}");

                _isCapturing = true;
                var captureThread = new Thread(CaptureThreadMain)
                {
                    IsBackground = true,
                    Priority = ThreadPriority.Highest,
                    Name = $"Eaves WASAPI {SourceKind}"
                };
                _captureThread = captureThread;
                captureThread.Start();
            }
            catch
            {
                _isCapturing = false;
                try { stopWaitHandle?.Dispose(); } catch { }
                try { stopSignal?.Dispose(); } catch { }
                try { frameEvent?.Dispose(); } catch { }
                try { WasapiNative.ReleaseCom(captureClient); } catch { }
                try { WasapiNative.ReleaseCom(client); } catch { }
                try { WasapiNative.ReleaseCom(device); } catch { }

                lock (_dspLock)
                {
                    _device = null;
                    _audioClient = null;
                    _captureClient = null;
                    _frameEvent = null;
                    _stopSignal = null;
                    _stopWaitHandle = null;
                }
                throw;
            }
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
            StopCore();
    }

    private static IAudioClient InitializeAudioClient(
        IMMDevice device,
        bool isLoopback,
        bool useEventSync,
        out EventWaitHandle? frameEvent,
        out AudioSampleFormat sampleFormat,
        out int bytesPerFrame,
        out int bitsPerSample,
        out ushort rawFormatTag)
    {
        frameEvent = null;
        WasapiNative.ThrowIfFailed(
            device.Activate(in WasapiNative.IidAudioClient, WasapiNative.ClsCtxAll, IntPtr.Zero, out IntPtr clientPtr),
            "IMMDevice.Activate(IAudioClient)");

        var client = WasapiNative.WrapUnique<IAudioClient>(clientPtr);
        IntPtr mixFormatPtr = IntPtr.Zero;

        try
        {
            WasapiNative.ThrowIfFailed(client.GetMixFormat(out mixFormatPtr), "IAudioClient.GetMixFormat");
            sampleFormat = ReadMixFormat(mixFormatPtr, out bytesPerFrame, out bitsPerSample, out rawFormatTag);

            uint flags = 0;
            if (isLoopback)
                flags |= WasapiNative.AudclntStreamFlagsLoopback;
            if (useEventSync)
                flags |= WasapiNative.AudclntStreamFlagsEventCallback;

            // Deliberately capture directly at native MixFormat (no AutoConvertPcm, no Communications APO gating)
            // with a generous 1000 ms shared-mode OS ring buffer (5x overflow immunity during GPU/WDDM spikes,
            // with zero added latency since we still drain every 8 ms / hardware event).
            long requestedHns = RequestedBufferMs * ReftimesPerMillisecond;
            Guid sessionGuid = Guid.Empty;
            int initHr = client.Initialize(AudioClientShareMode.Shared, flags, requestedHns, 0L, mixFormatPtr, in sessionGuid);
            if (initHr < 0)
            {
                long fallbackHns = FallbackBufferMs * ReftimesPerMillisecond;
                initHr = client.Initialize(AudioClientShareMode.Shared, flags, fallbackHns, 0L, mixFormatPtr, in sessionGuid);
            }
            WasapiNative.ThrowIfFailed(initHr, "IAudioClient.Initialize");

            if (useEventSync)
            {
                frameEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
                WasapiNative.ThrowIfFailed(
                    client.SetEventHandle(frameEvent.SafeWaitHandle.DangerousGetHandle()),
                    "IAudioClient.SetEventHandle");
            }

            return client;
        }
        catch
        {
            try { frameEvent?.Dispose(); } catch { }
            frameEvent = null;
            try { WasapiNative.ReleaseCom(client); } catch { }
            throw;
        }
        finally
        {
            if (mixFormatPtr != IntPtr.Zero)
                WasapiNative.CoTaskMemFree(mixFormatPtr);
        }
    }

    private static unsafe AudioSampleFormat ReadMixFormat(
        IntPtr formatPtr,
        out int bytesPerFrame,
        out int bitsPerSample,
        out ushort rawFormatTag)
    {
        if (formatPtr == IntPtr.Zero)
            throw new InvalidOperationException("WASAPI returned a null MixFormat.");

        WaveFormatEx wf = *(WaveFormatEx*)formatPtr;
        bytesPerFrame = wf.BlockAlign;
        bitsPerSample = wf.BitsPerSample;
        rawFormatTag = wf.FormatTag;

        AudioEncodingKind encoding;
        if (wf.FormatTag == WasapiNative.WaveFormatExtensibleTag && wf.ExtraSize >= 22)
        {
            WaveFormatExtensible ext = *(WaveFormatExtensible*)formatPtr;
            if (ext.SubFormat == SubtypeIeeeFloat)
                encoding = AudioEncodingKind.IeeeFloat32;
            else if (ext.SubFormat == SubtypePcm)
                encoding = MapPcmBits(wf.BitsPerSample);
            else
                encoding = wf.BitsPerSample == 32 ? AudioEncodingKind.IeeeFloat32 : MapPcmBits(wf.BitsPerSample);
        }
        else if (wf.FormatTag == WasapiNative.WaveFormatIeeeFloat)
        {
            encoding = AudioEncodingKind.IeeeFloat32;
        }
        else
        {
            encoding = MapPcmBits(wf.BitsPerSample);
        }

        return new AudioSampleFormat((int)wf.SamplesPerSec, wf.Channels, encoding);
    }

    private void CaptureThreadMain()
    {
        WasapiNative.EnsureComInitialized();

        IntPtr mmcssHandle = IntPtr.Zero;
        Exception? fatalError = null;
        IAudioClient? client = _audioClient;
        IAudioCaptureClient? captureClient = _captureClient;
        EventWaitHandle? stopHandle = _stopWaitHandle;
        EventWaitHandle? frameEvent = _frameEvent;
        bool useEventSync = _usingEventSync;
        int pollMs = _pollIntervalMs;

        if (client is null || captureClient is null || stopHandle is null)
            return;

        SafeWaitHandle? highResTimer = null;
        bool stopRefAdded = false;
        bool frameRefAdded = false;

        try
        {
            uint taskIndex = 0;
            mmcssHandle = AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIndex);

            WasapiNative.ThrowIfFailed(client.Start(), "IAudioClient.Start");

            if (!useEventSync)
            {
                highResTimer = CreateWaitableTimerExW(IntPtr.Zero, null, CreateWaitableTimerHighResolution, TimerAllAccess);
                if (highResTimer.IsInvalid)
                {
                    highResTimer.Dispose();
                    highResTimer = CreateWaitableTimerExW(IntPtr.Zero, null, 0, TimerAllAccess);
                }
            }

            stopHandle.SafeWaitHandle.DangerousAddRef(ref stopRefAdded);
            IntPtr stopRaw = stopHandle.SafeWaitHandle.DangerousGetHandle();

            IntPtr[]? eventWaitHandles = null;
            if (useEventSync && frameEvent is not null)
            {
                frameEvent.SafeWaitHandle.DangerousAddRef(ref frameRefAdded);
                eventWaitHandles = [stopRaw, frameEvent.SafeWaitHandle.DangerousGetHandle()];
            }

            IntPtr[]? timerWaitHandles = !useEventSync && highResTimer is { IsInvalid: false }
                ? [stopRaw, highResTimer.DangerousGetHandle()]
                : null;

            long timerIntervalHns = -pollMs * ReftimesPerMillisecond; // Negative = relative due time

            while (_isCapturing)
            {
                if (eventWaitHandles is not null)
                {
                    // Instant wake on hardware mic interrupt, OR 15 ms safety timeout for virtual mics
                    uint wait = WaitForMultipleObjects(2, eventWaitHandles, bWaitAll: false, dwMilliseconds: 15);
                    if (wait == WaitObject0 || !_isCapturing)
                        break;
                }
                else if (timerWaitHandles is not null && highResTimer is not null)
                {
                    long due = timerIntervalHns;
                    if (SetWaitableTimer(highResTimer, ref due, 0, IntPtr.Zero, IntPtr.Zero, fResume: false))
                    {
                        uint wait = WaitForMultipleObjects(2, timerWaitHandles, bWaitAll: false, dwMilliseconds: (uint)(pollMs + 20));
                        if (wait == WaitObject0 || !_isCapturing)
                            break;
                    }
                    else
                    {
                        if (_stopSignal?.Wait(pollMs) == true || !_isCapturing)
                            break;
                    }
                }
                else
                {
                    if (_stopSignal?.Wait(pollMs) == true || !_isCapturing)
                        break;
                }

                if (!_isCapturing)
                    break;

                DrainAvailablePackets(captureClient);
            }
        }
        catch (Exception ex)
        {
            if (_isCapturing)
                fatalError = ex;
        }
        finally
        {
            if (frameRefAdded && frameEvent is not null)
                try { frameEvent.SafeWaitHandle.DangerousRelease(); } catch { }
            if (stopRefAdded)
                try { stopHandle.SafeWaitHandle.DangerousRelease(); } catch { }

            try { _ = client.Stop(); } catch { }
            try { _ = client.Reset(); } catch { }
            try { highResTimer?.Dispose(); } catch { }

            if (mmcssHandle != IntPtr.Zero)
                _ = AvRevertMmThreadCharacteristics(mmcssHandle);

            if (fatalError is not null)
            {
                _isCapturing = false;
                WriteAudioDiagnostic($"ERROR [{SourceKind}] {fatalError.GetType().Name}: {fatalError.Message} (packets={Volatile.Read(ref _packetsRead)}, drops={DiscontinuityCount})");
                CaptureError?.Invoke(this, fatalError.Message);
            }
            else
            {
                WriteAudioDiagnostic($"STOP [{SourceKind}] packets={Volatile.Read(ref _packetsRead)}, drops={DiscontinuityCount}");
            }
        }
    }

    private unsafe void DrainAvailablePackets(IAudioCaptureClient capture)
    {
        int hr = capture.GetNextPacketSize(out uint nextPacketFrames);
        WasapiNative.ThrowIfFailed(hr, "IAudioCaptureClient.GetNextPacketSize");

        while (nextPacketFrames > 0 && _isCapturing)
        {
            int getHr = capture.GetBuffer(out IntPtr dataPtr, out uint framesToRead, out uint flags, out _, out _);
            if (getHr == WasapiNative.AudclntSBufferEmpty)
                break;

            WasapiNative.ThrowIfFailed(getHr, "IAudioCaptureClient.GetBuffer");

            try
            {
                if (framesToRead > 0)
                {
                    Interlocked.Increment(ref _packetsRead);
                    int byteCount = checked((int)framesToRead * _bytesPerFrame);
                    ReadOnlySpan<byte> buffer = dataPtr != IntPtr.Zero && (flags & WasapiNative.AudclntBufferFlagsSilent) == 0
                        ? new ReadOnlySpan<byte>((void*)dataPtr, byteCount)
                        : ReadOnlySpan<byte>.Empty;

                    ProcessCapturedPacket(buffer, (int)framesToRead, flags);
                }
            }
            finally
            {
                _ = capture.ReleaseBuffer(framesToRead);
            }

            hr = capture.GetNextPacketSize(out nextPacketFrames);
            WasapiNative.ThrowIfFailed(hr, "IAudioCaptureClient.GetNextPacketSize");
        }
    }

    private void ProcessCapturedPacket(ReadOnlySpan<byte> buffer, int frameCount, uint flags)
    {
        if ((flags & WasapiNative.AudclntBufferFlagsDataDiscontinuity) != 0)
            Interlocked.Increment(ref _discontinuityCount);

        _emitScratch.Clear();

        lock (_dspLock)
        {
            if (!_isCapturing)
                return;

            int maxOut = _resampler.EstimateMaxOutputSamples(frameCount, _format.SampleRate);
            if (maxOut <= 0)
                return;

            if (_resampleScratch.Length < maxOut)
                _resampleScratch = new float[Math.Max(maxOut, _resampleScratch.Length * 2)];

            int outCount;
            float rawRms;
            if ((flags & WasapiNative.AudclntBufferFlagsSilent) != 0 || buffer.IsEmpty)
            {
                outCount = _resampler.ProcessSilenceInto(frameCount, _format.SampleRate, _resampleScratch);
                rawRms = 0f;
            }
            else
            {
                outCount = _resampler.ProcessInto(buffer, _format, _resampleScratch, out rawRms);
            }

            if (outCount <= 0)
                return;

            int needed = _batchCount + outCount;
            if (_batchBuffer.Length < needed)
                Array.Resize(ref _batchBuffer, Math.Max(needed, _batchBuffer.Length * 2));

            Array.Copy(_resampleScratch, 0, _batchBuffer, _batchCount, outCount);
            _batchCount += outCount;
            _batchEnergySum += (double)rawRms * rawRms * outCount;
            _batchEnergySamples += outCount;

            int consumed = 0;
            while (_batchCount - consumed >= BatchSamples)
            {
                var chunk = new float[BatchSamples];
                Array.Copy(_batchBuffer, consumed, chunk, 0, BatchSamples);
                consumed += BatchSamples;

                float chunkRms = _batchEnergySamples > 0
                    ? MathF.Sqrt((float)(_batchEnergySum / _batchEnergySamples))
                    : 0f;
                _emitScratch.Add((chunk, chunkRms));
            }

            if (consumed > 0)
            {
                int remaining = _batchCount - consumed;
                if (remaining > 0)
                {
                    Array.Copy(_batchBuffer, consumed, _batchBuffer, 0, remaining);
                    _batchEnergySum = (double)rawRms * rawRms * remaining;
                    _batchEnergySamples = remaining;
                }
                else
                {
                    _batchEnergySum = 0;
                    _batchEnergySamples = 0;
                }
                _batchCount = remaining;
            }
        }

        if (_emitScratch.Count > 0)
        {
            var now = DateTimeOffset.Now;
            var handler = AudioChunkAvailable;
            if (handler is not null)
            {
                for (int i = 0; i < _emitScratch.Count; i++)
                {
                    var (samples, rms) = _emitScratch[i];
                    handler.Invoke(this, new AudioChunkEventArgs(SourceKind, samples, rms, now));
                }
            }
            _emitScratch.Clear();
        }
    }

    private void StopCore()
    {
        Thread? thread;
        IAudioCaptureClient? captureClient;
        IAudioClient? client;
        IMMDevice? device;
        EventWaitHandle? frameEvent;
        EventWaitHandle? stopWaitHandle;
        ManualResetEventSlim? stopSignal;

        _isCapturing = false;

        lock (_dspLock)
        {
            thread = _captureThread;
            captureClient = _captureClient;
            client = _audioClient;
            device = _device;
            frameEvent = _frameEvent;
            stopWaitHandle = _stopWaitHandle;
            stopSignal = _stopSignal;

            _captureThread = null;
            _captureClient = null;
            _audioClient = null;
            _device = null;
            _frameEvent = null;
            _stopWaitHandle = null;
            _stopSignal = null;
        }

        _activeDeviceName = null;
        _activeDeviceId = null;
        _diagnosticsSummary = null;

        // Wake the capture thread immediately (< 1 ms) outside _dspLock so Join can never deadlock
        try { stopSignal?.Set(); } catch { }
        try { stopWaitHandle?.Set(); } catch { }

        if (thread is not null && thread.IsAlive && thread != Thread.CurrentThread)
        {
            try { thread.Join(millisecondsTimeout: 1000); } catch { }
        }

        // Flush any remaining partial batch (< 80 ms) captured before Stop() so trailing syllables aren't clipped
        float[]? tailChunk = null;
        float tailRms = 0f;
        lock (_dspLock)
        {
            if (!_disposed && _batchCount > 0)
            {
                tailChunk = new float[_batchCount];
                Array.Copy(_batchBuffer, 0, tailChunk, 0, _batchCount);
                tailRms = _batchEnergySamples > 0
                    ? MathF.Sqrt((float)(_batchEnergySum / _batchEnergySamples))
                    : 0f;
            }
            _resampler.Reset();
            _batchCount = 0;
            _batchEnergySum = 0;
            _batchEnergySamples = 0;
        }

        if (tailChunk is not null)
        {
            try
            {
                AudioChunkAvailable?.Invoke(this, new AudioChunkEventArgs(SourceKind, tailChunk, tailRms, DateTimeOffset.Now));
            }
            catch
            {
                // Ignore subscriber exceptions during stop/shutdown
            }
        }

        try { WasapiNative.ReleaseCom(captureClient); } catch { }
        try { WasapiNative.ReleaseCom(client); } catch { }
        try { WasapiNative.ReleaseCom(device); } catch { }
        try { frameEvent?.Dispose(); } catch { }
        try { stopWaitHandle?.Dispose(); } catch { }
        try { stopSignal?.Dispose(); } catch { }
    }

    private static IMMDevice? ResolveDevice(IMMDeviceEnumerator enumerator, AudioSourceKind kind, string? deviceId)
    {
        bool useDefault = string.IsNullOrWhiteSpace(deviceId) || deviceId == AudioDeviceInfo.DefaultDeviceId;
        bool useComm = deviceId == AudioDeviceInfo.DefaultCommunicationsDeviceId;

        if (!useDefault && !useComm)
        {
            try
            {
                if (enumerator.GetDevice(deviceId!, out IntPtr explicitPtr) >= 0 && explicitPtr != IntPtr.Zero)
                {
                    var explicitDevice = WasapiNative.WrapUnique<IMMDevice>(explicitPtr);
                    if (explicitDevice.GetState(out uint state) >= 0 && state == WasapiNative.DeviceStateActive)
                        return explicitDevice;
                    WasapiNative.ReleaseCom(explicitDevice);
                }
            }
            catch
            {
                // Fall back to default device if selected device was unplugged
            }
        }

        EDataFlow flow = kind == AudioSourceKind.System ? EDataFlow.Render : EDataFlow.Capture;

        if (useComm || kind == AudioSourceKind.Microphone)
        {
            if (WasapiNative.TryGetDefaultEndpoint(enumerator, flow, ERole.Communications, out var commDev) && commDev is not null)
                return commDev;
            if (WasapiNative.TryGetDefaultEndpoint(enumerator, flow, ERole.Console, out var consoleDev) && consoleDev is not null)
                return consoleDev;
        }

        if (WasapiNative.TryGetDefaultEndpoint(enumerator, flow, ERole.Multimedia, out var mediaDev) && mediaDev is not null)
            return mediaDev;

        if (WasapiNative.TryGetDefaultEndpoint(enumerator, flow, ERole.Console, out var fallbackDev) && fallbackDev is not null)
            return fallbackDev;

        return null;
    }

    private static AudioEncodingKind MapPcmBits(int bitsPerSample) => bitsPerSample switch
    {
        16 => AudioEncodingKind.Pcm16,
        24 => AudioEncodingKind.Pcm24,
        32 => AudioEncodingKind.Pcm32,
        _ => AudioEncodingKind.Pcm16
    };

    private static void WriteAudioDiagnostic(string line)
    {
        try
        {
            string dir = SettingsStore.GetDefaultAppDataDirectory();
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "audio-diag.log");
            if (File.Exists(path) && new FileInfo(path).Length > 128 * 1024)
                File.WriteAllText(path, string.Empty);
            File.AppendAllText(path, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] {line}{Environment.NewLine}");
        }
        catch
        {
            // Never throw from diagnostic logging
        }
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            StopCore();
        }
    }
}
