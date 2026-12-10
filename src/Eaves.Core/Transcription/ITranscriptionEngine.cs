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

    /// <summary>
    /// Splits an open online streaming line at the most recent acoustic pause boundary
    /// (used when System Voice ID confirms a speaker change across a pause without terminal punctuation).
    /// </summary>
    bool TrySplitOnlineAtTurnBoundary(
        AudioSourceKind source,
        out string completedText,
        out string remainderText)
    {
        completedText = string.Empty;
        remainderText = string.Empty;
        return false;
    }

    /// <summary>
    /// Releases a latched acoustic pause boundary after Voice ID confirms the same speaker continued.
    /// </summary>
    void ClearPendingTurnBoundary(AudioSourceKind source)
    {
    }

    /// <summary>
    /// Requests that an open line on <paramref name="source"/> seal cleanly so subsequent speech from
    /// <paramref name="source"/> opens on a new line below an interjecting line from the other audio source.
    /// Returns true if the line sealed immediately; returns false if mid-word and deferred to the next word boundary.
    /// </summary>
    bool TrySealOpenLineForInterleaving(AudioSourceKind source, out string sealedText)
    {
        sealedText = string.Empty;
        return false;
    }
}
