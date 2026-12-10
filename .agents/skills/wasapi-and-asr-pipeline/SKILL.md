---
name: wasapi-and-asr-pipeline
description: Deep technical reference for Eaves's NativeAOT [GeneratedComInterface] WASAPI engine, AudioResampler/SpeechGainNormalizer DSP, Sherpa-ONNX 2.0.4 Nemotron/Parakeet ASR tuning, and WeSpeaker voice distinction. Load before touching Audio/, Speakers/, or Transcription/.
---

# WASAPI Capture, Audio DSP & Sherpa-ONNX ASR Pipeline

## 1. Pure NativeAOT WASAPI (`WasapiComInterop.cs`, `WasapiCaptureSource.cs`, `WasapiDeviceProvider.cs`)

NAudio was completely removed because its legacy `[ComImport]` wrappers fail under NativeAOT. Eaves calls Windows CoreAudio directly via `.NET 9` `[GeneratedComInterface]` + `[GeneratedComClass]` + `StrategyBasedComWrappers`:

- **COM Lifetime Pattern:** Every raw `IntPtr` returned by `CoCreateInstance`, `Activate`, `GetService`, `GetDefaultAudioEndpoint`, `GetDevice`, `EnumAudioEndpoints`, `Item`, or `OpenPropertyStore` is wrapped via `WasapiNative.WrapUnique<T>(rawPtr)`:
  1. `Wrappers.GetOrCreateObjectForComInstance(rawPtr, CreateObjectFlags.UniqueInstance)` (`AddRef` → refcount 2)
  2. `finally { Marshal.Release(rawPtr); }` (refcount 1, owned exclusively by the `ComObject`)
  3. On `Dispose()`/`StopCore()`, `WasapiNative.ReleaseCom(obj)` calls `(obj as ComObject)?.FinalRelease()` so OS audio handles close deterministically immediately instead of waiting for GC.
- **Struct ABI Invariants (x64 Windows):**
  - `WaveFormatEx` (`Pack = 1`, 18 bytes) and `WaveFormatExtensible` (`Pack = 1`, 40 bytes) match `mmreg.h`. Always pass the OS-allocated `pMixFormat` pointer directly to `IAudioClient.Initialize` and free with `CoTaskMemFree` in `finally`.
  - `PropVariant` is 24 bytes on x64 (`Vt == 31` is `VT_LPWSTR` at offset 8); always free with `PropVariantClear`.
  - Never alter method ordering on `IMMNotificationClient`, `IMMDeviceEnumerator`, `IMMDeviceCollection`, `IMMDevice`, `IPropertyStore`, `IAudioClient`, or `IAudioCaptureClient` — slots map 1:1 to Windows SDK COM vtables.
- **CRITICAL Loopback vs Microphone Timing Rule:**
  - **System Loopback (`AudioSourceKind.System`):** **NEVER** pass `AUDCLNT_STREAMFLAGS_EVENTCALLBACK` with `AUDCLNT_STREAMFLAGS_LOOPBACK`! Windows returns `S_OK` on `Initialize()` yet **never pulses** the event handle on shared render loopback, causing wait timeouts and massive audio drops. Always request a 200 ms shared buffer and drain via a Windows High-Resolution Waitable Timer (`CREATE_WAITABLE_TIMER_HIGH_RESOLUTION`) at `clamp(actualBufferMs / 4, 4, 8)` ms cadence.
  - **Microphone (`AudioSourceKind.Microphone`):** Use 200 ms shared buffer + `EventCallback` + 15 ms safety timeout (instant hardware wake + zero drops on virtual mics like NVIDIA Broadcast / Voicemeeter / Bluetooth), falling back to HiResTimer if `Initialize` rejects `EventCallback`.
  - **Capture thread:** Calls `WasapiNative.EnsureComInitialized()`, boosts scheduling with `AvSetMmThreadCharacteristicsW("Pro Audio", ...)`, reads zero-copy `ReadOnlySpan<byte>` over `IAudioCaptureClient.GetBuffer`, always calls `ReleaseBuffer` in `finally`, and flushes any trailing partial `< 80 ms` batch on `StopCore()` so final syllables aren't clipped.
  - **Diagnostics:** Start/stop/error lines log to `%LOCALAPPDATA%\Eaves\audio-diag.log` (capped at 128 KB).

---

## 2. Audio DSP & Volume-Independent Speech AGC (`AudioResampler.cs`, `SpeechGainNormalizer.cs`)

- **17-tap Hann-windowed Sinc FIR resampler** converts any native WASAPI mix format (`IeeeFloat32`, `Pcm16`, `Pcm24`, `Pcm32`, mono/stereo/5.1/7.1, 44.1/48/96 kHz) to 16 kHz mono float32 in 80 ms chunks (1,280 samples = 12.5 chunks/sec).
- **Inverted-Phase Stereo Protection:** Detects out-of-phase L/R stereo channels before mono summing so opposing channels don't cancel speech to silence.
- **SpeechGainNormalizer (AGC):** Adaptive noise floor + instantaneous peak-ceiling limiter boosts quiet system/Teams audio up to **+28 dB** into optimal ASR loudness without amplifying background hiss, keeping transcription quality independent of Windows system volume.

---

## 3. Sherpa-ONNX 2.0.4 Streaming ASR (`SherpaStreamingEngine.cs`, `DualTranscriptionCoordinator.cs`)

A **single** loaded ONNX recognizer serves two independent streams (`System` + `Microphone`) to minimize RAM.

### Recommended Default Model: NVIDIA Parakeet Unified EN 0.6B 560ms (`parakeet-unified-en-0.6b-560ms-int8`)
- **NVIDIA Parakeet Unified EN 0.6B (`ModelType = "parakeet_unified"`):** Buffered streaming (5.6 s left context + hop + right context, top real-time English accuracy and punctuation).
  - **560 ms (Recommended Default, 6.52% WER)** & **240 ms (Ultra-Low Latency, 7.35% WER):** With CUDA FP16 weights (`encoder.fp16.onnx` + FP32 decoder/joiner) and `arena_extend_strategy=kNextPowerOfTwo` + `cudnn_conv_algo_search=HEURISTIC` (`ComputeRuntimeHelper`), steady-state RTX 3050 speeds are **`1120 ms` = `0.074` RTF (13.5× RT)**, **`560 ms` = `0.202` RTF (5.0× RT)**, and **`240 ms` = `0.461` RTF (2.2× RT, ~33 ms/hop live)**. Never use `cudnn_conv_algo_search=DEFAULT` (7.5× slower) or `kSameAsRequested` (15%–6× slower on dynamic buffered shapes). `240 ms` pre-warms its 70 dynamic cuDNN shapes (`T=24..584`) on a disposable throwaway stream during async CUDA load so first-word decoding has zero warmup stall. **Do not run 240 ms or 560 ms on CPU-only PCs** (buffered recomputation pushes CPU RTF above 1.9); CPU-only users should switch Mode to `1120 ms` (RTF ~0.58 on i7-14700KF) or use Nemotron EN 560ms.
  - **CRITICAL:** In Sherpa-ONNX 2.0.4, `OnlineRecognizerTransducerNeMoParakeetUnifiedImpl` is auto-detected from ONNX metadata (leave `OnlineModelConfig.ModelType` empty), **requires `greedy_search`** (exits `-1` on `modified_beam_search`), should NOT be pre-warmed with silence (`preWarm = false`), and flushes its final partial hop cleanly when `InputFinished()` is called in `DrainFinalText`.
  - **CUDA FP16 Rule:** Dynamic INT8 (`QUInt8`) encoders bounce to CPU on CUDA (`RTF` worse than CPU). `SherpaStreamingEngine` checks `HasGpuWeights` (`encoder.fp16.onnx`) before selecting `provider="cuda"` and automatically stays on CPU INT8 for models without FP16 GPU weights.

### Low-CPU & Multilingual Streaming Models (Sherpa-ONNX 2.0.4)
- **NVIDIA Nemotron Speech Streaming 0.6B 560ms (`nemotron-speech-0.6b-560ms-int8`):** Best low-CPU cache-aware streaming Transducer (RTF ~0.17 on desktop CPU, ~0.042 on RTX 3050 FP16) with zero preview flip-flopping.
- **NVIDIA Nemotron 3.5 ASR Streaming 0.6B 560ms (`SupportsLanguagePrompt = true`):** Cache-aware multilingual streaming across 32 out-of-the-box locales (RTF ~0.18–0.22 CPU, ~0.057 RTX 3050 FP16). Uses the same Nemotron pipeline (`modified_beam_search` + `BlankPenalty = 0.45f` + `keep_encoder_states = 1` + 240 ms pre-warm) and supports instant live language switching via `OnlineStream.SetOption("language", code)` (`"auto"` or prompt_dictionary code like `"en"`, `"es"`, `"ja-JP"`, `"zh-CN"`).

### Critical Missed-Speech Fixes — DO NOT REGRESS
1. **Sherpa-ONNX 2.0.4** (`org.k2fsa.sherpa.onnx` 2.0.4) — required for `keep_encoder_states` and Nemotron fixes.
2. **240 ms Cold-Start Pre-Warm:** Feeds 240 ms of silence on stream creation/hard reset so Nemotron's cache-aware Conformer frames align before the first spoken word arrives.
3. **`modified_beam_search` + `BlankPenalty = 0.45f`:** Prevents Nemotron from suppressing isolated words surrounded by silence (`<word-1><long-silence><word-2>...`).
4. **Decoder-Only Resets (`keep_encoder_states = 1`):** At utterance endpoints, resets only the RNN-T decoder state while preserving encoder cache — fixes missed words immediately after a finalized line ends.
5. **900 ms Lookahead Hold (`HasBufferedSpeech`):** Keeps feeding silence/tail frames through Nemotron's 560 ms right-context lookahead window before idle-skipping so trailing words are never stranded in the encoder buffer.
6. **Non-Dropping Queue & Flush on Pause / Device Switch:** Audio chunks flush cleanly before resetting transcription state on pause, resume, or default-device hot-swap.
7. **Sentence-Gated Line Breaking & Live Voice ID Harmony:** For streaming models with native punctuation (`HasNativePunctuationAndCasing = true`, e.g., Parakeet Unified, Nemotron EN, Nemotron 3.5, Kroko), break into a new line on a pause only when the previous sentence ended with terminal punctuation (`.`, `?`, `!`, `。`, `？`, `！`), or after full dead-silence end-of-turn (~2.3 s) when the model omits a trailing period. Retrospective periods emitted at the pause boundary split strictly at `CountAlnum(completedRaw) >= PauseAlnumCount` before the next word renders on Line 1 (and `DualTranscriptionCoordinator` preserves post-pause audio for Line 2 so Speaker 2 never loses its opening speech). When System Voice ID is ON, `DualTranscriptionCoordinator` identifies active System partials live (~1.2 s, updating `TranscriptStore` partials via `UpdateEntrySpeaker`), tracks >= 240 ms pause boundaries using post-AGC RMS, and runs a post-pause WeSpeaker turn check (`TrySplitOnlineAtTurnBoundary` using lookahead-compensated `midpoint(pauseStart, pauseEnd) + lookahead`) so different speakers (`S1` → `S2`) cleanly split onto separate badged lines even across short 0.4 s gaps or unpunctuated turns, while the same speaker pausing mid-sentence stays seamlessly on one line with zero jumping.

---

## 4. Speaker Distinction (`SherpaSpeakerIdentifier.cs`) & Models (`ModelManager.cs`)

- **WeSpeaker ResNet34-LM** (25 MB ONNX, auto-downloaded on toggle) embeds System audio segments (both live partials at ~1.2 s and finalized turns) and clusters cosine similarity against `Settings.SpeakerSimilarityThreshold` into `Speaker 1`, `Speaker 2`, ... (`S1`..`S6` palette).
- **ModelManager:** Downloads `.tar.bz2` archives with transient 5xx/429 retry, extracts via `SharpCompress.Compressors.BZip2.BZip2Stream` + built-in `System.Formats.Tar.TarReader` with zip-slip path validation, and supports pointing to any custom local Sherpa-ONNX folder.
