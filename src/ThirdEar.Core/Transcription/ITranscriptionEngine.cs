using ThirdEar.Core.Audio;
using ThirdEar.Core.Models;

namespace ThirdEar.Core.Transcription;

public readonly record struct TranscriptionStepResult(
    string Text,
    bool IsEndpoint,
    bool HasTextChanged,
    float[]? FinalizedAudio16k = null);

public interface ITranscriptionEngine : IDisposable
{
    bool IsLoaded { get; }
    bool UsesInternalVad { get; }
    string? LoadedModelName { get; }
    bool HasNativePunctuationAndCasing { get; }
    double LastDecodeMilliseconds { get; }

    Task LoadModelAsync(
        AsrModelFiles modelFiles,
        int numThreads = 0,
        float endpointTrailingSilenceSeconds = 0.85f,
        CancellationToken cancellationToken = default);

    void Unload();

    bool HasBufferedSpeech(AudioSourceKind source);

    TranscriptionStepResult ProcessAudio(
        AudioSourceKind source,
        float[] samples16kMono,
        bool allowLivePreview = true);

    TranscriptionStepResult FeedSilence(AudioSourceKind source, int durationMs = 80);

    string DrainFinalText(AudioSourceKind source);

    void ResetStream(AudioSourceKind source);
}
