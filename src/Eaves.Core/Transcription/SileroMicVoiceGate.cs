using Eaves.Core.Audio;
using SherpaOnnx;

namespace Eaves.Core.Transcription;

/// <summary>
/// Optional neural speech detector used to keep the Microphone channel idle-gated
/// during steady room noise, keyboard typing, mouse clicks, and breathing while
/// waking immediately on human voice.
/// </summary>
public interface IMicVoiceGate : IDisposable
{
    bool IsNeuralVadActive { get; }
    void Configure(string? sileroVadPath, float sensitivity);
    bool ContainsSpeech(float[] samples16kMono, out bool usedNeuralVad);
    void Reset();
}

/// <summary>
/// Lightweight CPU Silero VAD (630 KB ONNX, &lt; 0.2 ms per 80 ms chunk, 0% GPU)
/// front-end gate for Microphone idle-gating. Gracefully reports <c>usedNeuralVad = false</c>
/// when <c>silero_vad.onnx</c> is not installed so <see cref="DualTranscriptionCoordinator"/>
/// falls back seamlessly to its tunable adaptive energy gate.
/// </summary>
public sealed class SileroMicVoiceGate : IMicVoiceGate
{
    private const int SileroWindowSamples = 512; // 32 ms @ 16 kHz

    private readonly Lock _sync = new();
    private readonly List<float> _pending = new(SileroWindowSamples * 6);
    private readonly float[] _windowScratch = new float[SileroWindowSamples];
    private int _pendingOffset;

    private VoiceActivityDetector? _vad;
    private string? _configuredPath;
    private float _configuredSensitivity = 0.55f;
    private string? _loadedPath;
    private float _loadedThreshold = -1f;
    private bool _dirty;
    private bool _disposed;

    public bool IsNeuralVadActive
    {
        get
        {
            lock (_sync)
                return _vad is not null;
        }
    }

    public static float MapSensitivityToThreshold(float sensitivity) =>
        Math.Clamp(0.14f + Math.Clamp(sensitivity, 0.05f, 0.95f) * 0.50f, 0.15f, 0.72f);

    public void Configure(string? sileroVadPath, float sensitivity)
    {
        float clamped = Math.Clamp(sensitivity, 0f, 0.95f);
        lock (_sync)
        {
            if (_disposed) return;

            string? normalizedPath = string.IsNullOrWhiteSpace(sileroVadPath) ? null : sileroVadPath;
            bool pathChanged = !string.Equals(_configuredPath, normalizedPath, StringComparison.OrdinalIgnoreCase);
            bool sensChanged = Math.Abs(_configuredSensitivity - clamped) > 0.005f;
            if (!pathChanged && !sensChanged && (_vad is not null || normalizedPath is null))
                return;

            _configuredPath = normalizedPath;
            _configuredSensitivity = clamped;
            _dirty = true;
        }
    }

    public bool ContainsSpeech(float[] samples16kMono, out bool usedNeuralVad)
    {
        lock (_sync)
        {
            if (_disposed || samples16kMono.Length == 0 || _configuredSensitivity <= 0.01f)
            {
                usedNeuralVad = false;
                return true;
            }

            EnsureLoadedLocked();
            if (_vad is null)
            {
                usedNeuralVad = false;
                return false;
            }

            usedNeuralVad = true;
            _pending.AddRange(samples16kMono);

            bool detected = false;
            while (_pendingOffset + SileroWindowSamples <= _pending.Count)
            {
                _pending.CopyTo(_pendingOffset, _windowScratch, 0, SileroWindowSamples);
                _pendingOffset += SileroWindowSamples;

                _vad.AcceptWaveform(_windowScratch);

                while (!_vad.IsEmpty())
                {
                    _vad.Pop();
                    detected = true;
                }

                if (_vad.IsSpeechDetected())
                    detected = true;
            }

            if (_pendingOffset >= SileroWindowSamples * 4)
            {
                _pending.RemoveRange(0, _pendingOffset);
                _pendingOffset = 0;
            }

            return detected;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _pending.Clear();
            _pendingOffset = 0;
            try { _vad?.Reset(); } catch { }
        }
    }

    private void EnsureLoadedLocked()
    {
        if (!_dirty && _vad is not null)
            return;

        _dirty = false;

        if (string.IsNullOrWhiteSpace(_configuredPath)
            || _configuredSensitivity <= 0.01f
            || !File.Exists(_configuredPath))
        {
            DisposeVadLocked();
            return;
        }

        float targetThreshold = MapSensitivityToThreshold(_configuredSensitivity);
        if (_vad is not null
            && string.Equals(_loadedPath, _configuredPath, StringComparison.OrdinalIgnoreCase)
            && Math.Abs(_loadedThreshold - targetThreshold) < 0.005f)
        {
            return;
        }

        DisposeVadLocked();
        try
        {
            var cfg = new VadModelConfig();
            cfg.SileroVad.Model = _configuredPath;
            cfg.SileroVad.Threshold = targetThreshold;
            cfg.SileroVad.MinSpeechDuration = 0.03f;  // 2 x 32 ms windows: rejects single-frame clicks while waking ~64 ms faster
            cfg.SileroVad.MinSilenceDuration = 0.20f; // Crisp drop back to non-speech after speaking stops
            cfg.SileroVad.WindowSize = SileroWindowSamples;
            cfg.SileroVad.MaxSpeechDuration = 12.0f;
            cfg.SampleRate = AudioResampler.TargetSampleRate;
            cfg.NumThreads = 1;
            cfg.Provider = "cpu";
            cfg.Debug = 0;

            _vad = new VoiceActivityDetector(cfg, bufferSizeInSeconds: 15.0f);
            _loadedPath = _configuredPath;
            _loadedThreshold = targetThreshold;
            _pending.Clear();
            _pendingOffset = 0;
        }
        catch
        {
            DisposeVadLocked();
        }
    }

    private void DisposeVadLocked()
    {
        try { _vad?.Dispose(); } catch { }
        _vad = null;
        _loadedPath = null;
        _loadedThreshold = -1f;
        _pending.Clear();
        _pendingOffset = 0;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            DisposeVadLocked();
        }
    }
}
