namespace ThirdEar.Core.Audio;

/// <summary>
/// Volume-independent, duration-invariant Automatic Gain Control (AGC) tailored for speech recognition:
/// - Adaptive ambient noise-floor tracking (prevents boosting steady remote Teams hum / fan noise to +31 dB)
/// - Instantaneous lookahead-style peak ceiling (eliminates 10 ms WASAPI packet overdrive clipping on speech onsets)
/// - Real time constants (identical behavior for 10 ms, 80 ms, or 1000 ms buffers)
/// - 250 ms speech-hold gate so soft consonants &amp; brief inter-syllable dips never pump or droop
/// - Source-aware profiles:
///   * System Loopback (digital PCM): ultra-low -65 dBFS floor &amp; +31.1 dB max boost (hears 1-2% Windows volume!)
///   * Microphone (analog preamp): -57 dBFS floor &amp; +27.6 dB max boost (lifts quiet mics without amplifying fan hiss).
/// </summary>
public sealed class SpeechGainNormalizer
{
    private const float TargetRms = 0.16f;              // ~ -16 dBFS: ideal speech energy for mel-spectrogram ASR
    private const float MinGain = 0.5f;
    private const float AttackTauSeconds = 0.015f;      // Fast attenuation on sudden loud speech/bursts (15 ms)
    private const float ReleaseTauSeconds = 0.200f;     // Smooth gain lift without syllable pumping
    private const float SilenceDecayTauSeconds = 0.90f; // Crisp return toward unity after hold expires
    private const float SpeechHoldSeconds = 0.250f;     // Hold gain steady across brief syllable/consonant dips
    private const float AmbientRiseTauSeconds = 2.00f;  // Smooth ambient hum adaptation (never eats 1 s quiet speech)
    private const float AmbientFallTauSeconds = 0.12f;  // Fast recovery down to true silence floor
    private const float AmbientMaxTrackRms = 0.006f;    // Only track low-level background hum (never 5%+ speech!)
    private const float PeakCeiling = 0.88f;            // Instantaneous brickwall ceiling below SoftLimit knee

    private readonly float _noiseFloorRms;
    private readonly float _minAmbientFloorRms;
    private readonly float _maxGain;

    private float _currentGain = 1.0f;
    private float _ambientFloorRms;
    private int _holdSamplesRemaining;

    public SpeechGainNormalizer(AudioSourceKind sourceKind = AudioSourceKind.Microphone)
    {
        if (sourceKind == AudioSourceKind.System)
        {
            // Digital WASAPI loopback has very low noise floor; -65 dBFS floor lifts even 2% Windows/Teams
            // volume cleanly to -16 dBFS while adaptive ambient tracking stops steady remote-mic hum from pumping.
            _noiseFloorRms = 0.00055f;     // ~ -65 dBFS
            _minAmbientFloorRms = 0.00018f;
            _maxGain = 40.0f;              // Up to +32.0 dB
        }
        else
        {
            // Analog microphones carry room/preamp noise; gate higher so fan hiss stays quiet.
            _noiseFloorRms = 0.0014f;      // ~ -57 dBFS
            _minAmbientFloorRms = 0.00050f;
            _maxGain = 24.0f;              // Up to +27.6 dB
        }

        _ambientFloorRms = _minAmbientFloorRms;
    }

    public float CurrentGain => _currentGain;
    public float NoiseFloorRms => _noiseFloorRms;
    public float AmbientFloorRms => _ambientFloorRms;
    public float MaxGain => _maxGain;

    public void Reset()
    {
        _currentGain = 1.0f;
        _ambientFloorRms = _minAmbientFloorRms;
        _holdSamplesRemaining = 0;
    }

    /// <summary>
    /// Advances AGC silence relaxation cleanly when the audio driver reports a silent buffer.
    /// </summary>
    public void ProcessSilence(int sampleCount, int sampleRate = AudioResampler.TargetSampleRate)
    {
        if (sampleCount <= 0 || sampleRate <= 0)
            return;

        float totalDt = sampleCount / (float)sampleRate;
        float fall = 1f - MathF.Exp(-totalDt / AmbientFallTauSeconds);
        _ambientFloorRms += (_minAmbientFloorRms - _ambientFloorRms) * fall;

        int decaySamples = ConsumeHold(sampleCount);
        if (decaySamples <= 0)
            return;

        float dt = decaySamples / (float)sampleRate;
        float decay = 1f - MathF.Exp(-dt / SilenceDecayTauSeconds);
        _currentGain += (1.0f - _currentGain) * decay;
    }

    public void ProcessInPlace(Span<float> samples, float chunkRms, int sampleRate = AudioResampler.TargetSampleRate)
    {
        if (samples.IsEmpty)
            return;

        int safeRate = Math.Max(1, sampleRate);
        float dt = samples.Length / (float)safeRate;
        float safeRms = float.IsFinite(chunkRms) && chunkRms > 0f ? chunkRms : 0f;

        // Sanitize non-finite samples and measure true packet peak BEFORE deciding gain so
        // instantaneous peak-ceiling clamping prevents 10 ms packet overdrive on speech onsets.
        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float v = samples[i];
            if (!float.IsFinite(v))
            {
                samples[i] = 0f;
                continue;
            }
            float abs = MathF.Abs(v);
            if (abs > peak) peak = abs;
        }

        float peakSafeGain = peak > 1e-6f ? MathF.Max(MinGain, PeakCeiling / peak) : _maxGain;

        // Track adaptive ambient noise floor (fast drop on silence, slow rise only on low steady hum)
        if (safeRms < _ambientFloorRms)
        {
            float fall = 1f - MathF.Exp(-dt / AmbientFallTauSeconds);
            _ambientFloorRms = MathF.Max(_minAmbientFloorRms, _ambientFloorRms + (safeRms - _ambientFloorRms) * fall);
        }
        else if (safeRms < AmbientMaxTrackRms)
        {
            float rise = 1f - MathF.Exp(-dt / AmbientRiseTauSeconds);
            _ambientFloorRms = MathF.Min(AmbientMaxTrackRms, _ambientFloorRms + (safeRms - _ambientFloorRms) * rise);
        }

        float speechGate = MathF.Max(_noiseFloorRms, _ambientFloorRms * 1.95f);

        if (safeRms < speechGate)
        {
            int decaySamples = ConsumeHold(samples.Length);
            float startG = MathF.Min(_currentGain, peakSafeGain);

            if (decaySamples > 0)
            {
                float decayDt = decaySamples / (float)safeRate;
                float decay = 1f - MathF.Exp(-decayDt / SilenceDecayTauSeconds);
                _currentGain += (1.0f - _currentGain) * decay;
            }

            float endG = MathF.Min(_currentGain, peakSafeGain);
            _currentGain = Math.Clamp(endG, MinGain, _maxGain);

            if (MathF.Abs(startG - 1.0f) > 0.01f || MathF.Abs(endG - 1.0f) > 0.01f)
            {
                float sStep = (endG - startG) / samples.Length;
                float g = startG;
                for (int i = 0; i < samples.Length; i++)
                {
                    g += sStep;
                    samples[i] = SoftLimit(samples[i] * g);
                }
            }
            return;
        }

        // Active speech detected: refresh 250 ms hold timer so trailing consonants stay crisp
        _holdSamplesRemaining = (int)(SpeechHoldSeconds * safeRate);

        // Cap gain relative to ambient floor when sustained background hum is present (> -58 dBFS)
        // so steady remote-mic hum is never amplified into loud hiss between words, while 2-5% clean
        // Windows volume speech still gets full boost.
        float ambientSafeMaxGain = _ambientFloorRms > 0.0012f
            ? Math.Clamp(0.022f / _ambientFloorRms, 1.0f, _maxGain)
            : _maxGain;

        float desiredGain = Math.Clamp(TargetRms / safeRms, MinGain, MathF.Min(_maxGain, ambientSafeMaxGain));
        desiredGain = MathF.Min(desiredGain, peakSafeGain);

        float tau = desiredGain < _currentGain ? AttackTauSeconds : ReleaseTauSeconds;
        float coeff = 1f - MathF.Exp(-dt / tau);
        // CRITICAL: Instantaneous peak-ceiling clamp on BOTH startGain and endGain!
        // When a normal-volume word arrives right after a boosted quiet passage on a 10 ms WASAPI packet,
        // clamping startGain immediately prevents 150 ms of brick-wall square-wave clipping on opening consonants.
        float startGain = MathF.Min(_currentGain, peakSafeGain);
        float endGain = startGain + (desiredGain - startGain) * coeff;
        endGain = MathF.Min(endGain, peakSafeGain);
        _currentGain = Math.Clamp(endGain, MinGain, _maxGain);

        // Interpolate gain smoothly across samples to avoid zipper clicks
        float step = (_currentGain - startGain) / samples.Length;
        float gain = startGain;
        for (int i = 0; i < samples.Length; i++)
        {
            gain += step;
            samples[i] = SoftLimit(samples[i] * gain);
        }
    }

    private int ConsumeHold(int sampleCount)
    {
        if (_holdSamplesRemaining <= 0)
            return sampleCount;

        if (sampleCount <= _holdSamplesRemaining)
        {
            _holdSamplesRemaining -= sampleCount;
            return 0;
        }

        int remainder = sampleCount - _holdSamplesRemaining;
        _holdSamplesRemaining = 0;
        return remainder;
    }

    private static float SoftLimit(float x)
    {
        const float knee = 0.88f;
        float abs = MathF.Abs(x);
        if (abs <= knee)
            return x;

        // Smooth tanh saturation above 0.88 so peaks never hard-clip
        float excess = (abs - knee) / (1.0f - knee);
        float limited = knee + (1.0f - knee) * MathF.Tanh(excess);
        return x < 0f ? -limited : limited;
    }
}
