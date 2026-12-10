using System.Threading.Channels;
using Eaves.Core.Audio;
using Eaves.Core.Speakers;
using Eaves.Core.Transcript;

namespace Eaves.Core.Transcription;

/// <summary>
/// Coordinates simultaneous real-time transcription of System audio (WASAPI loopback)
/// and Microphone audio (WASAPI capture) via a race-free, non-dropping pipeline:
/// - Never drops speech chunks under load (2.7-minute queue headroom + backlog preview-bypass catch-up)
/// - Serializes ASR step + transcript state transitions so watchdog/worker/flush can never race
/// - Flushes short buffered words (&lt; 500 ms) via watchdog whenever WASAPI loopback stops firing
/// - Feeds exact Silero-VAD-isolated speech audio into a serialized background WeSpeaker Voice ID worker
/// - Automatically recovers WASAPI streams on device invalidation (e.g. Bluetooth A2DP ↔ HFP Teams switch).
/// </summary>
public sealed class DualTranscriptionCoordinator : IAsyncDisposable
{
    private const int MaxUtteranceAudioSamples = AudioResampler.TargetSampleRate * 8;   // 8 s rolling cap for voice ID
    private const int LiveSpeakerIdMinSamples = AudioResampler.TargetSampleRate * 12 / 10; // 1.2 s voiced speech before live partial badge
    private const int ShortPrePauseSpeakerIdMinSamples = AudioResampler.TargetSampleRate * 7 / 10; // 0.7 s voiced speech if turn already paused
    private const int PostPauseTurnCheckMinSamples = AudioResampler.TargetSampleRate * 12 / 10; // 1.2 s post-pause voiced speech for speaker-change check
    private const float SystemSpeakerVoicedRmsThreshold = 0.010f;                        // Post-AGC voiced speech threshold (volume-independent)
    private const int SystemPauseQuietChunks = 3;                                        // 240 ms quiet gap marks candidate turn boundary
    private const int SystemIdleSilenceSkipChunks = 40;                                  // 3.2 s quiet grace before System idle-skip (preserves ultra-quiet onsets)
    private const float SystemIdleSilenceRmsThreshold = 0.00010f;                        // -80 dBFS: skips digital silence, never drops 1% volume speech
    private const float MicIdleSilenceRmsThreshold = 0.00035f;                           // -69 dBFS: baseline floor for dead/muted mics
    private const float MicAmbientMaxTrackRms = 0.025f;                                  // -32 dBFS cap: adapts to condenser-mic room/fan hum without masking speech
    private const int PreRollMaxChunks = 12;                                             // 960 ms pre-speech buffer (preserves soft unvoiced onsets + ASR context on IDLE wake)
    private const int MaxAutoRecoveryAttempts = 3;

    private static readonly AudioSourceKind[] AllSources = [AudioSourceKind.System, AudioSourceKind.Microphone];
    private static readonly int[] RecoveryBackoffMs = [600, 1500, 3000];

    private readonly ITranscriptionEngine _engine;
    private readonly IAudioCaptureSource _systemSource;
    private readonly IAudioCaptureSource _micSource;
    private readonly TranscriptStore _transcriptStore;
    private readonly ISpeakerIdentifier? _speakerIdentifier;
    private readonly IMicVoiceGate? _micVoiceGate;

    private enum SpeakerJobKind
    {
        FinalizedUtterance,
        LivePartialInitial,
        PostPauseTurnCheck
    }

    private readonly record struct SpeakerJob(
        SpeakerJobKind Kind,
        long EntryId,
        float[] Audio16k,
        long ClearEpoch);

    private readonly Channel<AudioChunkEventArgs> _audioChannel;
    private readonly Channel<SpeakerJob> _speakerChannel;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _workerTask;
    private readonly Task _silenceWatchdogTask;
    private readonly Task _speakerWorkerTask;

    private long _sysLastArrivalTicks;
    private long _micLastArrivalTicks;
    private int _sysQueuedChunks;
    private int _micQueuedChunks;
    private long _clearEpoch;
    private float _micAmbientFloorRms = MicIdleSilenceRmsThreshold;
    private volatile float _micIdleGateSensitivity = 0.55f;
    private string? _sileroVadPath;
    private volatile bool _isSystemIdleGated;
    private volatile bool _isMicIdleGated;

    private readonly Dictionary<AudioSourceKind, bool> _hasPendingPartial = new()
    {
        [AudioSourceKind.System] = false,
        [AudioSourceKind.Microphone] = false
    };

    private readonly Dictionary<AudioSourceKind, bool> _pendingPartialEndsSentence = new()
    {
        [AudioSourceKind.System] = false,
        [AudioSourceKind.Microphone] = false
    };

    private readonly Dictionary<AudioSourceKind, int> _consecutiveSilentChunks = new()
    {
        [AudioSourceKind.System] = 0,
        [AudioSourceKind.Microphone] = 0
    };

    private readonly Dictionary<AudioSourceKind, Queue<float[]>> _idlePreRoll = new()
    {
        [AudioSourceKind.System] = new Queue<float[]>(PreRollMaxChunks + 1),
        [AudioSourceKind.Microphone] = new Queue<float[]>(PreRollMaxChunks + 1)
    };

    private volatile int _sysRecoveryAttempts;
    private volatile int _micRecoveryAttempts;

    private readonly Dictionary<AudioSourceKind, bool> _recoveryPending = new()
    {
        [AudioSourceKind.System] = false,
        [AudioSourceKind.Microphone] = false
    };

    private readonly List<float> _systemUtteranceAudio = new(AudioResampler.TargetSampleRate * 4);
    private int _systemQuietChunksSinceVoiced;
    private int _systemPrePauseBoundary;
    private bool _postPauseTurnCheckDispatched;
    private long _activeSystemPartialId;
    private long _liveSpeakerIdentifiedForPartialId;
    private SpeakerIdentity? _activeSystemPartialSpeaker;
    private DateTimeOffset _lastSystemChunkTimestamp;
    private readonly Lock _stateLock = new();
    private readonly Lock _pipelineLock = new();

    private volatile bool _isPaused;
    private volatile bool _distinguishSystemSpeakers;
    private bool _systemEnabled;
    private bool _micEnabled;
    private string? _systemDeviceId;
    private string? _micDeviceId;
    private volatile bool _disposed;

    public DualTranscriptionCoordinator(
        ITranscriptionEngine engine,
        IAudioCaptureSource systemSource,
        IAudioCaptureSource micSource,
        TranscriptStore transcriptStore,
        ISpeakerIdentifier? speakerIdentifier = null,
        IMicVoiceGate? micVoiceGate = null)
    {
        _engine = engine;
        _systemSource = systemSource;
        _micSource = micSource;
        _transcriptStore = transcriptStore;
        _speakerIdentifier = speakerIdentifier;
        _micVoiceGate = micVoiceGate;

        // Generous non-dropping queue (2048 x 80 ms = ~2.7 minutes headroom) so speech chunks are never dropped
        _audioChannel = Channel.CreateBounded<AudioChunkEventArgs>(new BoundedChannelOptions(2048)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        // Serialized single-worker speaker identification queue (never spawns concurrent ONNX threads)
        _speakerChannel = Channel.CreateBounded<SpeakerJob>(new BoundedChannelOptions(16)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        _systemSource.AudioChunkAvailable += OnAudioChunkAvailable;
        _micSource.AudioChunkAvailable += OnAudioChunkAvailable;
        _systemSource.CaptureError += OnSourceError;
        _micSource.CaptureError += OnSourceError;

        _workerTask = Task.Run(() => WorkerLoopAsync(_cts.Token));
        _silenceWatchdogTask = Task.Run(() => SilenceWatchdogLoopAsync(_cts.Token));
        _speakerWorkerTask = Task.Run(() => SpeakerWorkerLoopAsync(_cts.Token));
    }

    public event EventHandler<(AudioSourceKind Source, float Level)>? AudioLevelUpdated;
    public event EventHandler<(AudioSourceKind Source, string Message)>? SourceError;
    public event EventHandler<(AudioSourceKind Source, bool IsIdleGated)>? SourceIdleStateChanged;

    public bool IsPaused => _isPaused;
    public bool IsSystemEnabled { get { lock (_stateLock) return _systemEnabled; } }
    public bool IsMicrophoneEnabled { get { lock (_stateLock) return _micEnabled; } }
    public bool IsSystemIdleGated => _isSystemIdleGated;
    public bool IsMicIdleGated => _isMicIdleGated;
    public bool IsMicNeuralVadActive => _micVoiceGate?.IsNeuralVadActive ?? false;

    public float MicIdleGateSensitivity
    {
        get => _micIdleGateSensitivity;
        set
        {
            float clamped = Math.Clamp(value, 0f, 0.95f);
            _micIdleGateSensitivity = clamped;
            _micVoiceGate?.Configure(_sileroVadPath, clamped);
            if (clamped <= 0.01f)
                SetSourceIdleGated(AudioSourceKind.Microphone, false);
        }
    }

    public void ConfigureMicVoiceGate(string? sileroVadPath, float sensitivity)
    {
        float clamped = Math.Clamp(sensitivity, 0f, 0.95f);
        _sileroVadPath = string.IsNullOrWhiteSpace(sileroVadPath) ? null : sileroVadPath;
        _micIdleGateSensitivity = clamped;
        _micVoiceGate?.Configure(_sileroVadPath, clamped);
        if (clamped <= 0.01f)
            SetSourceIdleGated(AudioSourceKind.Microphone, false);
    }
    public string? ActiveSystemDeviceName => _systemSource.ActiveDeviceName;
    public string? ActiveMicrophoneDeviceName => _micSource.ActiveDeviceName;
    public string? ActiveSystemDeviceId => _systemSource.ActiveDeviceId;
    public string? ActiveMicrophoneDeviceId => _micSource.ActiveDeviceId;
    public long SystemDiscontinuityCount => _systemSource.DiscontinuityCount;
    public long MicrophoneDiscontinuityCount => _micSource.DiscontinuityCount;
    public string? SystemDiagnosticsSummary => _systemSource.DiagnosticsSummary;
    public string? MicrophoneDiagnosticsSummary => _micSource.DiagnosticsSummary;
    public double LastDecodeMilliseconds => _engine.LastDecodeMilliseconds;
    public int DiscoveredSpeakerCount => _speakerIdentifier?.DiscoveredSpeakerCount ?? 0;

    public bool DistinguishSystemSpeakers
    {
        get => _distinguishSystemSpeakers;
        set
        {
            _distinguishSystemSpeakers = value;
            if (!value)
            {
                lock (_stateLock)
                    ResetSystemSpeakerTrackingUnsafe();
            }
        }
    }

    public void ResetSpeakers()
    {
        lock (_stateLock)
            ResetSystemSpeakerTrackingUnsafe();

        _speakerIdentifier?.ResetSession();
    }

    /// <summary>
    /// Lock-free instant marker called on the UI thread when Clear is clicked so any in-flight
    /// pre-Clear ASR chunk drops its stale result instead of flashing ghost text back into the UI
    /// while <see cref="ResetTranscriptionState"/> runs asynchronously on a background thread.
    /// </summary>
    public void BeginClear()
    {
        Interlocked.Increment(ref _clearEpoch);
    }

    /// <summary>
    /// Resets in-progress ASR buffers, pending partials, pre-roll queues, and speaker profiles
    /// cleanly (called when the user clicks Clear Transcript so pre-Clear words never reappear).
    /// </summary>
    public void ResetTranscriptionState()
    {
        Interlocked.Increment(ref _clearEpoch);

        // Drain any already-queued pre-Clear audio chunks so they aren't decoded after reset
        while (_audioChannel.Reader.TryRead(out var stale))
            DecrementQueuedCount(stale.Source);

        lock (_pipelineLock)
        {
            if (_engine.IsLoaded)
            {
                _engine.ResetStream(AudioSourceKind.System);
                _engine.ResetStream(AudioSourceKind.Microphone);
            }

            lock (_stateLock)
            {
                _hasPendingPartial[AudioSourceKind.System] = false;
                _hasPendingPartial[AudioSourceKind.Microphone] = false;
                _pendingPartialEndsSentence[AudioSourceKind.System] = false;
                _pendingPartialEndsSentence[AudioSourceKind.Microphone] = false;
                _consecutiveSilentChunks[AudioSourceKind.System] = 0;
                _consecutiveSilentChunks[AudioSourceKind.Microphone] = 0;
                _idlePreRoll[AudioSourceKind.System].Clear();
                _idlePreRoll[AudioSourceKind.Microphone].Clear();
                ResetSystemSpeakerTrackingUnsafe();
                _micAmbientFloorRms = MicIdleSilenceRmsThreshold;
            }

            Volatile.Write(ref _sysLastArrivalTicks, 0);
            Volatile.Write(ref _micLastArrivalTicks, 0);
        }

        SetSourceIdleGated(AudioSourceKind.System, false);
        SetSourceIdleGated(AudioSourceKind.Microphone, false);
        _micVoiceGate?.Reset();
        _speakerIdentifier?.ResetSession();
    }

    public void ConfigureSources(
        bool systemEnabled,
        string? systemDeviceId,
        bool micEnabled,
        string? micDeviceId)
    {
        lock (_stateLock)
        {
            _systemEnabled = systemEnabled;
            _systemDeviceId = systemDeviceId;
            _micEnabled = micEnabled;
            _micDeviceId = micDeviceId;
        }

        if (!systemEnabled)
            SetSourceIdleGated(AudioSourceKind.System, false);
        if (!micEnabled)
            SetSourceIdleGated(AudioSourceKind.Microphone, false);

        ApplyCaptureStates();
    }

    public void SetSystemEnabled(bool enabled)
    {
        lock (_stateLock)
            _systemEnabled = enabled;

        if (!enabled)
            SetSourceIdleGated(AudioSourceKind.System, false);

        _sysRecoveryAttempts = 0;
        ApplyCaptureStates();
    }

    public void SetMicrophoneEnabled(bool enabled)
    {
        lock (_stateLock)
            _micEnabled = enabled;

        if (!enabled)
        {
            SetSourceIdleGated(AudioSourceKind.Microphone, false);
            _micVoiceGate?.Reset();
        }

        _micRecoveryAttempts = 0;
        ApplyCaptureStates();
    }

    public void RestartSource(AudioSourceKind kind, string? deviceId = null)
    {
        bool shouldRun;
        string? targetDevice;

        ResetRecoveryAttempts(kind);
        lock (_stateLock)
        {
            if (kind == AudioSourceKind.System)
            {
                if (deviceId is not null) _systemDeviceId = deviceId;
                shouldRun = _systemEnabled && !_isPaused && _engine.IsLoaded && !_disposed;
                targetDevice = _systemDeviceId;
            }
            else
            {
                if (deviceId is not null) _micDeviceId = deviceId;
                shouldRun = _micEnabled && !_isPaused && _engine.IsLoaded && !_disposed;
                targetDevice = _micDeviceId;
            }
        }

        var source = kind == AudioSourceKind.System ? _systemSource : _micSource;
        source.Stop();
        WaitForQueuedDrain(kind, timeoutMs: 250);
        FlushPendingSource(kind);

        if (shouldRun)
            TryStartSource(source, targetDevice);
    }

    public void SetPaused(bool paused)
    {
        if (paused)
        {
            // Stop capture first, drain already-queued audio chunks, then mark paused and flush ASR tail
            // so trailing words captured right before clicking Pause are never dropped.
            _systemSource.Stop();
            _micSource.Stop();
            WaitForQueuedDrain(kind: null, timeoutMs: 300);
            _isPaused = true;
            SetSourceIdleGated(AudioSourceKind.System, false);
            SetSourceIdleGated(AudioSourceKind.Microphone, false);
            _micVoiceGate?.Reset();
            FlushPendingSource(AudioSourceKind.System);
            FlushPendingSource(AudioSourceKind.Microphone);
            AudioLevelUpdated?.Invoke(this, (AudioSourceKind.System, 0f));
            AudioLevelUpdated?.Invoke(this, (AudioSourceKind.Microphone, 0f));
        }
        else
        {
            _isPaused = false;
            _sysRecoveryAttempts = 0;
            _micRecoveryAttempts = 0;
            ApplyCaptureStates();
        }
    }

    public void NotifyModelStateChanged()
    {
        lock (_pipelineLock)
        {
            lock (_stateLock)
            {
                _hasPendingPartial[AudioSourceKind.System] = false;
                _hasPendingPartial[AudioSourceKind.Microphone] = false;
                _pendingPartialEndsSentence[AudioSourceKind.System] = false;
                _pendingPartialEndsSentence[AudioSourceKind.Microphone] = false;
                _consecutiveSilentChunks[AudioSourceKind.System] = 0;
                _consecutiveSilentChunks[AudioSourceKind.Microphone] = 0;
                _idlePreRoll[AudioSourceKind.System].Clear();
                _idlePreRoll[AudioSourceKind.Microphone].Clear();
                ResetSystemSpeakerTrackingUnsafe();
                _micAmbientFloorRms = MicIdleSilenceRmsThreshold;
            }
        }

        SetSourceIdleGated(AudioSourceKind.System, false);
        SetSourceIdleGated(AudioSourceKind.Microphone, false);
        _micVoiceGate?.Reset();
        ApplyCaptureStates();
    }

    /// <summary>
    /// Synchronously halts native WASAPI audio capture (used during deterministic app exit).
    /// </summary>
    public void StopCaptureImmediate()
    {
        _isPaused = true;
        try { _systemSource.Stop(); } catch { }
        try { _micSource.Stop(); } catch { }
    }

    private void ApplyCaptureStates()
    {
        bool wantSystem;
        bool wantMic;
        string? sysDev;
        string? micDev;

        lock (_stateLock)
        {
            bool canRun = !_isPaused && _engine.IsLoaded && !_disposed;
            wantSystem = canRun && _systemEnabled;
            wantMic = canRun && _micEnabled;
            sysDev = _systemDeviceId;
            micDev = _micDeviceId;
        }

        if (wantSystem)
        {
            if (!_systemSource.IsCapturing)
                TryStartSource(_systemSource, sysDev);
        }
        else
        {
            if (_systemSource.IsCapturing)
                _systemSource.Stop();
            FlushPendingSource(AudioSourceKind.System);
            AudioLevelUpdated?.Invoke(this, (AudioSourceKind.System, 0f));
        }

        if (wantMic)
        {
            if (!_micSource.IsCapturing)
                TryStartSource(_micSource, micDev);
        }
        else
        {
            if (_micSource.IsCapturing)
                _micSource.Stop();
            FlushPendingSource(AudioSourceKind.Microphone);
            AudioLevelUpdated?.Invoke(this, (AudioSourceKind.Microphone, 0f));
        }
    }

    private void TryStartSource(IAudioCaptureSource source, string? deviceId)
    {
        try
        {
            source.Start(deviceId);
        }
        catch (Exception ex)
        {
            SourceError?.Invoke(this, (source.SourceKind, ex.Message));
        }
    }

    private void OnAudioChunkAvailable(object? sender, AudioChunkEventArgs e)
    {
        if (_isPaused || !_engine.IsLoaded || _disposed)
            return;

        ResetRecoveryAttempts(e.Source);
        SetLastArrivalTicks(e.Source, Environment.TickCount64);
        AudioLevelUpdated?.Invoke(this, (e.Source, e.RmsLevel));

        if (_audioChannel.Writer.TryWrite(e))
            IncrementQueuedCount(e.Source);
    }

    private void SetLastArrivalTicks(AudioSourceKind kind, long ticks)
    {
        if (kind == AudioSourceKind.System)
            Volatile.Write(ref _sysLastArrivalTicks, ticks);
        else
            Volatile.Write(ref _micLastArrivalTicks, ticks);
    }

    private long GetLastArrivalTicks(AudioSourceKind kind) =>
        kind == AudioSourceKind.System
            ? Volatile.Read(ref _sysLastArrivalTicks)
            : Volatile.Read(ref _micLastArrivalTicks);

    private void IncrementQueuedCount(AudioSourceKind kind)
    {
        if (kind == AudioSourceKind.System)
            Interlocked.Increment(ref _sysQueuedChunks);
        else
            Interlocked.Increment(ref _micQueuedChunks);
    }

    private void DecrementQueuedCount(AudioSourceKind kind)
    {
        if (kind == AudioSourceKind.System)
        {
            if (Interlocked.Decrement(ref _sysQueuedChunks) < 0)
                Volatile.Write(ref _sysQueuedChunks, 0);
        }
        else
        {
            if (Interlocked.Decrement(ref _micQueuedChunks) < 0)
                Volatile.Write(ref _micQueuedChunks, 0);
        }
    }

    private int GetQueuedCount(AudioSourceKind kind) =>
        kind == AudioSourceKind.System
            ? Volatile.Read(ref _sysQueuedChunks)
            : Volatile.Read(ref _micQueuedChunks);

    private void ResetRecoveryAttempts(AudioSourceKind kind)
    {
        if (kind == AudioSourceKind.System)
            _sysRecoveryAttempts = 0;
        else
            _micRecoveryAttempts = 0;
    }

    private void OnSourceError(object? sender, string message)
    {
        if (sender is not IAudioCaptureSource source || _disposed)
            return;

        SourceError?.Invoke(this, (source.SourceKind, message));
        ScheduleAutoRecovery(source.SourceKind);
    }

    private void ScheduleAutoRecovery(AudioSourceKind kind)
    {
        int attemptIndex;
        lock (_stateLock)
        {
            bool wanted = kind == AudioSourceKind.System ? _systemEnabled : _micEnabled;
            if (!wanted || _isPaused || !_engine.IsLoaded || _disposed)
                return;

            int currentAttempts = kind == AudioSourceKind.System ? _sysRecoveryAttempts : _micRecoveryAttempts;
            if (_recoveryPending[kind] || currentAttempts >= MaxAutoRecoveryAttempts)
                return;

            attemptIndex = currentAttempts;
            if (kind == AudioSourceKind.System)
                _sysRecoveryAttempts = currentAttempts + 1;
            else
                _micRecoveryAttempts = currentAttempts + 1;

            _recoveryPending[kind] = true;
        }

        int delayMs = RecoveryBackoffMs[Math.Min(attemptIndex, RecoveryBackoffMs.Length - 1)];
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, _cts.Token);
                if (_disposed || _isPaused || !_engine.IsLoaded)
                    return;

                bool stillWanted;
                string? targetDevice;
                lock (_stateLock)
                {
                    stillWanted = kind == AudioSourceKind.System ? _systemEnabled : _micEnabled;
                    targetDevice = kind == AudioSourceKind.System ? _systemDeviceId : _micDeviceId;
                }

                if (!stillWanted)
                    return;

                var src = kind == AudioSourceKind.System ? _systemSource : _micSource;
                if (!src.IsCapturing)
                {
                    src.Stop();
                    TryStartSource(src, targetDevice);
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown
            }
            finally
            {
                lock (_stateLock)
                    _recoveryPending[kind] = false;
            }
        }, _cts.Token);
    }

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var chunk in _audioChannel.Reader.ReadAllAsync(ct))
            {
                DecrementQueuedCount(chunk.Source);
                if (_isPaused || !_engine.IsLoaded)
                    continue;

                bool usesInternalVad = _engine.UsesInternalVad;
                float idleThreshold = chunk.Source == AudioSourceKind.System
                    ? SystemIdleSilenceRmsThreshold
                    : MicIdleSilenceRmsThreshold;

                List<float[]>? preRollReplay = null;

                // For true online streaming models, avoid burning GPU/CPU decoding pure silence or non-speech
                // microphone room noise/clicks on an idle source, while retaining a 400 ms pre-roll so opening
                // consonants are never clipped when speech resumes.
                if (!usesInternalVad)
                {
                    bool hasPendingPartial;
                    bool partialEndsSentence;
                    bool hasBufferedSpeech;
                    lock (_stateLock)
                    {
                        hasPendingPartial = _hasPendingPartial[chunk.Source];
                        partialEndsSentence = _pendingPartialEndsSentence[chunk.Source];
                        hasBufferedSpeech = _engine.HasBufferedSpeech(chunk.Source);
                    }

                    if (chunk.Source == AudioSourceKind.Microphone)
                    {
                        float sensitivity = _micIdleGateSensitivity;
                        if (sensitivity <= 0.01f)
                        {
                            // User disabled microphone idle-gating (0 = Off)
                            _consecutiveSilentChunks[AudioSourceKind.Microphone] = 0;
                            _idlePreRoll[AudioSourceKind.Microphone].Clear();
                            SetSourceIdleGated(AudioSourceKind.Microphone, false);
                        }
                        else
                        {
                            // Always keep >= 10 chunks (800 ms) settle so 560 ms lookahead models finish decoding
                            // crisp 1-word replies before re-entering IDLE, even at Max sensitivity.
                            int micSkipChunks = Math.Clamp((int)Math.Round((1.20f - sensitivity) * 24f), 10, 28);
                            bool usedNeuralVad = false;
                            bool isQuietChunk;

                            if (_micVoiceGate is not null)
                            {
                                bool speechDetected = _micVoiceGate.ContainsSpeech(chunk.Samples16kMono, out usedNeuralVad);
                                isQuietChunk = !speechDetected;
                            }
                            else
                            {
                                isQuietChunk = false;
                            }

                            if (!usedNeuralVad)
                            {
                                // Tunable adaptive energy fallback when Silero VAD isn't loaded
                                float sampleRms = ComputeRms(chunk.Samples16kMono);
                                float maxSubframeRms = ComputeMaxSubframeRms(chunk.Samples16kMono);
                                float rawMaxSubframeRms = (chunk.RmsLevel > 1e-6f && sampleRms > 1e-6f)
                                    ? maxSubframeRms * (chunk.RmsLevel / sampleRms)
                                    : maxSubframeRms;

                                if (chunk.RmsLevel < _micAmbientFloorRms)
                                {
                                    _micAmbientFloorRms = Math.Max(
                                        MicIdleSilenceRmsThreshold,
                                        _micAmbientFloorRms * 0.72f + chunk.RmsLevel * 0.28f);
                                }
                                else if (!hasPendingPartial
                                         && chunk.RmsLevel < MicAmbientMaxTrackRms
                                         && rawMaxSubframeRms <= chunk.RmsLevel * 2.4f)
                                {
                                    _micAmbientFloorRms = Math.Min(
                                        MicAmbientMaxTrackRms,
                                        _micAmbientFloorRms * 0.88f + chunk.RmsLevel * 0.12f);
                                }

                                float minFloor = MicIdleSilenceRmsThreshold + (sensitivity * sensitivity * 0.018f);
                                float mult = 1.35f + (sensitivity * 1.65f);
                                idleThreshold = Math.Max(minFloor, _micAmbientFloorRms * mult);
                                isQuietChunk = chunk.RmsLevel < idleThreshold
                                               && rawMaxSubframeRms < idleThreshold * (1.70f + sensitivity * 0.60f);
                            }

                            // Allow MIC IDLE when no sentence-end commit is pending:
                            // - If the partial already ends with . ? !, wait for the pause timer to commit the line first.
                            // - If the partial has no terminal punctuation (mid-sentence pause), still allow MIC IDLE after
                            //   micSkipChunks (~1.28 s) of silence without breaking the line so GPU stays cool while thinking.
                            bool allowMicIdle = !hasPendingPartial || !partialEndsSentence;
                            if (allowMicIdle && isQuietChunk)
                            {
                                _consecutiveSilentChunks[AudioSourceKind.Microphone]++;
                                if (_consecutiveSilentChunks[AudioSourceKind.Microphone] > micSkipChunks)
                                {
                                    // Buffer ONLY skipped chunks so waking from IDLE replays sample-exact
                                    // continuous audio with zero duplicated chunks and full ~1s onset pre-roll.
                                    var preRoll = _idlePreRoll[AudioSourceKind.Microphone];
                                    preRoll.Enqueue(chunk.Samples16kMono);
                                    while (preRoll.Count > PreRollMaxChunks)
                                        preRoll.Dequeue();

                                    SetSourceIdleGated(AudioSourceKind.Microphone, true);
                                    continue;
                                }
                            }
                            else
                            {
                                var preRoll = _idlePreRoll[AudioSourceKind.Microphone];
                                if (_consecutiveSilentChunks[AudioSourceKind.Microphone] > micSkipChunks && preRoll.Count > 0)
                                {
                                    preRollReplay = new List<float[]>(preRoll.Count);
                                    while (preRoll.Count > 0)
                                        preRollReplay.Add(preRoll.Dequeue());
                                }
                                else
                                {
                                    preRoll.Clear();
                                }

                                _consecutiveSilentChunks[AudioSourceKind.Microphone] = 0;
                                SetSourceIdleGated(AudioSourceKind.Microphone, false);
                            }
                        }
                    }
                    else
                    {
                        // System audio (digital loopback): keep ultra-sensitive -80 dBFS threshold + post-AGC
                        // sub-frame check so even 1% Windows volume / whisper-quiet onsets are never skipped.
                        bool hasActive = hasBufferedSpeech || (hasPendingPartial && partialEndsSentence);
                        bool isQuietChunk = chunk.RmsLevel < SystemIdleSilenceRmsThreshold
                                            && ComputeMaxSubframeRms(chunk.Samples16kMono) < SystemIdleSilenceRmsThreshold * 2.0f;

                        if (!hasActive && isQuietChunk)
                        {
                            _consecutiveSilentChunks[AudioSourceKind.System]++;
                            if (_consecutiveSilentChunks[AudioSourceKind.System] > SystemIdleSilenceSkipChunks)
                            {
                                var preRoll = _idlePreRoll[AudioSourceKind.System];
                                preRoll.Enqueue(chunk.Samples16kMono);
                                while (preRoll.Count > PreRollMaxChunks)
                                    preRoll.Dequeue();

                                SetSourceIdleGated(AudioSourceKind.System, true);
                                continue;
                            }
                        }
                        else
                        {
                            var preRoll = _idlePreRoll[AudioSourceKind.System];
                            if (_consecutiveSilentChunks[AudioSourceKind.System] > SystemIdleSilenceSkipChunks && preRoll.Count > 0)
                            {
                                preRollReplay = new List<float[]>(preRoll.Count);
                                while (preRoll.Count > 0)
                                    preRollReplay.Add(preRoll.Dequeue());
                            }
                            else
                            {
                                preRoll.Clear();
                            }

                            _consecutiveSilentChunks[AudioSourceKind.System] = 0;
                            SetSourceIdleGated(AudioSourceKind.System, false);
                        }
                    }
                }
                else
                {
                    SetSourceIdleGated(chunk.Source, false);
                }

                // If audio backlog exceeds ~320 ms (4 chunks), bypass intermediate previews to catch up at 20x+ real-time
                bool allowLivePreview = _audioChannel.Reader.Count < 4;

                // For online streaming models (which don't return VAD-trimmed audio), track voiced speech
                // and >= 240 ms pause boundaries using volume-independent post-AGC RMS.
                if (!usesInternalVad
                    && chunk.Source == AudioSourceKind.System
                    && ShouldRunSpeakerId())
                {
                    bool isVoicedForSpeaker = chunk.RmsLevel >= SystemIdleSilenceRmsThreshold
                                              && ComputeRms(chunk.Samples16kMono) >= SystemSpeakerVoicedRmsThreshold;
                    lock (_stateLock)
                    {
                        if (isVoicedForSpeaker)
                        {
                            _systemQuietChunksSinceVoiced = 0;
                            AppendSystemAudioUnsafe(chunk.Samples16kMono);
                        }
                        else if (_systemUtteranceAudio.Count > 0)
                        {
                            _systemQuietChunksSinceVoiced++;
                            if (_systemQuietChunksSinceVoiced == SystemPauseQuietChunks && _systemPrePauseBoundary == 0)
                            {
                                _systemPrePauseBoundary = _systemUtteranceAudio.Count;
                                _postPauseTurnCheckDispatched = false;
                            }
                        }
                    }
                }

                // Serialize pre-roll replay + current chunk + transcript commit atomically so watchdog/flush can never race
                if (chunk.Source == AudioSourceKind.System)
                {
                    lock (_stateLock)
                        _lastSystemChunkTimestamp = chunk.Timestamp;
                }
                long epochBefore = Volatile.Read(ref _clearEpoch);
                lock (_pipelineLock)
                {
                    if (_isPaused || !_engine.IsLoaded || Volatile.Read(ref _clearEpoch) != epochBefore)
                        continue;

                    if (preRollReplay is not null)
                    {
                        for (int i = 0; i < preRollReplay.Count; i++)
                        {
                            if (Volatile.Read(ref _clearEpoch) != epochBefore)
                                break;
                            var preRes = _engine.ProcessAudio(chunk.Source, preRollReplay[i], allowLivePreview: false);
                            if (Volatile.Read(ref _clearEpoch) == epochBefore && (preRes.IsEndpoint || preRes.HasTextChanged))
                                HandleStepResultLocked(chunk.Source, preRes, chunk.Timestamp, epochBefore);
                        }
                    }

                    if (Volatile.Read(ref _clearEpoch) != epochBefore)
                        continue;

                    var result = _engine.ProcessAudio(chunk.Source, chunk.Samples16kMono, allowLivePreview);
                    if (Volatile.Read(ref _clearEpoch) == epochBefore)
                        HandleStepResultLocked(chunk.Source, result, chunk.Timestamp, epochBefore);
                }

                if (!usesInternalVad
                    && chunk.Source == AudioSourceKind.System
                    && ShouldRunSpeakerId()
                    && Volatile.Read(ref _clearEpoch) == epochBefore)
                {
                    MaybeDispatchLiveSpeakerJobs(epochBefore);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    private async Task SilenceWatchdogLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (_isPaused || !_engine.IsLoaded)
                    continue;

                long now = Environment.TickCount64;
                for (int i = 0; i < AllSources.Length; i++)
                {
                    var source = AllSources[i];
                    long lastArrival = GetLastArrivalTicks(source);
                    if (lastArrival == 0 || (now - lastArrival) < 350)
                        continue;

                    // CRITICAL: Never inject fake silence if real audio chunks for this source are queued for ASR!
                    if (GetQueuedCount(source) > 0)
                        continue;

                    // Flush BOTH visible partials AND short buffered speech sitting inside Silero VAD
                    // ONLY when WASAPI loopback genuinely stopped delivering audio packets and the engine
                    // still has buffered speech or an active sentence waiting to flush.
                    if (!_engine.HasBufferedSpeech(source))
                        continue;

                    long wdEpoch = Volatile.Read(ref _clearEpoch);
                    lock (_pipelineLock)
                    {
                        if (_isPaused || !_engine.IsLoaded || Volatile.Read(ref _clearEpoch) != wdEpoch)
                            continue;

                        // Re-verify inside _pipelineLock so fresh audio arriving while waiting never gets fake silence
                        if (GetQueuedCount(source) > 0 || (Environment.TickCount64 - GetLastArrivalTicks(source)) < 320)
                            continue;

                        var result = _engine.FeedSilence(source, durationMs: 100);
                        if (Volatile.Read(ref _clearEpoch) == wdEpoch)
                            HandleStepResultLocked(source, result, DateTimeOffset.Now, wdEpoch);
                    }

                    if (source == AudioSourceKind.System)
                        AudioLevelUpdated?.Invoke(this, (AudioSourceKind.System, 0f));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    private async Task SpeakerWorkerLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var job in _speakerChannel.Reader.ReadAllAsync(ct))
            {
                var identifier = _speakerIdentifier;
                if (identifier is null
                    || !identifier.IsLoaded
                    || !_distinguishSystemSpeakers
                    || _disposed
                    || Volatile.Read(ref _clearEpoch) != job.ClearEpoch)
                {
                    continue;
                }

                try
                {
                    var identity = identifier.Identify(job.Audio16k, allowNewSpeaker: true);
                    if (Volatile.Read(ref _clearEpoch) != job.ClearEpoch || _disposed)
                        continue;

                    switch (job.Kind)
                    {
                        case SpeakerJobKind.FinalizedUtterance:
                            if (identity is { } finalId)
                                _transcriptStore.UpdateEntrySpeaker(job.EntryId, finalId.Number, finalId.Label);
                            break;

                        case SpeakerJobKind.LivePartialInitial:
                            if (identity is { } liveId)
                            {
                                lock (_stateLock)
                                {
                                    if (_activeSystemPartialId == job.EntryId)
                                        _activeSystemPartialSpeaker = liveId;
                                }
                                _transcriptStore.UpdateEntrySpeaker(job.EntryId, liveId.Number, liveId.Label);
                            }
                            break;

                        case SpeakerJobKind.PostPauseTurnCheck:
                            HandlePostPauseSpeakerCheck(job, identity);
                            break;
                    }
                }
                catch
                {
                    // Ignore speaker ID races during unload/shutdown
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    private void HandlePostPauseSpeakerCheck(SpeakerJob job, SpeakerIdentity? detectedSpeaker)
    {
        lock (_pipelineLock)
        {
            if (_disposed || _isPaused || !_engine.IsLoaded || Volatile.Read(ref _clearEpoch) != job.ClearEpoch)
                return;

            long activeId;
            SpeakerIdentity? prevSpeaker;
            lock (_stateLock)
            {
                activeId = _activeSystemPartialId;
                prevSpeaker = _activeSystemPartialSpeaker;
            }

            if (activeId != job.EntryId)
                return;

            if (detectedSpeaker is not { } newSpeaker)
            {
                lock (_stateLock)
                {
                    _systemPrePauseBoundary = 0;
                    _postPauseTurnCheckDispatched = false;
                }
                _engine.ClearPendingTurnBoundary(AudioSourceKind.System);
                return;
            }

            if (prevSpeaker is null)
            {
                // Line had no prior speaker assigned yet (e.g. short pre-pause segment)
                lock (_stateLock)
                {
                    _activeSystemPartialSpeaker = newSpeaker;
                    _systemPrePauseBoundary = 0;
                    _postPauseTurnCheckDispatched = false;
                }
                _engine.ClearPendingTurnBoundary(AudioSourceKind.System);
                _transcriptStore.UpdateEntrySpeaker(job.EntryId, newSpeaker.Number, newSpeaker.Label);
                return;
            }

            if (prevSpeaker.Value.Number == newSpeaker.Number)
            {
                // Same speaker continued after pause: keep line seamlessly open (zero jumping!)
                lock (_stateLock)
                {
                    _systemPrePauseBoundary = 0;
                    _postPauseTurnCheckDispatched = false;
                }
                _engine.ClearPendingTurnBoundary(AudioSourceKind.System);
                return;
            }

            // Confirmed speaker change (S1 -> S2) across the pause boundary: split cleanly!
            if (_engine.TrySplitOnlineAtTurnBoundary(AudioSourceKind.System, out string completedText, out string remainderText))
            {
                DateTimeOffset splitTs;
                lock (_stateLock)
                    splitTs = _lastSystemChunkTimestamp != default ? _lastSystemChunkTimestamp : DateTimeOffset.Now;

                _transcriptStore.CommitFinal(
                    AudioSourceKind.System,
                    completedText,
                    splitTs,
                    prevSpeaker.Value.Number,
                    prevSpeaker.Value.Label);

                var nextPartial = _transcriptStore.UpdatePartial(
                    AudioSourceKind.System,
                    remainderText,
                    splitTs,
                    newSpeaker.Number,
                    newSpeaker.Label);

                lock (_stateLock)
                {
                    if (_systemPrePauseBoundary > 0 && _systemPrePauseBoundary <= _systemUtteranceAudio.Count)
                        _systemUtteranceAudio.RemoveRange(0, _systemPrePauseBoundary);
                    else
                        _systemUtteranceAudio.Clear();

                    _systemPrePauseBoundary = 0;
                    _postPauseTurnCheckDispatched = false;
                    _hasPendingPartial[AudioSourceKind.System] = nextPartial is not null;
                    _pendingPartialEndsSentence[AudioSourceKind.System] = nextPartial is not null
                        && TextPostProcessor.EndsWithSentencePunctuation(remainderText);
                    _activeSystemPartialId = nextPartial?.Id ?? 0;
                    _activeSystemPartialSpeaker = nextPartial is not null ? newSpeaker : null;
                    _liveSpeakerIdentifiedForPartialId = nextPartial?.Id ?? 0;
                }
            }
            else
            {
                lock (_stateLock)
                {
                    _systemPrePauseBoundary = 0;
                    _postPauseTurnCheckDispatched = false;
                }
                _engine.ClearPendingTurnBoundary(AudioSourceKind.System);
            }
        }
    }

    private void MaybeDispatchLiveSpeakerJobs(long clearEpoch)
    {
        SpeakerJob? jobToEnqueue = null;
        lock (_stateLock)
        {
            long partialId = _activeSystemPartialId;
            if (partialId <= 0)
                return;

            if (_liveSpeakerIdentifiedForPartialId != partialId)
            {
                if (_systemPrePauseBoundary >= ShortPrePauseSpeakerIdMinSamples
                    && _systemPrePauseBoundary <= _systemUtteranceAudio.Count)
                {
                    float[] snap = _systemUtteranceAudio.GetRange(0, _systemPrePauseBoundary).ToArray();
                    _liveSpeakerIdentifiedForPartialId = partialId;
                    jobToEnqueue = new SpeakerJob(SpeakerJobKind.LivePartialInitial, partialId, snap, clearEpoch);
                }
                else if (_systemUtteranceAudio.Count >= LiveSpeakerIdMinSamples)
                {
                    float[] snap = _systemUtteranceAudio.ToArray();
                    _liveSpeakerIdentifiedForPartialId = partialId;
                    jobToEnqueue = new SpeakerJob(SpeakerJobKind.LivePartialInitial, partialId, snap, clearEpoch);
                }
            }
            else if (_systemPrePauseBoundary > 0 && !_postPauseTurnCheckDispatched)
            {
                int postCount = _systemUtteranceAudio.Count - _systemPrePauseBoundary;
                if (postCount >= PostPauseTurnCheckMinSamples)
                {
                    float[] postSnap = _systemUtteranceAudio.GetRange(_systemPrePauseBoundary, postCount).ToArray();
                    _postPauseTurnCheckDispatched = true;
                    jobToEnqueue = new SpeakerJob(SpeakerJobKind.PostPauseTurnCheck, partialId, postSnap, clearEpoch);
                }
            }
        }

        if (jobToEnqueue is { } job)
            _speakerChannel.Writer.TryWrite(job);
    }

    private void SealOtherSourceForInterleavingLocked(
        AudioSourceKind incomingSource,
        DateTimeOffset timestamp,
        long clearEpoch)
    {
        var other = incomingSource == AudioSourceKind.System
            ? AudioSourceKind.Microphone
            : AudioSourceKind.System;

        bool otherHasOpenPartial;
        lock (_stateLock)
            otherHasOpenPartial = _hasPendingPartial[other];

        if (!otherHasOpenPartial)
            return;

        if (!_engine.TrySealOpenLineForInterleaving(other, out string sealedOtherText)
            || string.IsNullOrWhiteSpace(sealedOtherText))
        {
            return;
        }

        float[]? speakerAudioSnapshot = other == AudioSourceKind.System
            ? TakeSystemAudioSnapshot(preservePostPauseTail: false)
            : null;

        lock (_stateLock)
        {
            _hasPendingPartial[other] = false;
            _pendingPartialEndsSentence[other] = false;
            if (other == AudioSourceKind.System)
            {
                _activeSystemPartialId = 0;
                _activeSystemPartialSpeaker = null;
                _liveSpeakerIdentifiedForPartialId = 0;
            }
        }

        var committed = _transcriptStore.CommitFinal(other, sealedOtherText, timestamp);
        if (committed is not null && speakerAudioSnapshot is not null)
            EnqueueSpeakerIdentification(committed.Id, speakerAudioSnapshot, clearEpoch);
    }

    private void HandleStepResultLocked(
        AudioSourceKind source,
        TranscriptionStepResult result,
        DateTimeOffset timestamp,
        long clearEpoch)
    {
        bool hadExistingPartial;
        lock (_stateLock)
            hadExistingPartial = _hasPendingPartial[source];

        if (result.IsEndpoint)
        {
            if (!hadExistingPartial && !string.IsNullOrWhiteSpace(result.Text))
                SealOtherSourceForInterleavingLocked(source, timestamp, clearEpoch);

            bool hasNextPartial = !string.IsNullOrWhiteSpace(result.NextPartialText);
            float[]? speakerAudioSnapshot = null;
            if (source == AudioSourceKind.System)
            {
                float[]? fallbackAudio = TakeSystemAudioSnapshot(preservePostPauseTail: hasNextPartial);
                if (ShouldRunSpeakerId())
                    speakerAudioSnapshot = result.FinalizedAudio16k is { Length: > 0 }
                        ? result.FinalizedAudio16k
                        : fallbackAudio;
            }

            lock (_stateLock)
            {
                _hasPendingPartial[source] = hasNextPartial;
                _pendingPartialEndsSentence[source] = hasNextPartial
                    && TextPostProcessor.EndsWithSentencePunctuation(result.NextPartialText);
                if (source == AudioSourceKind.System)
                {
                    _activeSystemPartialId = 0;
                    _activeSystemPartialSpeaker = null;
                    _liveSpeakerIdentifiedForPartialId = 0;
                }
            }

            if (!string.IsNullOrWhiteSpace(result.Text))
            {
                var committed = _transcriptStore.CommitFinal(source, result.Text, timestamp);
                if (committed is not null && speakerAudioSnapshot is not null)
                    EnqueueSpeakerIdentification(committed.Id, speakerAudioSnapshot, clearEpoch);
            }
            else
            {
                _transcriptStore.UpdatePartial(source, string.Empty, timestamp);
            }

            if (hasNextPartial)
            {
                var nextPartial = _transcriptStore.UpdatePartial(source, result.NextPartialText!, timestamp);
                if (source == AudioSourceKind.System && nextPartial is not null)
                {
                    lock (_stateLock)
                    {
                        _activeSystemPartialId = nextPartial.Id;
                        _activeSystemPartialSpeaker = null;
                        _liveSpeakerIdentifiedForPartialId = 0;
                    }
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(result.Text))
        {
            if (!hadExistingPartial && result.HasTextChanged)
                SealOtherSourceForInterleavingLocked(source, timestamp, clearEpoch);

            bool endsSentence = TextPostProcessor.EndsWithSentencePunctuation(result.Text);
            lock (_stateLock)
            {
                _hasPendingPartial[source] = true;
                _pendingPartialEndsSentence[source] = endsSentence;
            }

            if (result.HasTextChanged)
            {
                var partial = _transcriptStore.UpdatePartial(source, result.Text, timestamp);
                if (source == AudioSourceKind.System && partial is not null)
                {
                    lock (_stateLock)
                    {
                        if (_activeSystemPartialId != partial.Id)
                        {
                            _activeSystemPartialId = partial.Id;
                            _activeSystemPartialSpeaker = partial.SpeakerNumber is > 0
                                ? new SpeakerIdentity(partial.SpeakerNumber.Value, partial.SpeakerLabel ?? $"Speaker {partial.SpeakerNumber.Value}", 1f)
                                : null;
                            _liveSpeakerIdentifiedForPartialId = partial.SpeakerNumber is > 0 ? partial.Id : 0;
                        }
                    }
                }
            }
        }
    }

    private void FlushPendingSource(AudioSourceKind source)
    {
        lock (_pipelineLock)
        {
            long clearEpoch = Volatile.Read(ref _clearEpoch);
            bool hadPending;
            lock (_stateLock)
            {
                hadPending = _hasPendingPartial[source] || _engine.HasBufferedSpeech(source);
                _hasPendingPartial[source] = false;
                _pendingPartialEndsSentence[source] = false;
                if (source == AudioSourceKind.System)
                {
                    _activeSystemPartialId = 0;
                    _activeSystemPartialSpeaker = null;
                    _liveSpeakerIdentifiedForPartialId = 0;
                }
            }

            float[]? speakerAudioSnapshot = source == AudioSourceKind.System
                ? TakeSystemAudioSnapshot(preservePostPauseTail: false)
                : null;

            if (!hadPending || !_engine.IsLoaded)
                return;

            string drained = _engine.DrainFinalText(source);
            if (!string.IsNullOrWhiteSpace(drained))
            {
                var committed = _transcriptStore.CommitFinal(source, drained, DateTimeOffset.Now);
                if (committed is not null && speakerAudioSnapshot is not null)
                    EnqueueSpeakerIdentification(committed.Id, speakerAudioSnapshot, clearEpoch);
            }
            else
            {
                _transcriptStore.UpdatePartial(source, string.Empty);
            }
        }
    }

    private void WaitForQueuedDrain(AudioSourceKind? kind, int timeoutMs)
    {
        if (_disposed || !_engine.IsLoaded)
            return;

        long deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        while (Environment.TickCount64 < deadline && !_disposed)
        {
            int pending = kind.HasValue
                ? GetQueuedCount(kind.Value)
                : GetQueuedCount(AudioSourceKind.System) + GetQueuedCount(AudioSourceKind.Microphone);
            if (pending <= 0)
                break;

            Thread.Sleep(5);
        }
    }

    private void SetSourceIdleGated(AudioSourceKind source, bool gated)
    {
        if (source == AudioSourceKind.System)
        {
            if (_isSystemIdleGated == gated) return;
            _isSystemIdleGated = gated;
        }
        else
        {
            if (_isMicIdleGated == gated) return;
            _isMicIdleGated = gated;
        }

        SourceIdleStateChanged?.Invoke(this, (source, gated));
    }

    private static float ComputeRms(float[] samples)
    {
        if (samples.Length == 0)
            return 0f;

        double sum = 0;
        for (int i = 0; i < samples.Length; i++)
            sum += samples[i] * samples[i];
        return MathF.Sqrt((float)(sum / samples.Length));
    }

    private static float ComputeMaxSubframeRms(float[] samples)
    {
        if (samples.Length == 0)
            return 0f;

        const int subframeLen = AudioResampler.TargetSampleRate / 50; // 20 ms = 320 samples
        if (samples.Length <= subframeLen)
        {
            double s = 0;
            for (int i = 0; i < samples.Length; i++) s += samples[i] * samples[i];
            return MathF.Sqrt((float)(s / samples.Length));
        }

        double maxMeanSq = 0;
        for (int pos = 0; pos < samples.Length; pos += subframeLen)
        {
            int end = Math.Min(samples.Length, pos + subframeLen);
            int count = end - pos;
            double sum = 0;
            for (int i = pos; i < end; i++) sum += samples[i] * samples[i];
            double meanSq = sum / count;
            if (meanSq > maxMeanSq)
                maxMeanSq = meanSq;
        }

        return MathF.Sqrt((float)maxMeanSq);
    }

    private bool ShouldRunSpeakerId() =>
        _distinguishSystemSpeakers && _speakerIdentifier is { IsLoaded: true };

    private void ResetSystemSpeakerTrackingUnsafe()
    {
        _systemUtteranceAudio.Clear();
        _systemQuietChunksSinceVoiced = 0;
        _systemPrePauseBoundary = 0;
        _postPauseTurnCheckDispatched = false;
        _activeSystemPartialId = 0;
        _liveSpeakerIdentifiedForPartialId = 0;
        _activeSystemPartialSpeaker = null;
    }

    private void AppendSystemAudioUnsafe(float[] samples)
    {
        _systemUtteranceAudio.AddRange(samples);
        if (_systemUtteranceAudio.Count > MaxUtteranceAudioSamples)
        {
            int overflow = _systemUtteranceAudio.Count - MaxUtteranceAudioSamples;
            _systemUtteranceAudio.RemoveRange(0, overflow);
            if (_systemPrePauseBoundary > 0)
                _systemPrePauseBoundary = Math.Max(0, _systemPrePauseBoundary - overflow);
        }
    }

    private float[]? TakeSystemAudioSnapshot(bool preservePostPauseTail)
    {
        lock (_stateLock)
        {
            if (preservePostPauseTail && _systemPrePauseBoundary > 0 && _systemPrePauseBoundary <= _systemUtteranceAudio.Count)
            {
                float[]? preSnap = ShouldRunSpeakerId()
                    ? _systemUtteranceAudio.GetRange(0, _systemPrePauseBoundary).ToArray()
                    : null;
                _systemUtteranceAudio.RemoveRange(0, _systemPrePauseBoundary);
                _systemPrePauseBoundary = 0;
                _postPauseTurnCheckDispatched = false;
                return preSnap;
            }

            float[]? snap = ShouldRunSpeakerId() && _systemUtteranceAudio.Count > 0
                ? _systemUtteranceAudio.ToArray()
                : null;
            _systemUtteranceAudio.Clear();
            _systemQuietChunksSinceVoiced = 0;
            _systemPrePauseBoundary = 0;
            _postPauseTurnCheckDispatched = false;
            return snap;
        }
    }

    private void EnqueueSpeakerIdentification(long entryId, float[] audio16k, long clearEpoch)
    {
        if (_disposed || !ShouldRunSpeakerId())
            return;

        _speakerChannel.Writer.TryWrite(new SpeakerJob(SpeakerJobKind.FinalizedUtterance, entryId, audio16k, clearEpoch));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        _systemSource.AudioChunkAvailable -= OnAudioChunkAvailable;
        _micSource.AudioChunkAvailable -= OnAudioChunkAvailable;
        _systemSource.CaptureError -= OnSourceError;
        _micSource.CaptureError -= OnSourceError;

        _systemSource.Stop();
        _micSource.Stop();

        _audioChannel.Writer.TryComplete();
        _speakerChannel.Writer.TryComplete();
        await _cts.CancelAsync();

        try { await Task.WhenAll(_workerTask, _silenceWatchdogTask, _speakerWorkerTask); }
        catch (OperationCanceledException) { }

        _micVoiceGate?.Dispose();
        _cts.Dispose();
    }
}
