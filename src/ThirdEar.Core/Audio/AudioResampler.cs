using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace ThirdEar.Core.Audio;

/// <summary>
/// Studio-grade, low-allocation stateful audio front-end:
/// 1. Smart multi-channel downmix (handles mono, stereo, single-side XLR USB interfaces,
///    and 5.1/7.1 virtual surround headsets without losing -6 to -12 dB from silent channels).
/// 2. Stateful 20 Hz DC-blocking high-pass filter (eliminates USB mic DC bias &amp; desk rumble
///    that otherwise breaks silence gating and AGC).
/// 3. Precomputed 256-phase 17-tap Hann-windowed Sinc polyphase FIR resampler to 16 kHz mono
///    (zero per-sample trig calls, exact integer fast-path for 48/32/96 kHz, glitch-free silence handling).
/// 4. Optional duration-invariant Speech AGC so ASR always receives optimal loudness regardless
///    of Windows/Teams volume levels.
/// </summary>
public sealed class AudioResampler
{
    public const int TargetSampleRate = 16000;
    private const int HalfTaps = 8;                    // 17-tap windowed-sinc kernel (-8 .. +8)
    private const int Taps = HalfTaps * 2 + 1;         // 17
    private const int HistorySize = Taps;              // 17 samples of overlap
    private const int PolyphasePhases = 256;           // Sub-sample LUT resolution for fractional ratios

    private sealed class PolyphaseTable
    {
        public readonly float[] Weights; // Layout: [phase * Taps + tapIdx], pre-normalized
        public readonly double Ratio;
        public readonly bool IsExactIntegerRatio;
        public readonly int IntegerStep;

        public PolyphaseTable(int inputSampleRate, int outputSampleRate)
        {
            Ratio = (double)inputSampleRate / outputSampleRate;
            int rounded = (int)Math.Round(Ratio);
            IsExactIntegerRatio = rounded >= 1 && Math.Abs(Ratio - rounded) < 1e-9;
            IntegerStep = IsExactIntegerRatio ? rounded : 0;

            double cutoff = Ratio > 1.0 ? 0.45 / Ratio : 0.45;
            int phaseCount = IsExactIntegerRatio ? 1 : PolyphasePhases + 1;
            Weights = new float[phaseCount * Taps];

            Span<double> tmp = stackalloc double[Taps];
            for (int p = 0; p < phaseCount; p++)
            {
                double frac = IsExactIntegerRatio ? 0.0 : (double)p / PolyphasePhases;
                double weightSum = 0.0;

                for (int t = 0; t < Taps; t++)
                {
                    int k = t - HalfTaps;
                    double dist = k - frac;
                    double window = 0.5 * (1.0 + Math.Cos(Math.PI * dist / (HalfTaps + 1)));
                    double x = 2.0 * cutoff * dist;
                    double sinc = Math.Abs(x) < 1e-8 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);
                    double w = window * sinc;
                    tmp[t] = w;
                    weightSum += w;
                }

                double invSum = weightSum > 1e-12 ? 1.0 / weightSum : 0.0;
                int rowOffset = p * Taps;
                for (int t = 0; t < Taps; t++)
                    Weights[rowOffset + t] = (float)(tmp[t] * invSum);
            }
        }
    }

    private static readonly ConcurrentDictionary<int, PolyphaseTable> TableCache = new();

    private readonly SpeechGainNormalizer _agc;
    private readonly float[] _history = new float[HistorySize];
    private double _phase;
    private bool _initialized;
    private float _dcEstimate;
    private float[] _monoScratch = [];
    private float[] _outScratch = [];
    private double[] _channelEnergy = [];
    private double[] _channelEnergySmooth = [];
    private bool[] _channelActive = [];

    public AudioResampler(AudioSourceKind sourceKind = AudioSourceKind.Microphone)
    {
        _agc = new SpeechGainNormalizer(sourceKind);
    }

    public bool EnableAutoGain { get; set; } = true;

    public readonly record struct ResampleResult(float[] Samples, float RawRmsLevel);

    public void Reset()
    {
        _phase = 0;
        _initialized = false;
        _dcEstimate = 0f;
        Array.Clear(_history);
        Array.Clear(_channelEnergySmooth);
        _agc.Reset();
    }

    public ResampleResult Process(ReadOnlySpan<byte> rawBytes, AudioSampleFormat format)
    {
        if (rawBytes.IsEmpty || format.Channels <= 0 || format.SampleRate <= 0)
            return new ResampleResult([], 0f);

        int blockAlign = format.BlockAlign;
        int frameCount = rawBytes.Length / blockAlign;
        if (frameCount == 0)
            return new ResampleResult([], 0f);

        int maxOut = EstimateMaxOutputSamples(frameCount, format.SampleRate);
        if (_outScratch.Length < maxOut)
            _outScratch = new float[maxOut];

        int count = ProcessInto(rawBytes, format, _outScratch, out float rawRms);
        if (count == 0)
            return new ResampleResult([], rawRms);

        var result = new float[count];
        _outScratch.AsSpan(0, count).CopyTo(result);
        return new ResampleResult(result, rawRms);
    }

    /// <summary>
    /// Zero-allocation resampling path for real-time audio callbacks. Writes resampled 16 kHz mono
    /// float32 samples into <paramref name="destination"/> and returns the sample count written.
    /// </summary>
    public int ProcessInto(
        ReadOnlySpan<byte> rawBytes,
        AudioSampleFormat format,
        Span<float> destination,
        out float rawRms)
    {
        rawRms = 0f;
        if (rawBytes.IsEmpty || format.Channels <= 0 || format.SampleRate <= 0)
            return 0;

        int blockAlign = format.BlockAlign;
        int frameCount = rawBytes.Length / blockAlign;
        if (frameCount == 0)
            return 0;

        int totalMono = HistorySize + frameCount;
        if (_monoScratch.Length < totalMono)
            _monoScratch = new float[totalMono];

        // Copy overlap history from previous chunk into prefix [0 .. HistorySize)
        Array.Copy(_history, 0, _monoScratch, 0, HistorySize);

        Span<float> currentMono = _monoScratch.AsSpan(HistorySize, frameCount);
        rawRms = DownmixAndRemoveDc(rawBytes, format, frameCount, currentMono);

        // Save tail of current chunk into overlap history for the next chunk
        SaveHistoryTail(currentMono, frameCount);

        int outCount = ResampleMonoInto(currentMono, totalMono, frameCount, format.SampleRate, destination);
        if (EnableAutoGain && outCount > 0)
            _agc.ProcessInPlace(destination[..outCount], rawRms, TargetSampleRate);

        return outCount;
    }

    /// <summary>
    /// Advances resampler history, phase, DC blocker, and AGC cleanly when WASAPI reports a
    /// hardware Silent packet so resuming audio never injects stale filter clicks or gain spikes.
    /// </summary>
    public int ProcessSilenceInto(int inputFrameCount, int inputSampleRate, Span<float> destination)
    {
        if (inputFrameCount <= 0 || inputSampleRate <= 0)
            return 0;

        int outCount;
        if (inputSampleRate == TargetSampleRate)
        {
            outCount = Math.Min(inputFrameCount, destination.Length);
            destination[..outCount].Clear();
            _phase = 0;
        }
        else
        {
            double ratio = (double)inputSampleRate / TargetSampleRate;
            double pos = _phase;
            outCount = 0;
            while (pos < inputFrameCount && outCount < destination.Length)
            {
                destination[outCount++] = 0f;
                pos += ratio;
            }
            _phase = pos - inputFrameCount;
        }

        // Decay history & DC filter state cleanly toward zero
        if (inputFrameCount >= HistorySize)
        {
            Array.Clear(_history);
        }
        else
        {
            int keep = HistorySize - inputFrameCount;
            Array.Copy(_history, inputFrameCount, _history, 0, keep);
            Array.Clear(_history, keep, inputFrameCount);
        }

        _dcEstimate = 0f;
        _initialized = true;
        _agc.ProcessSilence(outCount, TargetSampleRate);
        return outCount;
    }

    public int EstimateMaxOutputSamples(int inputFrameCount, int inputSampleRate)
    {
        if (inputFrameCount <= 0 || inputSampleRate <= 0)
            return 0;
        if (inputSampleRate == TargetSampleRate)
            return inputFrameCount;

        double ratio = (double)inputSampleRate / TargetSampleRate;
        return Math.Max(0, (int)Math.Ceiling((inputFrameCount - _phase) / ratio) + 4);
    }

    private void SaveHistoryTail(ReadOnlySpan<float> currentMono, int frameCount)
    {
        if (frameCount >= HistorySize)
        {
            currentMono.Slice(frameCount - HistorySize, HistorySize).CopyTo(_history);
        }
        else
        {
            int keep = HistorySize - frameCount;
            Array.Copy(_history, frameCount, _history, 0, keep);
            currentMono.CopyTo(_history.AsSpan(keep, frameCount));
        }
    }

    private int ResampleMonoInto(
        ReadOnlySpan<float> currentMono,
        int totalMono,
        int frameCount,
        int inputSampleRate,
        Span<float> destination)
    {
        if (inputSampleRate == TargetSampleRate)
        {
            int count = Math.Min(frameCount, destination.Length);
            currentMono[..count].CopyTo(destination);
            _initialized = true;
            _phase = 0;
            return count;
        }

        var table = TableCache.GetOrAdd(inputSampleRate, static sr => new PolyphaseTable(sr, TargetSampleRate));

        if (!_initialized)
        {
            // Seed history with first sample to prevent startup transient
            Array.Fill(_monoScratch, currentMono[0], 0, HistorySize);
            _phase = 0;
            _initialized = true;
        }

        int outIdx = 0;
        int centerOffset = HistorySize - HalfTaps;
        float[] mono = _monoScratch;
        float[] weights = table.Weights;

        // Ultra-fast exact integer decimation path (48 kHz -> 16 kHz = 3:1, 32 -> 16 = 2:1, 96 -> 16 = 6:1)
        if (table.IsExactIntegerRatio && Math.Abs(_phase - Math.Round(_phase)) < 1e-7)
        {
            int step = table.IntegerStep;
            int pos = (int)Math.Round(_phase);
            int maxSafeCenter = totalMono - 1 - HalfTaps;

            while (pos < frameCount && outIdx < destination.Length)
            {
                int center = centerOffset + pos;
                float sum = 0f;

                if (center >= HalfTaps && center <= maxSafeCenter)
                {
                    int start = center - HalfTaps;
                    // 4-way unrolled 17-tap symmetric FIR dot product for clean JIT pipelining & FMA
                    sum =
                        (mono[start]      * weights[0]  + mono[start + 1]  * weights[1])  +
                        (mono[start + 2]  * weights[2]  + mono[start + 3]  * weights[3])  +
                        (mono[start + 4]  * weights[4]  + mono[start + 5]  * weights[5])  +
                        (mono[start + 6]  * weights[6]  + mono[start + 7]  * weights[7])  +
                        (mono[start + 8]  * weights[8]  + mono[start + 9]  * weights[9])  +
                        (mono[start + 10] * weights[10] + mono[start + 11] * weights[11]) +
                        (mono[start + 12] * weights[12] + mono[start + 13] * weights[13]) +
                        (mono[start + 14] * weights[14] + mono[start + 15] * weights[15]) +
                        (mono[start + 16] * weights[16]);
                }
                else
                {
                    int start = center - HalfTaps;
                    for (int t = 0; t < Taps; t++)
                    {
                        int idx = Math.Clamp(start + t, 0, totalMono - 1);
                        sum += mono[idx] * weights[t];
                    }
                }

                destination[outIdx++] = Math.Clamp(sum, -1f, 1f);
                pos += step;
            }

            _phase = pos - frameCount;
            return outIdx;
        }

        // General fractional-ratio polyphase LUT path (44.1 kHz, 24 kHz, 8 kHz Bluetooth HFP, etc.)
        double dPos = _phase;
        double ratio = table.Ratio;
        int maxSafeBase = totalMono - 1 - HalfTaps;

        while (dPos < frameCount && outIdx < destination.Length)
        {
            double center = centerOffset + dPos;
            int baseIdx = (int)Math.Floor(center);
            double frac = center - baseIdx;

            double scaledPhase = frac * PolyphasePhases;
            int p0 = (int)scaledPhase;
            if (p0 >= PolyphasePhases) p0 = PolyphasePhases - 1;
            float alpha = (float)(scaledPhase - p0);
            float oneMinusAlpha = 1f - alpha;

            int row0 = p0 * Taps;
            int row1 = row0 + Taps;
            float sum = 0f;

            if (baseIdx >= HalfTaps && baseIdx <= maxSafeBase)
            {
                int start = baseIdx - HalfTaps;
                for (int t = 0; t < Taps; t++)
                {
                    float w = weights[row0 + t] * oneMinusAlpha + weights[row1 + t] * alpha;
                    sum += mono[start + t] * w;
                }
            }
            else
            {
                int start = baseIdx - HalfTaps;
                for (int t = 0; t < Taps; t++)
                {
                    int idx = Math.Clamp(start + t, 0, totalMono - 1);
                    float w = weights[row0 + t] * oneMinusAlpha + weights[row1 + t] * alpha;
                    sum += mono[idx] * w;
                }
            }

            destination[outIdx++] = Math.Clamp(sum, -1f, 1f);
            dPos += ratio;
        }

        _phase = dPos - frameCount;
        return outIdx;
    }

    /// <summary>
    /// Downmixes multi-channel PCM/Float audio to mono with smart active-channel weighting
    /// (prevents -6 dB loss on mono XLR USB interfaces and -12 dB loss on 5.1/7.1 headsets),
    /// then removes DC offset / sub-20 Hz rumble before measuring RMS.
    /// </summary>
    private float DownmixAndRemoveDc(
        ReadOnlySpan<byte> rawBytes,
        AudioSampleFormat format,
        int frameCount,
        Span<float> destMono)
    {
        int channels = format.Channels;
        int blockAlign = format.BlockAlign;
        int bps = format.BytesPerSample;

        // 4 Hz exponential DC-offset tracker (removes USB mic DC bias without speech-band phase shift or step overshoot)
        float dcAlpha = 1f - MathF.Exp(-2f * MathF.PI * 4f / Math.Max(8000, format.SampleRate));
        float dc = _dcEstimate;
        double sumSquares = 0;
        float rawMaxAbs = 0f;

        // Ultra-fast direct float32 span path (99% of Windows WASAPI shared-mode streams)
        if (BitConverter.IsLittleEndian && format.Encoding == AudioEncodingKind.IeeeFloat32)
        {
            ReadOnlySpan<float> fSamples = MemoryMarshal.Cast<byte, float>(rawBytes[..(frameCount * blockAlign)]);
            if (channels == 1)
            {
                for (int f = 0; f < frameCount; f++)
                {
                    float x = Sanitize(fSamples[f]);
                    float absX = MathF.Abs(x);
                    if (absX > rawMaxAbs) rawMaxAbs = absX;
                    dc += (x - dc) * dcAlpha;
                    float clamped = Math.Clamp(x - dc, -1f, 1f);
                    destMono[f] = clamped;
                    sumSquares += clamped * clamped;
                }
            }
            else if (channels == 2)
            {
                double energyL = 0, energyR = 0, crossProd = 0;
                int probeStep = Math.Max(1, frameCount / 24);
                for (int f = 0; f < frameCount; f += probeStep)
                {
                    int idx = f * 2;
                    float l = Sanitize(fSamples[idx]);
                    float r = Sanitize(fSamples[idx + 1]);
                    energyL += l * l;
                    energyR += r * r;
                    crossProd += l * r;
                }

                float wL = 0.5f, wR = 0.5f;
                if (energyL > 1e-10 && energyR < energyL * 0.005) { wL = 1f; wR = 0f; }
                else if (energyR > 1e-10 && energyL < energyR * 0.005) { wL = 0f; wR = 1f; }
                else if (energyL > 1e-10 && energyR > 1e-10 && crossProd < -0.5 * Math.Sqrt(energyL * energyR))
                {
                    // Inverted-phase stereo (L ≈ -R): subtract instead of summing to prevent total phase cancellation
                    wL = 0.5f;
                    wR = -0.5f;
                }

                for (int f = 0; f < frameCount; f++)
                {
                    int idx = f * 2;
                    float x = Sanitize(fSamples[idx]) * wL + Sanitize(fSamples[idx + 1]) * wR;
                    float absX = MathF.Abs(x);
                    if (absX > rawMaxAbs) rawMaxAbs = absX;
                    dc += (x - dc) * dcAlpha;
                    float clamped = Math.Clamp(x - dc, -1f, 1f);
                    destMono[f] = clamped;
                    sumSquares += clamped * clamped;
                }
            }
            else
            {
                if (_channelEnergy.Length < channels)
                {
                    _channelEnergy = new double[channels];
                    _channelEnergySmooth = new double[channels];
                    _channelActive = new bool[channels];
                }

                Array.Clear(_channelEnergy, 0, channels);
                int probeStep = Math.Max(1, frameCount / 32);
                int probeCount = 0;
                for (int f = 0; f < frameCount; f += probeStep)
                {
                    int baseIdx = f * channels;
                    for (int ch = 0; ch < channels; ch++)
                    {
                        float v = Sanitize(fSamples[baseIdx + ch]);
                        _channelEnergy[ch] += v * v;
                    }
                    probeCount++;
                }

                double invProbes = probeCount > 0 ? 1.0 / probeCount : 1.0;
                double maxEnergy = 0;
                for (int ch = 0; ch < channels; ch++)
                {
                    double meanSq = _channelEnergy[ch] * invProbes;
                    // Smooth per-channel activity across packets so 5.1/7.1 divisors never chatter mid-word
                    double prev = _channelEnergySmooth[ch];
                    double smoothed = meanSq > prev ? (prev * 0.35 + meanSq * 0.65) : (prev * 0.90 + meanSq * 0.10);
                    _channelEnergySmooth[ch] = smoothed;
                    if (smoothed > maxEnergy) maxEnergy = smoothed;
                }

                int activeChannels = 0;
                double activeThreshold = maxEnergy * 0.01;
                for (int ch = 0; ch < channels; ch++)
                {
                    bool active = _channelEnergySmooth[ch] > activeThreshold && _channelEnergySmooth[ch] > 1e-10;
                    _channelActive[ch] = active;
                    if (active) activeChannels++;
                }

                float invDivisor = activeChannels > 0 ? 1f / activeChannels : 1f / channels;
                bool filterActive = activeChannels > 0;

                for (int f = 0; f < frameCount; f++)
                {
                    int baseIdx = f * channels;
                    float sum = 0f;
                    for (int ch = 0; ch < channels; ch++)
                    {
                        if (!filterActive || _channelActive[ch])
                            sum += Sanitize(fSamples[baseIdx + ch]);
                    }

                    float x = sum * invDivisor;
                    float absX = MathF.Abs(x);
                    if (absX > rawMaxAbs) rawMaxAbs = absX;
                    dc += (x - dc) * dcAlpha;
                    float clamped = Math.Clamp(x - dc, -1f, 1f);
                    destMono[f] = clamped;
                    sumSquares += clamped * clamped;
                }
            }

            _dcEstimate = dc;
            if (rawMaxAbs == 0f && MathF.Abs(dc) < 1e-4f)
            {
                destMono.Clear();
                return 0f;
            }
            return MathF.Sqrt((float)(sumSquares / frameCount));
        }

        if (channels == 1)
        {
            for (int f = 0; f < frameCount; f++)
            {
                float x = Sanitize(ReadSample(rawBytes.Slice(f * blockAlign, bps), format.Encoding));
                float absX = MathF.Abs(x);
                if (absX > rawMaxAbs) rawMaxAbs = absX;
                dc += (x - dc) * dcAlpha;
                float clamped = Math.Clamp(x - dc, -1f, 1f);
                destMono[f] = clamped;
                sumSquares += clamped * clamped;
            }
        }
        else if (channels == 2)
        {
            // Probe whether stereo has signal on both channels, only one side (2-in USB XLR), or inverted phase
            double energyL = 0, energyR = 0, crossProd = 0;
            int probeStep = Math.Max(1, frameCount / 24);
            for (int f = 0; f < frameCount; f += probeStep)
            {
                int off = f * blockAlign;
                float l = Sanitize(ReadSample(rawBytes.Slice(off, bps), format.Encoding));
                float r = Sanitize(ReadSample(rawBytes.Slice(off + bps, bps), format.Encoding));
                energyL += l * l;
                energyR += r * r;
                crossProd += l * r;
            }

            float wL = 0.5f, wR = 0.5f;
            if (energyL > 1e-10 && energyR < energyL * 0.005)
            {
                wL = 1.0f;
                wR = 0.0f;
            }
            else if (energyR > 1e-10 && energyL < energyR * 0.005)
            {
                wL = 0.0f;
                wR = 1.0f;
            }
            else if (energyL > 1e-10 && energyR > 1e-10 && crossProd < -0.5 * Math.Sqrt(energyL * energyR))
            {
                wL = 0.5f;
                wR = -0.5f;
            }

            for (int f = 0; f < frameCount; f++)
            {
                int off = f * blockAlign;
                float l = Sanitize(ReadSample(rawBytes.Slice(off, bps), format.Encoding));
                float r = Sanitize(ReadSample(rawBytes.Slice(off + bps, bps), format.Encoding));
                float x = l * wL + r * wR;
                float absX = MathF.Abs(x);
                if (absX > rawMaxAbs) rawMaxAbs = absX;
                dc += (x - dc) * dcAlpha;
                float clamped = Math.Clamp(x - dc, -1f, 1f);
                destMono[f] = clamped;
                sumSquares += clamped * clamped;
            }
        }
        else
        {
            // Multi-channel (>2, e.g. 5.1 / 7.1 surround headsets): sum only active channels (smoothed across packets)
            if (_channelEnergy.Length < channels)
            {
                _channelEnergy = new double[channels];
                _channelEnergySmooth = new double[channels];
                _channelActive = new bool[channels];
            }

            Array.Clear(_channelEnergy, 0, channels);
            int probeStep = Math.Max(1, frameCount / 32);
            int probeCount = 0;
            for (int f = 0; f < frameCount; f += probeStep)
            {
                int off = f * blockAlign;
                for (int ch = 0; ch < channels; ch++)
                {
                    float v = Sanitize(ReadSample(rawBytes.Slice(off + ch * bps, bps), format.Encoding));
                    _channelEnergy[ch] += v * v;
                }
                probeCount++;
            }

            double invProbes = probeCount > 0 ? 1.0 / probeCount : 1.0;
            double maxEnergy = 0;
            for (int ch = 0; ch < channels; ch++)
            {
                double meanSq = _channelEnergy[ch] * invProbes;
                double prev = _channelEnergySmooth[ch];
                double smoothed = meanSq > prev ? (prev * 0.35 + meanSq * 0.65) : (prev * 0.90 + meanSq * 0.10);
                _channelEnergySmooth[ch] = smoothed;
                if (smoothed > maxEnergy)
                    maxEnergy = smoothed;
            }

            int activeChannels = 0;
            double activeThreshold = maxEnergy * 0.01;
            for (int ch = 0; ch < channels; ch++)
            {
                bool active = _channelEnergySmooth[ch] > activeThreshold && _channelEnergySmooth[ch] > 1e-10;
                _channelActive[ch] = active;
                if (active) activeChannels++;
            }

            float invDivisor = activeChannels > 0 ? 1f / activeChannels : 1f / channels;
            bool filterActive = activeChannels > 0;

            for (int f = 0; f < frameCount; f++)
            {
                int off = f * blockAlign;
                float sum = 0f;
                for (int ch = 0; ch < channels; ch++)
                {
                    if (!filterActive || _channelActive[ch])
                        sum += Sanitize(ReadSample(rawBytes.Slice(off + ch * bps, bps), format.Encoding));
                }

                float x = sum * invDivisor;
                float absX = MathF.Abs(x);
                if (absX > rawMaxAbs) rawMaxAbs = absX;
                dc += (x - dc) * dcAlpha;
                float clamped = Math.Clamp(x - dc, -1f, 1f);
                destMono[f] = clamped;
                sumSquares += clamped * clamped;
            }
        }

        _dcEstimate = dc;
        if (rawMaxAbs == 0f && MathF.Abs(dc) < 1e-4f)
        {
            destMono.Clear();
            return 0f;
        }

        return MathF.Sqrt((float)(sumSquares / frameCount));
    }

    private static float Sanitize(float v) => float.IsFinite(v) ? Math.Clamp(v, -1f, 1f) : 0f;

    private static float ReadSample(ReadOnlySpan<byte> bytes, AudioEncodingKind encoding) => encoding switch
    {
        AudioEncodingKind.IeeeFloat32 => BinaryPrimitives.ReadSingleLittleEndian(bytes),
        AudioEncodingKind.Pcm16 => BinaryPrimitives.ReadInt16LittleEndian(bytes) / 32768f,
        AudioEncodingKind.Pcm24 => ReadInt24(bytes) / 8388608f,
        AudioEncodingKind.Pcm32 => BinaryPrimitives.ReadInt32LittleEndian(bytes) / 2147483648f,
        _ => 0f
    };

    private static int ReadInt24(ReadOnlySpan<byte> b)
    {
        int value = b[0] | (b[1] << 8) | (b[2] << 16);
        if ((value & 0x800000) != 0)
            value |= unchecked((int)0xFF000000);
        return value;
    }
}
