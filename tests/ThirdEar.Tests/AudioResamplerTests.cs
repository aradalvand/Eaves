using System.Buffers.Binary;
using ThirdEar.Core.Audio;
using Xunit;

namespace ThirdEar.Tests;

public sealed class AudioResamplerTests
{
    [Fact]
    public void Downsamples48kStereoFloat32To16kMonoWithExpectedLengthAndRms()
    {
        var resampler = new AudioResampler();
        var format = new AudioSampleFormat(48000, 2, AudioEncodingKind.IeeeFloat32);

        // 1 second of 440 Hz sine wave at amplitude 0.5 in both stereo channels
        int frames = 48000;
        var bytes = new byte[frames * format.BlockAlign];
        for (int i = 0; i < frames; i++)
        {
            float sample = 0.5f * MathF.Sin(2f * MathF.PI * 440f * i / 48000f);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 8, 4), sample);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 8 + 4, 4), sample);
        }

        var result = resampler.Process(bytes, format);

        Assert.InRange(result.Samples.Length, 15998, 16002);
        // RawRmsLevel reports pre-AGC RMS of 0.5 * sin(x) ≈ 0.35355
        Assert.InRange(result.RawRmsLevel, 0.34f, 0.36f);
    }

    [Fact]
    public void SpeechAutoGainLiftsQuiet5PercentVolumeAudioWhileLeavingSilenceUntouched()
    {
        var resampler = new AudioResampler { EnableAutoGain = true };
        var format = new AudioSampleFormat(48000, 2, AudioEncodingKind.IeeeFloat32);

        // Simulate 5% system volume Teams audio (~0.015 amplitude) fed in 80 ms chunks
        int chunkFrames = 3840; // 80 ms at 48 kHz
        float lastOutRms = 0f;
        for (int c = 0; c < 10; c++)
        {
            var bytes = new byte[chunkFrames * format.BlockAlign];
            for (int i = 0; i < chunkFrames; i++)
            {
                float s = 0.015f * MathF.Sin(2f * MathF.PI * 440f * (c * chunkFrames + i) / 48000f);
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 8, 4), s);
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 8 + 4, 4), s);
            }

            var res = resampler.Process(bytes, format);
            double sumSq = 0;
            foreach (float x in res.Samples) sumSq += x * x;
            lastOutRms = MathF.Sqrt((float)(sumSq / res.Samples.Length));
        }

        // AGC should boost ~0.0106 raw RMS up close to target ~0.16 RMS (>10x lift)
        Assert.InRange(lastOutRms, 0.11f, 0.22f);

        // Pure silence stays silent after the 8-tap FIR impulse ringdown tail (no hiss boost)
        var silentBytes = new byte[chunkFrames * format.BlockAlign];
        var silentRes = resampler.Process(silentBytes, format);
        Assert.Equal(0f, silentRes.RawRmsLevel);
        Assert.All(silentRes.Samples.Skip(8), x => Assert.InRange(x, -0.001f, 0.001f));
    }

    [Fact]
    public void SmartDownmixPreservesVoiceEnergyOn71SurroundHeadset()
    {
        var resampler = new AudioResampler { EnableAutoGain = false };
        var format = new AudioSampleFormat(16000, 8, AudioEncodingKind.IeeeFloat32);

        // Only Front-Left (ch0) and Front-Right (ch1) carry speech at 0.4; 6 surround channels are silent
        int frames = 1600;
        var bytes = new byte[frames * format.BlockAlign];
        for (int i = 0; i < frames; i++)
        {
            float s = 0.4f * MathF.Sin(2f * MathF.PI * 500f * i / 16000f);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 32, 4), s);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 32 + 4, 4), s);
        }

        var res = resampler.Process(bytes, format);
        // Should preserve ~0.283 RMS (not divided by 8 -> 0.07 RMS!)
        Assert.InRange(res.RawRmsLevel, 0.25f, 0.31f);
    }

    [Fact]
    public void PreservesContinuousPhaseAcross44100Pcm16Chunks()
    {
        var resampler = new AudioResampler();
        var format = new AudioSampleFormat(44100, 2, AudioEncodingKind.Pcm16);

        int totalFrames = 44100; // 1.0 second
        int chunkFrames = 1470;  // 30 chunks of ~33.3 ms
        int totalOut = 0;

        for (int c = 0; c < totalFrames / chunkFrames; c++)
        {
            var bytes = new byte[chunkFrames * format.BlockAlign];
            for (int i = 0; i < chunkFrames; i++)
            {
                short val = (short)(16384 * MathF.Sin(2f * MathF.PI * 300f * (c * chunkFrames + i) / 44100f));
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 4, 2), val);
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 4 + 2, 2), val);
            }

            totalOut += resampler.Process(bytes, format).Samples.Length;
        }

        // Total samples after 1 second of chunked 44.1k -> 16k should be ~16000 with zero drift
        Assert.InRange(totalOut, 15995, 16005);
    }

    [Fact]
    public void DecodesPcm24AndPcm32Accurately()
    {
        var resampler = new AudioResampler { EnableAutoGain = false };

        // PCM24: +0.5 => 4194304 = 0x400000 (LE: 0x00, 0x00, 0x40), -0.5 => -4194304 = 0xC00000 (LE: 0x00, 0x00, 0xC0)
        byte[] pcm24 = [0x00, 0x00, 0x40, 0x00, 0x00, 0xC0];
        var res24 = resampler.Process(pcm24, new AudioSampleFormat(16000, 1, AudioEncodingKind.Pcm24));
        Assert.Equal(2, res24.Samples.Length);
        Assert.InRange(res24.Samples[0], 0.499f, 0.501f);
        Assert.InRange(res24.Samples[1], -0.501f, -0.499f);

        // PCM32: +0.25
        resampler.Reset();
        byte[] pcm32 = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(pcm32, int.MaxValue / 4);
        var res32 = resampler.Process(pcm32, new AudioSampleFormat(16000, 1, AudioEncodingKind.Pcm32));
        Assert.Single(res32.Samples);
        Assert.InRange(res32.Samples[0], 0.249f, 0.251f);
    }

    [Fact]
    public void RemovesUsbMicDcBiasSanitizesNaNAndPreservesSingleSideStereoXlr()
    {
        var resampler = new AudioResampler { EnableAutoGain = false };

        // 1. Constant +0.06 DC bias on 16k mono should settle to ~0 RMS within 0.5s
        var monoFmt = new AudioSampleFormat(16000, 1, AudioEncodingKind.IeeeFloat32);
        var dcBytes = new byte[1600 * 4]; // 100 ms chunks
        for (int i = 0; i < 1600; i++)
            BinaryPrimitives.WriteSingleLittleEndian(dcBytes.AsSpan(i * 4, 4), 0.06f);

        float finalDcRms = 1f;
        for (int c = 0; c < 6; c++)
            finalDcRms = resampler.Process(dcBytes, monoFmt).RawRmsLevel;

        Assert.True(finalDcRms < 0.001f, $"DC blocker should eliminate USB mic DC offset, got RMS={finalDcRms:F5}");

        // 2. Single-side mono XLR mic on Left channel of 2-ch stereo USB interface should NOT lose -6 dB
        resampler.Reset();
        var stereoFmt = new AudioSampleFormat(16000, 2, AudioEncodingKind.IeeeFloat32);
        var xlrBytes = new byte[1600 * 8];
        for (int i = 0; i < 1600; i++)
        {
            float s = 0.4f * MathF.Sin(2f * MathF.PI * 400f * i / 16000f);
            BinaryPrimitives.WriteSingleLittleEndian(xlrBytes.AsSpan(i * 8, 4), s);
            BinaryPrimitives.WriteSingleLittleEndian(xlrBytes.AsSpan(i * 8 + 4, 4), 0f);
        }
        var xlrRes = resampler.Process(xlrBytes, stereoFmt);
        Assert.InRange(xlrRes.RawRmsLevel, 0.25f, 0.31f);

        // 3. NaN/Infinity samples from glitchy drivers must never poison output
        resampler.Reset();
        var badBytes = new byte[4 * 4];
        BinaryPrimitives.WriteSingleLittleEndian(badBytes.AsSpan(0, 4), float.NaN);
        BinaryPrimitives.WriteSingleLittleEndian(badBytes.AsSpan(4, 4), float.PositiveInfinity);
        BinaryPrimitives.WriteSingleLittleEndian(badBytes.AsSpan(8, 4), float.NegativeInfinity);
        BinaryPrimitives.WriteSingleLittleEndian(badBytes.AsSpan(12, 4), 0.25f);
        var cleanRes = resampler.Process(badBytes, monoFmt);
        Assert.All(cleanRes.Samples, s => Assert.True(float.IsFinite(s)));
    }

    [Fact]
    public void ProcessSilenceIntoClearsFilterTailAndRelaxesAgcSmoothly()
    {
        var resampler = new AudioResampler { EnableAutoGain = true };
        var fmt = new AudioSampleFormat(48000, 2, AudioEncodingKind.IeeeFloat32);
        int frames = 3840; // 80 ms @ 48 kHz
        var quiet = new byte[frames * fmt.BlockAlign];
        for (int i = 0; i < frames; i++)
        {
            float s = 0.015f * MathF.Sin(2f * MathF.PI * 440f * i / 48000f);
            BinaryPrimitives.WriteSingleLittleEndian(quiet.AsSpan(i * 8, 4), s);
            BinaryPrimitives.WriteSingleLittleEndian(quiet.AsSpan(i * 8 + 4, 4), s);
        }
        resampler.Process(quiet, fmt);

        var dest = new float[2048];
        int written = resampler.ProcessSilenceInto(frames, 48000, dest);
        Assert.Equal(1280, written);
        Assert.All(dest[..written], s => Assert.Equal(0f, s));
    }

    [Fact]
    public void SystemLoopbackAgcLiftsUltraQuiet2PercentVolumeAndHoldsAcrossSyllableDip()
    {
        var resampler = new AudioResampler(AudioSourceKind.System) { EnableAutoGain = true };
        var fmt = new AudioSampleFormat(48000, 2, AudioEncodingKind.IeeeFloat32);
        int chunkFrames = 3840; // 80 ms @ 48 kHz

        // Simulate 2% Windows volume (~0.004 amplitude -> ~0.0028 RMS)
        float lastOutRms = 0f;
        for (int c = 0; c < 12; c++)
        {
            var bytes = new byte[chunkFrames * fmt.BlockAlign];
            for (int i = 0; i < chunkFrames; i++)
            {
                float s = 0.004f * MathF.Sin(2f * MathF.PI * 440f * (c * chunkFrames + i) / 48000f);
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 8, 4), s);
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 8 + 4, 4), s);
            }

            var res = resampler.Process(bytes, fmt);
            double sumSq = 0;
            foreach (float x in res.Samples) sumSq += x * x;
            lastOutRms = MathF.Sqrt((float)(sumSq / res.Samples.Length));
        }

        // System loopback AGC (+33.6 dB ceiling) should lift 2% audio cleanly into optimal ASR loudness
        Assert.InRange(lastOutRms, 0.10f, 0.22f);

        // Brief 80 ms silence dip (< 250 ms hold) followed by quiet syllable should NOT droop gain
        var dip = new byte[chunkFrames * fmt.BlockAlign];
        resampler.Process(dip, fmt);

        var resume = new byte[chunkFrames * fmt.BlockAlign];
        for (int i = 0; i < chunkFrames; i++)
        {
            float s = 0.004f * MathF.Sin(2f * MathF.PI * 440f * i / 48000f);
            BinaryPrimitives.WriteSingleLittleEndian(resume.AsSpan(i * 8, 4), s);
            BinaryPrimitives.WriteSingleLittleEndian(resume.AsSpan(i * 8 + 4, 4), s);
        }
        var resumed = resampler.Process(resume, fmt);
        double resSq = 0;
        foreach (float x in resumed.Samples) resSq += x * x;
        float resumedRms = MathF.Sqrt((float)(resSq / resumed.Samples.Length));
        Assert.InRange(resumedRms, 0.10f, 0.22f);
    }

    [Fact]
    public void Upsamples8kHzBluetoothHfpMonoTo16kHzWithoutDrift()
    {
        var resampler = new AudioResampler(AudioSourceKind.Microphone) { EnableAutoGain = false };
        var fmt = new AudioSampleFormat(8000, 1, AudioEncodingKind.Pcm16);
        int chunkFrames = 400; // 50 ms at 8 kHz -> should emit ~800 samples at 16 kHz
        int totalOut = 0;

        for (int c = 0; c < 20; c++) // 1.0 second total
        {
            var bytes = new byte[chunkFrames * fmt.BlockAlign];
            for (int i = 0; i < chunkFrames; i++)
            {
                short val = (short)(12000 * MathF.Sin(2f * MathF.PI * 500f * (c * chunkFrames + i) / 8000f));
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2, 2), val);
            }
            totalOut += resampler.Process(bytes, fmt).Samples.Length;
        }

        Assert.InRange(totalOut, 15995, 16005);
    }

    [Fact]
    public void SpeechAgcPrevents10msPacketOverdriveClippingAfterSteadyBackgroundHum()
    {
        var resampler = new AudioResampler(AudioSourceKind.System) { EnableAutoGain = true };
        var fmt = new AudioSampleFormat(48000, 2, AudioEncodingKind.IeeeFloat32);
        int packetFrames = 480; // Real Windows 10 ms WASAPI packet at 48 kHz
        var rng = new Random(42);

        // 1. Feed 2.0 s of steady -55 dBFS (~0.0018 RMS) remote Teams hum in 10 ms packets
        float humAmp = 0.0018f * MathF.Sqrt(3f);
        float finalHumOutRms = 0f;
        for (int p = 0; p < 200; p++)
        {
            var bytes = new byte[packetFrames * fmt.BlockAlign];
            for (int i = 0; i < packetFrames; i++)
            {
                float h = (float)(rng.NextDouble() * 2 - 1) * humAmp;
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 8, 4), h);
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 8 + 4, 4), h);
            }

            var res = resampler.Process(bytes, fmt);
            double sq = 0;
            foreach (float x in res.Samples) sq += x * x;
            finalHumOutRms = MathF.Sqrt((float)(sq / Math.Max(1, res.Samples.Length)));
        }

        // Adaptive ambient noise floor must stop steady -55 dBFS hum from blowing up into loud hiss
        Assert.True(finalHumOutRms < 0.025f, $"Steady -55 dBFS hum should not be boosted into loud hiss, got RMS={finalHumOutRms:F4}");

        // 2. Immediately follow with loud -14 dBFS speech onset (0.55 peak) in 10 ms packets
        int clippedFirst200ms = 0;
        for (int p = 0; p < 20; p++)
        {
            var bytes = new byte[packetFrames * fmt.BlockAlign];
            for (int i = 0; i < packetFrames; i++)
            {
                float s = 0.55f * MathF.Sin(2f * MathF.PI * 350f * (p * packetFrames + i) / 48000f);
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 8, 4), s);
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 8 + 4, 4), s);
            }

            var res = resampler.Process(bytes, fmt);
            foreach (float x in res.Samples)
            {
                if (MathF.Abs(x) > 0.92f)
                    clippedFirst200ms++;
            }
        }

        // Instantaneous peak ceiling must prevent 10 ms packet overdrive square-wave clipping
        Assert.Equal(0, clippedFirst200ms);
    }

    [Fact]
    public void InvertedPhaseStereoDownmixPreservesSignalInsteadOfCancellingToSilence()
    {
        var resampler = new AudioResampler(AudioSourceKind.System) { EnableAutoGain = false };
        var fmt = new AudioSampleFormat(16000, 2, AudioEncodingKind.IeeeFloat32);
        int frames = 1600;
        var bytes = new byte[frames * fmt.BlockAlign];

        for (int i = 0; i < frames; i++)
        {
            float s = 0.4f * MathF.Sin(2f * MathF.PI * 440f * i / 16000f);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 8, 4), s);
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 8 + 4, 4), -s); // Inverted R channel
        }

        var res = resampler.Process(bytes, fmt);
        // Should preserve ~0.283 RMS instead of cancelling L + (-L) to 0.0
        Assert.InRange(res.RawRmsLevel, 0.25f, 0.31f);
    }
}
