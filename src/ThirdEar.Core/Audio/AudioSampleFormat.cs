namespace ThirdEar.Core.Audio;

public enum AudioEncodingKind
{
    IeeeFloat32,
    Pcm16,
    Pcm24,
    Pcm32
}

public readonly record struct AudioSampleFormat(
    int SampleRate,
    int Channels,
    AudioEncodingKind Encoding)
{
    public int BytesPerSample => Encoding switch
    {
        AudioEncodingKind.Pcm16 => 2,
        AudioEncodingKind.Pcm24 => 3,
        AudioEncodingKind.Pcm32 => 4,
        AudioEncodingKind.IeeeFloat32 => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(Encoding), Encoding, null)
    };

    public int BlockAlign => BytesPerSample * Channels;
}
