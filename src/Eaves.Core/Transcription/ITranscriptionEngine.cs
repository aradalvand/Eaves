using Eaves.Core.Audio;
using Eaves.Core.Models;
using Eaves.Core.Settings;

namespace Eaves.Core.Transcription;

public readonly record struct TranscriptionStepResult(
    string Text,
    bool IsEndpoint,
    bool HasTextChanged,
    float[]? FinalizedAudio16k = null,
    string? NextPartialText = null);

public interface ITranscriptionEngine : IDisposable
{
    bool IsLoaded { get; }
    bool UsesInternalVad { get; }
    bool SupportsStreamingLanguage { get; }
    string ActiveExecutionProvider { get; }
    string? LoadedModelName { get; }
    bool HasNativePunctuationAndCasing { get; }
    double LastDecodeMilliseconds { get; }

    Task LoadModelAsync(
        AsrModelFiles modelFiles,
        int numThreads = 0,
        float endpointTrailingSilenceSeconds = 0.85f,
        CancellationToken cancellationToken = default,
        string? streamingLanguage = null,
        ComputeDevicePreference computeDevice = ComputeDevicePreference.Auto);

    void SetStreamingLanguage(string? languageCode);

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
