# Eaves

> **Your third ear.**

**Eaves** is a tiny, ultra-fast Windows 11 live captioning application built with **NativeAOT WinUI 3** (`Microsoft.WindowsAppSDK.WinUI` 2.7.2), **C#**, pure **`[GeneratedComInterface]` WASAPI**, and **Sherpa-ONNX 2.0.4** — launching in **< 200 ms** with zero `.NET` runtime DLLs required.

Think of it as Windows Live Captions with two major upgrades:
1. **Dual real-time transcription** — listens to **both** your Windows output audio (WASAPI Loopback) **and** your Microphone input stream simultaneously, tagging each caption (`SYS` / `S1` / `S2` / `YOU`) with independent live level meters.
2. **Instant incremental copy & shortcuts** — system-wide Windows global hotkeys, incremental resume-from-last-copy with an inline bookmark ribbon, clutter-free Auto-Copy mode, and 1-click copy on any line.

---

## Key Features

- **Pure NativeAOT WinUI 3 (~150–200 ms Startup)**
  - Compiled directly to x64 native machine code (`<PublishAot>true</PublishAot>`): no `coreclr.dll`, no JIT warmup, compiled `{x:Bind}` bindings, source-generated JSON settings, and native Windows 11 **Desktop Acrylic / Mica** backdrops with Dark, Light, and System themes.
  - Native Windows 11 title bar (Minimize / Maximize / Close + Snap Layouts) paired with a compact controls toolbar, full-window dragging (including drag-safe caption rows), Compact / Expanded modes, Always-on-Top pin, customizable font size & opacity, and system tray icon.
- **100% Local, Low-Latency Streaming ASR (`Sherpa-ONNX` 2.0.4)**
  - Shares a **single** loaded ONNX model across two independent streaming sessions (`System` + `Microphone`) for minimal RAM usage.
  - Optional **NVIDIA CUDA GPU Acceleration** (`Settings → Audio & Speed → Compute device`): automatically uses FP16 Tensor Core weights (`~1.4 GB` VRAM, ~0% CPU, 10–24× real time) via Sherpa-ONNX 2.0.4 CUDA 12 + cuDNN 9 with seamless fallback to CPU INT8 when GPU weights or VRAM aren't available.
  - Built-in 1-click **Model Manager** with curated local models (all run 100% locally on CPU or NVIDIA CUDA GPU, no Python required):
    - **NVIDIA Parakeet Unified 0.6B (FP16 GPU / INT8 CPU, 128-mel)** *(Recommended Default · `240 ms GPU`, `560 ms CUDA GPU`, `1120 ms Streaming`, or `Offline VAD 5.91% WER`)* — top real-time English accuracy and punctuation with 5.6 s buffered context.
    - **NVIDIA Nemotron Speech Streaming 0.6B (INT8 / FP16, 128-mel)** *(Best Low-CPU · `80 / 160 / 560 / 1120 ms` chunk selector)* — true cache-aware streaming with native punctuation, `modified_beam_search`, blank-penalty tuning, 240 ms cold-start pre-warm, and decoder-only resets (`keep_encoder_states=1`) for zero missed words across turn boundaries.
    - **NVIDIA Nemotron 3.5 ASR Streaming 0.6B (INT8 / FP16, 128-mel)** *(453 MB · `80 / 160 / 320 / 560 / 1120 ms` chunk selector + inline language selector)* — true cache-aware multilingual streaming across **32 languages** with automatic language detection or instant live language pinning.
    - **NVIDIA Parakeet TDT 0.6B v2 INT8** *(482 MB + 630 KB Silero VAD)* — high-accuracy English offline-chunked ASR with rolling previews.
    - **NVIDIA Parakeet TDT 0.6B v3 INT8** *(487 MB + Silero VAD)* — multilingual (25 European languages) with native punctuation.
    - **Moonshine Base EN INT8** *(251 MB + Silero VAD)* & **Whisper Distil-Small EN** *(454 MB + Silero VAD)* — compact & noise-resilient bidirectional models.
    - **NeMo FastConformer 80ms** *(99 MB)* & **Kroko Zipformer EN** *(57 MB)* — ultra-lightweight sub-second streaming for low-spec PCs.
    - Plus support for pointing to any **custom local Sherpa-ONNX model directory**.
- **Volume-Independent, Zero-Drop Dual WASAPI Pipeline (`[GeneratedComInterface]`)**
  - Direct Win32 CoreAudio COM wrapper (`IMMDeviceEnumerator`, `IMMDevice`, `IAudioClient`, `IAudioCaptureClient`, `IMMNotificationClient`) with zero external audio libraries:
    - **System Loopback:** 200 ms shared ring buffer drained via a Windows High-Resolution Waitable Timer at 4–8 ms cadence (avoiding Windows' unpulsed loopback EventCallback bug).
    - **Microphone:** 200 ms shared buffer with EventCallback + 15 ms safety timeout and MMCSS `"Pro Audio"` thread scheduling.
  - **Polyphase Sinc FIR 16 kHz resampler + inverted-phase-safe downmix + Speech AGC** boosts quiet system/Teams audio up to +28 dB into optimal ASR loudness without amplifying silence, making transcription independent of Windows/Teams volume.
  - Supports **Default Output**, **Default Communications Output (Teams / Calls)**, and automatic hot-swap on headset/device changes.
- **Incremental Copy + Inline Copy-Bookmark Ribbon**
  - Every `Copy` click (`Ctrl+C`) copies **only new transcript content since the last copy** (including new words appended mid-sentence to an ongoing live line) and places a crisp inline cyan copy-bookmark ribbon (`Copy` + `✓` + vertical cutoff bar) right at the exact copied boundary.
- **System Audio Voice Distinction (`Speaker 1`, `Speaker 2`, ...)**
  - Optional local voiceprint clustering backed by **WeSpeaker ResNet34-LM** (25 MB ONNX model, auto-downloaded on 1-click toggle) separates remote speakers on `SYS` into color-coded `S1` / `S2` / `S3` badges and formatted `Speaker 1: "..."` / `Speaker 2: "..."` transcript lines.
- **Clutter-Free Auto-Copy Mode**
  - Toggle **Auto** (`Ctrl+Alt+O`) to live-update your active Windows clipboard (`Ctrl+V`) after every model output without cluttering Windows Clipboard History (`Win+V`), using Microsoft's `CanIncludeInClipboardHistory = 0` and `CanUploadToCloudClipboard = 0` Win32 formats.

---

## Default Shortcuts

### Global Shortcuts (work from any Windows app)

| Shortcut | Action |
| :--- | :--- |
| `Ctrl+Alt+C` | **Copy Last Utterance** (copies active live speech or latest line) |
| `Ctrl+Alt+Shift+C` | **Copy Recent Transcript** (last 30s, configurable) |
| `Ctrl+Alt+A` | **Copy All Transcript** |
| `Ctrl+Alt+M` | Toggle Microphone capture |
| `Ctrl+Alt+S` | Toggle System Audio (loopback) capture |
| `Ctrl+Alt+P` | Pause / Resume transcription |
| `Ctrl+Alt+X` | Clear transcript |
| `Ctrl+Alt+H` | Show / Hide Eaves overlay |
| `Ctrl+Alt+O` | **Toggle Auto-Copy Mode** (live `Ctrl+V`, no `Win+V` clutter) |

*All global shortcuts can be customized or disabled in **Settings → Shortcuts & Copy**.*

### In-Window Quick Shortcuts (when Eaves is focused)

| Shortcut | Action |
| :--- | :--- |
| **Copy button / `Ctrl+C`** | Copy new transcript since last copy (copies all on first click) |
| **`Ctrl+A`** | Copy entire transcript formatted as `System: "..."` / `You: "..."` |
| **Click any caption line** | Instantly copy that line |
| `Ctrl+Shift+C` | Copy last utterance |
| `1` – `9` | Copy the 1st–9th most recent line |
| `Space` | Pause / Resume |
| `M` / `S` | Toggle Microphone / System Audio |

---

## Building & Publishing

### Prerequisites (Windows x64)
- **.NET 9 SDK** (`9.0.x` on Windows for WinUI 3 + NativeAOT)
- **Visual Studio 2022 C++ Build Tools** (`Microsoft.VisualStudio.Component.VC.Tools.x86.x64` + `Microsoft.VisualStudio.Component.Windows11SDK.26100`) for NativeAOT linking

### Publish NativeAOT WinUI 3 (`win-x64`)
```powershell
dotnet publish src/Eaves.App/Eaves.App.csproj -c Release -r win-x64 -p:Platform=x64 -p:PublishAot=true -o publish/win-x64
```

### Run Core Unit & Integration Tests
```bash
dotnet test tests/Eaves.Tests/Eaves.Tests.csproj -c Release
```

---

## Project Layout

```text
Eaves.slnx
├── Directory.Build.props
├── .agents/                    # Agentic instructions & skills library for this codebase
├── src/
│   ├── Eaves.Core/          # Cross-platform engine (AudioResampler, SpeechGainNormalizer,
│   │                           # SherpaStreamingEngine, DualTranscriptionCoordinator, ModelManager,
│   │                           # SherpaSpeakerIdentifier, TranscriptStore, SettingsStore)
│   └── Eaves.App/           # NativeAOT WinUI 3 UI, [GeneratedComInterface] WASAPI capture,
│                               # Acrylic/Mica backdrops, Win32 global hotkeys, clipboard & tray icon
└── tests/
    └── Eaves.Tests/         # xUnit unit & live Sherpa-ONNX streaming integration tests
```
