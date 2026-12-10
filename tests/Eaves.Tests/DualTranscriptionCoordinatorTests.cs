using Eaves.Core.Audio;
using Eaves.Core.Models;
using Eaves.Core.Settings;
using Eaves.Core.Transcript;
using Eaves.Core.Transcription;
using Xunit;

namespace Eaves.Tests;

public sealed class DualTranscriptionCoordinatorTests
{
    private sealed class FakeCaptureSource(AudioSourceKind kind) : IAudioCaptureSource
    {
        public AudioSourceKind SourceKind { get; } = kind;
        public bool IsCapturing { get; private set; }
        public int StartCount { get; private set; }
        public string? ActiveDeviceName => "Fake Device";

        public event EventHandler<AudioChunkEventArgs>? AudioChunkAvailable;
        public event EventHandler<string>? CaptureError;

        public void Start(string? deviceId = null)
        {
            IsCapturing = true;
            StartCount++;
        }

        public void Stop() => IsCapturing = false;

        public void EmitChunk(float[] samples, float rms = 0.25f) =>
            AudioChunkAvailable?.Invoke(this, new AudioChunkEventArgs(SourceKind, samples, rms, DateTimeOffset.Now));

        public void SimulateDeviceError(string message)
        {
            IsCapturing = false;
            CaptureError?.Invoke(this, message);
        }

        public void Dispose() => Stop();
    }

    private sealed class FakeStreamingEngine(bool usesInternalVad = false, bool deferPreviewUntilEndpoint = false) : ITranscriptionEngine
    {
        private readonly Dictionary<AudioSourceKind, string> _buffers = new()
        {
            [AudioSourceKind.System] = string.Empty,
            [AudioSourceKind.Microphone] = string.Empty
        };

        private readonly Dictionary<AudioSourceKind, int> _silenceCounts = new()
        {
            [AudioSourceKind.System] = 0,
            [AudioSourceKind.Microphone] = 0
        };

        public int FeedSilenceCallCount { get; private set; }
        public int ProcessAudioCallCount { get; private set; }
        public int SimulatedProcessDelayMs { get; init; }

        public bool IsLoaded { get; private set; } = true;
        public bool UsesInternalVad => usesInternalVad;
        public bool SupportsStreamingLanguage => false;
        public string ActiveExecutionProvider => "CPU";
        public string? LoadedModelName => "FakeModel";
        public bool HasNativePunctuationAndCasing => true;
        public double LastDecodeMilliseconds => 1.0;

        public Task LoadModelAsync(AsrModelFiles modelFiles, int numThreads = 0, float endpointTrailingSilenceSeconds = 0.85f, CancellationToken cancellationToken = default, string? streamingLanguage = null, ComputeDevicePreference computeDevice = ComputeDevicePreference.Auto)
        {
            IsLoaded = true;
            return Task.CompletedTask;
        }

        public void SetStreamingLanguage(string? languageCode) { }

        public void Unload() => IsLoaded = false;

        public bool HasBufferedSpeech(AudioSourceKind source) => !string.IsNullOrEmpty(_buffers[source]);

        public TranscriptionStepResult ProcessAudio(AudioSourceKind source, float[] samples16kMono, bool allowLivePreview = true)
        {
            ProcessAudioCallCount++;
            if (SimulatedProcessDelayMs > 0 && samples16kMono.Length > 0 && samples16kMono[0] > 0.5f)
                Thread.Sleep(SimulatedProcessDelayMs);

            // Encode simple signal: first sample > 0.5 => speech token, 0 => silence
            if (samples16kMono.Length > 0 && samples16kMono[0] > 0.5f)
            {
                _silenceCounts[source] = 0;
                string word = source == AudioSourceKind.System ? "system" : "mic";
                _buffers[source] = string.IsNullOrEmpty(_buffers[source]) ? word : $"{_buffers[source]} {word}";
                if (deferPreviewUntilEndpoint)
                    return new TranscriptionStepResult(string.Empty, IsEndpoint: false, HasTextChanged: false);
                return new TranscriptionStepResult(_buffers[source], IsEndpoint: false, HasTextChanged: true);
            }

            _silenceCounts[source]++;
            if (!string.IsNullOrEmpty(_buffers[source]) && _silenceCounts[source] >= 2)
            {
                string final = _buffers[source];
                _buffers[source] = string.Empty;
                _silenceCounts[source] = 0;
                return new TranscriptionStepResult(final, IsEndpoint: true, HasTextChanged: true);
            }

            string visible = deferPreviewUntilEndpoint ? string.Empty : _buffers[source];
            return new TranscriptionStepResult(visible, IsEndpoint: false, HasTextChanged: false);
        }

        public TranscriptionStepResult FeedSilence(AudioSourceKind source, int durationMs = 80)
        {
            FeedSilenceCallCount++;
            return ProcessAudio(source, new float[160], allowLivePreview: false);
        }

        public string DrainFinalText(AudioSourceKind source)
        {
            string text = _buffers[source];
            _buffers[source] = string.Empty;
            return text;
        }

        public void ResetStream(AudioSourceKind source) => _buffers[source] = string.Empty;

        public bool TrySealOpenLineForInterleaving(AudioSourceKind source, out string sealedText)
        {
            if (string.IsNullOrEmpty(_buffers[source]))
            {
                sealedText = string.Empty;
                return false;
            }

            sealedText = _buffers[source];
            _buffers[source] = string.Empty;
            _silenceCounts[source] = 0;
            return true;
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task TranscribesSystemAndMicSimultaneouslyAndFlushesIdleLoopbackViaWatchdog()
    {
        var engine = new FakeStreamingEngine();
        var sysSrc = new FakeCaptureSource(AudioSourceKind.System);
        var micSrc = new FakeCaptureSource(AudioSourceKind.Microphone);
        var store = new TranscriptStore();

        await using var coordinator = new DualTranscriptionCoordinator(engine, sysSrc, micSrc, store);
        coordinator.ConfigureSources(true, null, true, null);

        Assert.True(sysSrc.IsCapturing);
        Assert.True(micSrc.IsCapturing);

        // Emit speech on BOTH System and Mic simultaneously, then go silent (simulating WASAPI loopback stopping)
        sysSrc.EmitChunk([0.9f, 0.9f]);
        micSrc.EmitChunk([0.9f, 0.9f]);
        sysSrc.EmitChunk([0.9f, 0.9f]);

        // Wait for silence watchdog to flush all interleaved partials into finalized entries
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            var finalized = store.GetSnapshot(includePartials: false);
            if (finalized.Count == 3)
                break;
            await Task.Delay(50);
        }

        var entries = store.GetSnapshot(includePartials: false);
        Assert.Equal(3, entries.Count);
        Assert.Equal(AudioSourceKind.System, entries[0].Source);
        Assert.Equal("system", entries[0].Text);
        Assert.Equal(AudioSourceKind.Microphone, entries[1].Source);
        Assert.Equal("mic", entries[1].Text);
        Assert.Equal(AudioSourceKind.System, entries[2].Source);
        Assert.Equal("system", entries[2].Text);
        Assert.All(entries, e => Assert.True(e.IsFinal));
    }

    [Fact]
    public async Task PauseStopsCaptureAndFlushesPendingPartialImmediately()
    {
        var engine = new FakeStreamingEngine();
        var sysSrc = new FakeCaptureSource(AudioSourceKind.System);
        var micSrc = new FakeCaptureSource(AudioSourceKind.Microphone);
        var store = new TranscriptStore();

        await using var coordinator = new DualTranscriptionCoordinator(engine, sysSrc, micSrc, store);
        coordinator.ConfigureSources(true, null, true, null);

        micSrc.EmitChunk([0.9f]);
        await Task.Delay(80);

        coordinator.SetPaused(true);
        Assert.False(sysSrc.IsCapturing);
        Assert.False(micSrc.IsCapturing);

        var finalized = store.GetSnapshot(includePartials: false);
        Assert.Single(finalized);
        Assert.Equal(AudioSourceKind.Microphone, finalized[0].Source);
        Assert.Equal("mic", finalized[0].Text);
    }

    [Fact]
    public async Task WatchdogFlushesShortBufferedVadWordEvenWithoutPriorPreview()
    {
        // Simulate Silero VAD mode where a short reply (< 450ms) produced no preview yet before WASAPI loopback went silent
        var engine = new FakeStreamingEngine(usesInternalVad: true, deferPreviewUntilEndpoint: true);
        var sysSrc = new FakeCaptureSource(AudioSourceKind.System);
        var micSrc = new FakeCaptureSource(AudioSourceKind.Microphone);
        var store = new TranscriptStore();

        await using var coordinator = new DualTranscriptionCoordinator(engine, sysSrc, micSrc, store);
        coordinator.ConfigureSources(true, null, false, null);

        sysSrc.EmitChunk([0.9f, 0.9f]);

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            if (store.GetSnapshot(includePartials: false).Count == 1)
                break;
            await Task.Delay(40);
        }

        var entries = store.GetSnapshot(includePartials: false);
        Assert.Single(entries);
        Assert.Equal("system", entries[0].Text);
        Assert.True(entries[0].IsFinal);
    }

    [Fact]
    public async Task AutoRecoversCaptureSourceAfterDeviceInvalidationError()
    {
        var engine = new FakeStreamingEngine();
        var sysSrc = new FakeCaptureSource(AudioSourceKind.System);
        var micSrc = new FakeCaptureSource(AudioSourceKind.Microphone);
        var store = new TranscriptStore();

        await using var coordinator = new DualTranscriptionCoordinator(engine, sysSrc, micSrc, store);
        coordinator.ConfigureSources(true, null, false, null);
        Assert.Equal(1, sysSrc.StartCount);

        // Simulate Bluetooth A2DP <-> HFP headset switch invalidating WASAPI
        sysSrc.SimulateDeviceError("AUDCLNT_E_DEVICE_INVALIDATED");
        Assert.False(sysSrc.IsCapturing);

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline && !sysSrc.IsCapturing)
            await Task.Delay(50);

        Assert.True(sysSrc.IsCapturing);
        Assert.Equal(2, sysSrc.StartCount);
    }

    [Fact]
    public async Task ResetTranscriptionStateDiscardsInProgressUtteranceSoClearedTextNeverReappears()
    {
        var engine = new FakeStreamingEngine();
        var sysSrc = new FakeCaptureSource(AudioSourceKind.System);
        var micSrc = new FakeCaptureSource(AudioSourceKind.Microphone);
        var store = new TranscriptStore();

        await using var coordinator = new DualTranscriptionCoordinator(engine, sysSrc, micSrc, store);
        coordinator.ConfigureSources(true, null, false, null);

        sysSrc.EmitChunk([0.9f, 0.9f]);
        await Task.Delay(80);
        Assert.Single(store.GetSnapshot(includePartials: true));

        // Simulate user clicking Clear mid-sentence
        coordinator.ResetTranscriptionState();
        store.Clear();

        // Wait past watchdog flush window: cleared words must NOT resurrect!
        await Task.Delay(450);
        Assert.Empty(store.GetSnapshot(includePartials: true));
    }

    [Fact]
    public async Task WatchdogNeverInjectsFakeSilenceWhileSlowAsrDecodesActiveSpeechStream()
    {
        // Simulates a 260 ms Parakeet preview decode while real speech chunks keep arriving every 80 ms.
        // Previously, the watchdog injected fake silence mid-sentence and chopped utterances in half!
        var engine = new FakeStreamingEngine(usesInternalVad: true) { SimulatedProcessDelayMs = 260 };
        var sysSrc = new FakeCaptureSource(AudioSourceKind.System);
        var micSrc = new FakeCaptureSource(AudioSourceKind.Microphone);
        var store = new TranscriptStore();

        await using var coordinator = new DualTranscriptionCoordinator(engine, sysSrc, micSrc, store);
        coordinator.ConfigureSources(true, null, false, null);

        // Emit 5 consecutive active speech chunks spaced 80 ms apart (400 ms continuous speech)
        for (int i = 0; i < 5; i++)
        {
            sysSrc.EmitChunk([0.9f, 0.9f]);
            await Task.Delay(80);
        }

        // During active arrivals + queued backlog, FeedSilence must NEVER have fired!
        Assert.Equal(0, engine.FeedSilenceCallCount);

        // Wait for all 5 chunks to decode AND watchdog to cleanly finalize them as ONE intact utterance
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && store.GetSnapshot(includePartials: false).Count < 1)
            await Task.Delay(50);

        var finalized = store.GetSnapshot(includePartials: false);
        Assert.Single(finalized);
        Assert.Equal("system system system system system", finalized[0].Text);
        Assert.True(engine.FeedSilenceCallCount >= 2);
    }

    [Fact]
    public async Task PreRollReplayForwardsNonEndpointPartialUpdatesWithoutMaskingNextChunk()
    {
        var engine = new FakeStreamingEngine();
        var sysSrc = new FakeCaptureSource(AudioSourceKind.System);
        var micSrc = new FakeCaptureSource(AudioSourceKind.Microphone);
        var store = new TranscriptStore();

        await using var coordinator = new DualTranscriptionCoordinator(engine, sysSrc, micSrc, store);
        coordinator.ConfigureSources(true, null, false, null);

        // Push 45 pure silent chunks to enter idle-silence skip (> 40 chunks)
        var silent = new float[1280];
        for (int i = 0; i < 45; i++)
            sysSrc.EmitChunk(silent, rms: 0f);

        // Inject a voiced chunk into pre-roll with low reported pre-AGC rms=0 (simulating edge chunk in preRoll)
        // followed by a triggering chunk whose own content is silent -> preRollReplay produces non-endpoint "system"!
        var preRollVoiced = new float[1280];
        preRollVoiced[0] = 0.9f;
        // Wait until the 45 silent chunks are consumed so _consecutiveSilentChunks > 40
        await Task.Delay(120);

        // Wake from idle skip with voiced audio: must immediately produce a visible partial (never masked!)
        sysSrc.EmitChunk(preRollVoiced, rms: 0.2f);
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline && store.GetSnapshot(includePartials: true).Count == 0)
            await Task.Delay(30);

        var snap = store.GetSnapshot(includePartials: true);
        Assert.Single(snap);
        Assert.Equal("system", snap[0].Text);
    }

    [Fact]
    public async Task PauseDrainsAlreadyQueuedChunksBeforeFlushingSoTrailingSpeechIsNeverLost()
    {
        var engine = new FakeStreamingEngine { SimulatedProcessDelayMs = 40 };
        var sysSrc = new FakeCaptureSource(AudioSourceKind.System);
        var micSrc = new FakeCaptureSource(AudioSourceKind.Microphone);
        var store = new TranscriptStore();

        await using var coordinator = new DualTranscriptionCoordinator(engine, sysSrc, micSrc, store);
        coordinator.ConfigureSources(true, null, false, null);

        // Queue 3 chunks back-to-back and immediately Pause before worker finishes decoding all 3
        sysSrc.EmitChunk([0.9f, 0.9f]);
        sysSrc.EmitChunk([0.9f, 0.9f]);
        sysSrc.EmitChunk([0.9f, 0.9f]);

        coordinator.SetPaused(true);

        var finalized = store.GetSnapshot(includePartials: false);
        Assert.Single(finalized);
        Assert.Equal("system system system", finalized[0].Text);
    }

    [Fact]
    public async Task AdaptiveMicIdleGatingSkipsSteadyRoomNoiseAndWakesImmediatelyOnQuietSpeech()
    {
        var engine = new FakeStreamingEngine();
        var sysSrc = new FakeCaptureSource(AudioSourceKind.System);
        var micSrc = new FakeCaptureSource(AudioSourceKind.Microphone);
        var store = new TranscriptStore();

        await using var coordinator = new DualTranscriptionCoordinator(engine, sysSrc, micSrc, store);
        coordinator.ConfigureSources(false, null, true, null);

        // Steady condenser-mic room hum (~0.003 RMS = -50 dBFS, far above the old 0.00035 fixed threshold).
        // Simulate steady sine/hum (crest factor ~1.0) even with post-AGC amplification in Samples16kMono.
        var roomHum = new float[1280];
        for (int i = 0; i < roomHum.Length; i++)
            roomHum[i] = (i % 2 == 0 ? 1f : -1f) * 0.015f; // post-AGC 5x boosted

        for (int i = 0; i < 80; i++)
            micSrc.EmitChunk(roomHum, rms: 0.003f);

        await Task.Delay(250);
        int callsDuringRoomHum = engine.ProcessAudioCallCount;
        // Must adapt onto steady room hum and stop burning GPU/CPU well before 80 chunks!
        Assert.True(callsDuringRoomHum < 65, $"Expected adaptive mic idle-gating to skip room hum, got {callsDuringRoomHum}/80 calls");
        Assert.True(coordinator.IsMicIdleGated);

        // Now send 25 more hum chunks — call count must stay completely frozen at 0 additional calls!
        for (int i = 0; i < 25; i++)
            micSrc.EmitChunk(roomHum, rms: 0.003f);
        await Task.Delay(120);
        Assert.Equal(callsDuringRoomHum, engine.ProcessAudioCallCount);
        Assert.True(coordinator.IsMicIdleGated);

        // Soft spoken word (0.012 RMS, just 4x above room hum) must wake immediately with pre-roll!
        var quietSpeech = new float[1280];
        Array.Fill(quietSpeech, 0.9f);
        micSrc.EmitChunk(quietSpeech, rms: 0.012f);

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline && store.GetSnapshot(includePartials: true).Count == 0)
            await Task.Delay(25);

        var snap = store.GetSnapshot(includePartials: true);
        Assert.Single(snap);
        Assert.Equal("mic", snap[0].Text);
        Assert.False(coordinator.IsMicIdleGated);
    }

    [Fact]
    public async Task AdaptiveMicIdleGatingNeverSkipsQuietSystemAudio()
    {
        var engine = new FakeStreamingEngine();
        var sysSrc = new FakeCaptureSource(AudioSourceKind.System);
        var micSrc = new FakeCaptureSource(AudioSourceKind.Microphone);
        var store = new TranscriptStore();

        await using var coordinator = new DualTranscriptionCoordinator(engine, sysSrc, micSrc, store);
        coordinator.ConfigureSources(true, null, false, null);

        // Very quiet 1-2% Windows volume System audio (0.0005 RMS) must NEVER be idle-skipped
        var quietSys = new float[1280];
        Array.Fill(quietSys, 0.0005f);
        for (int i = 0; i < 60; i++)
            sysSrc.EmitChunk(quietSys, rms: 0.0005f);

        await Task.Delay(200);
        Assert.Equal(60, engine.ProcessAudioCallCount);
    }

    private sealed class FakeNeuralMicGate : IMicVoiceGate
    {
        public bool IsNeuralVadActive => true;
        public bool NextContainsSpeech { get; set; }
        public float ConfiguredSensitivity { get; private set; }
        public void Configure(string? sileroVadPath, float sensitivity) => ConfiguredSensitivity = sensitivity;
        public bool ContainsSpeech(float[] samples16kMono, out bool usedNeuralVad)
        {
            usedNeuralVad = true;
            return NextContainsSpeech;
        }
        public void Reset() { }
        public void Dispose() { }
    }

    [Fact]
    public async Task NeuralMicVoiceGateIgnoresLoudKeystrokesAndWakesImmediatelyOnSpeech()
    {
        var engine = new FakeStreamingEngine();
        var sysSrc = new FakeCaptureSource(AudioSourceKind.System);
        var micSrc = new FakeCaptureSource(AudioSourceKind.Microphone);
        var store = new TranscriptStore();
        var neuralGate = new FakeNeuralMicGate { NextContainsSpeech = false };

        await using var coordinator = new DualTranscriptionCoordinator(engine, sysSrc, micSrc, store, micVoiceGate: neuralGate);
        coordinator.ConfigureMicVoiceGate("silero_vad.onnx", 0.60f);
        coordinator.ConfigureSources(false, null, true, null);

        // Loud mechanical keyboard typing (0.08 RMS — far louder than quiet speech), but neural VAD classifies non-speech!
        var keystrokes = new float[1280];
        Array.Fill(keystrokes, 0.08f);
        for (int i = 0; i < 30; i++)
            micSrc.EmitChunk(keystrokes, rms: 0.08f);

        await Task.Delay(180);
        Assert.True(coordinator.IsMicIdleGated);
        int callsBeforeMoreTyping = engine.ProcessAudioCallCount;

        // Continuing to type must keep mic idle-gated with 0 extra ASR decodes
        for (int i = 0; i < 20; i++)
            micSrc.EmitChunk(keystrokes, rms: 0.08f);
        await Task.Delay(120);
        Assert.Equal(callsBeforeMoreTyping, engine.ProcessAudioCallCount);
        Assert.True(coordinator.IsMicIdleGated);

        // Human voice arrives -> neural VAD returns true -> wakes immediately with pre-roll!
        neuralGate.NextContainsSpeech = true;
        var voice = new float[1280];
        Array.Fill(voice, 0.9f);
        micSrc.EmitChunk(voice, rms: 0.04f);

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline && store.GetSnapshot(includePartials: true).Count == 0)
            await Task.Delay(25);

        Assert.False(coordinator.IsMicIdleGated);
        Assert.Single(store.GetSnapshot(includePartials: true));
        Assert.Equal("mic", store.GetSnapshot(includePartials: true)[0].Text);
    }

    [Fact]
    public async Task MicIdleGateSensitivityZeroDisablesMicIdleGatingCompletely()
    {
        var engine = new FakeStreamingEngine();
        var sysSrc = new FakeCaptureSource(AudioSourceKind.System);
        var micSrc = new FakeCaptureSource(AudioSourceKind.Microphone);
        var store = new TranscriptStore();

        await using var coordinator = new DualTranscriptionCoordinator(engine, sysSrc, micSrc, store);
        coordinator.MicIdleGateSensitivity = 0f;
        coordinator.ConfigureSources(false, null, true, null);

        var silent = new float[1280];
        for (int i = 0; i < 40; i++)
            micSrc.EmitChunk(silent, rms: 0f);

        await Task.Delay(180);
        Assert.False(coordinator.IsMicIdleGated);
        Assert.Equal(40, engine.ProcessAudioCallCount);
    }

    [Fact]
    public async Task CrossSourceInterleavingSealsOpenSystemLineSoSubsequentSystemSpeechStartsBelowMic()
    {
        var engine = new FakeStreamingEngine();
        var sysSrc = new FakeCaptureSource(AudioSourceKind.System);
        var micSrc = new FakeCaptureSource(AudioSourceKind.Microphone);
        var store = new TranscriptStore();

        await using var coordinator = new DualTranscriptionCoordinator(engine, sysSrc, micSrc, store);
        coordinator.ConfigureSources(true, null, true, null);

        var voiced = new float[1280];
        Array.Fill(voiced, 0.9f);
        var silent = new float[1280];

        // 1. SYS speaks an open line (no endpoint yet)
        sysSrc.EmitChunk(voiced, rms: 0.2f);
        sysSrc.EmitChunk(voiced, rms: 0.2f);

        // 2. MIC interjects ("Right.") and finishes
        micSrc.EmitChunk(voiced, rms: 0.2f);
        micSrc.EmitChunk(silent, rms: 0f);
        micSrc.EmitChunk(silent, rms: 0f);

        // 3. SYS continues speaking AFTER MIC's interjection -> must start a NEW line BELOW MIC!
        sysSrc.EmitChunk(voiced, rms: 0.2f);
        sysSrc.EmitChunk(silent, rms: 0f);
        sysSrc.EmitChunk(silent, rms: 0f);

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline && store.GetSnapshot(includePartials: false).Count < 3)
            await Task.Delay(25);

        var lines = store.GetSnapshot(includePartials: true);
        Assert.Equal(3, lines.Count);
        Assert.Equal(AudioSourceKind.System, lines[0].Source);
        Assert.Equal("system system", lines[0].Text);
        Assert.Equal(AudioSourceKind.Microphone, lines[1].Source);
        Assert.Equal("mic", lines[1].Text);
        Assert.Equal(AudioSourceKind.System, lines[2].Source);
        Assert.Equal("system", lines[2].Text);
    }
}
