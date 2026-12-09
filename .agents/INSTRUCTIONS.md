# ThirdEar — Agent Instructions & Codebase Guide

ThirdEar is a tiny, ultra-fast Windows 11 live captioning desktop app written in **C#**, **NativeAOT WinUI 3** (`Microsoft.WindowsAppSDK.WinUI` 2.7.2), pure **`[GeneratedComInterface]` WASAPI**, and **Sherpa-ONNX 2.0.4**. It transcribes **both** Windows output audio (WASAPI Loopback) and Microphone input simultaneously, with instant incremental copy shortcuts, an inline copy-bookmark ribbon, clutter-free live Auto-Copy, and optional remote speaker distinction (`WeSpeaker ResNet34-LM`).

---

## Architecture & Repository Layout

```text
ThirdEar/
├── Directory.Build.props                    # Shared Nullable/ImplicitUsings/LangVersion/Version
├── ThirdEar.slnx                            # Solution (Core + App + Tests)
├── .agents/
│   ├── INSTRUCTIONS.md                      # This file
│   └── skills/
│       ├── build-and-deploy/SKILL.md        # Dual-SDK WSL2/Windows NativeAOT build, deploy & smoke test
│       ├── winui3-nativeaot-pitfalls/SKILL.md # Battle-tested WinUI 3 + CsWinRT NativeAOT traps & patterns
│       ├── wasapi-and-asr-pipeline/SKILL.md # [GeneratedComInterface] WASAPI, DSP/AGC, Nemotron/Sherpa-ONNX
│       └── ux-design-invariants/SKILL.md    # User-specified UI/UX rules that must never regress
├── src/
│   ├── ThirdEar.Core/                       # Cross-platform core engine (<IsAotCompatible>true</IsAotCompatible>)
│   │   ├── Audio/
│   │   │   ├── AudioDeviceInfo.cs           # Device records + SystemDefault / CommunicationsDefault sentinels
│   │   │   ├── AudioResampler.cs            # 17-tap Hann-windowed Sinc FIR 16 kHz resampler + inverted-phase-safe downmix
│   │   │   ├── SpeechGainNormalizer.cs      # Adaptive noise-floor + instantaneous peak-ceiling Speech AGC (+28 dB)
│   │   │   ├── AudioSampleFormat.cs / AudioSourceKind.cs / IAudioCaptureSource.cs / IAudioDeviceProvider.cs
│   │   ├── Models/
│   │   │   ├── AsrModelCatalog.cs           # Curated Sherpa-ONNX models (Nemotron 560ms default, 160ms, Parakeet v2/v3, Moonshine, Whisper, FastConformer, Kroko)
│   │   │   ├── AsrModelDescriptor.cs / SpeakerModelDescriptor.cs
│   │   │   └── ModelManager.cs              # Streaming download with CDN retry + SharpCompress BZip2 + System.Formats.Tar extraction + custom folder auto-detection
│   │   ├── Settings/
│   │   │   ├── AppSettings.cs               # All persisted preferences (devices, model, hotkeys, copy options, theme, backdrop, window placement)
│   │   │   └── SettingsStore.cs             # Source-generated System.Text.Json (AppSettingsJsonContext) -> %LOCALAPPDATA%\ThirdEar\settings.json
│   │   ├── Shortcuts/                       # HotkeyAction, HotkeyBinding, HotkeyModifiers, IGlobalHotkeyService
│   │   ├── Speakers/
│   │   │   └── SherpaSpeakerIdentifier.cs   # Local WeSpeaker ResNet34-LM voiceprint clustering (Speaker 1, 2...)
│   │   ├── Transcript/
│   │   │   ├── TranscriptStore.cs           # Thread-safe transcript store, incremental copy cursor & checkpoint state, formatting
│   │   │   └── TranscriptEntry.cs / TranscriptCopyMode.cs / TranscriptCopyOptions.cs
│   │   └── Transcription/
│   │       ├── SherpaStreamingEngine.cs     # Dual-session Sherpa-ONNX 2.0.4 engine (online streaming + offline VAD-chunked)
│   │       ├── DualTranscriptionCoordinator.cs # Orchestrates System + Mic pipelines, silence/watchdog/lookahead, speaker attribution
│   │       ├── PreviewStabilizer.cs         # Stabilizes rolling previews for offline-chunked models
│   │       └── TextPostProcessor.cs         # Smart casing/punctuation cleanup for models without native punctuation
│   └── ThirdEar.App/                        # NativeAOT WinUI 3 Windows x64 application (zero WPF, zero NAudio)
│       ├── ThirdEar.App.csproj              # net9.0-windows10.0.19041.0, UseWinUI, EnableMsixTooling, PublishAot=true
│       ├── app.manifest                     # PerMonitorV2 DPI + Windows 10/11 compatibility (merged with WinRT activation manifest)
│       ├── App.xaml / App.xaml.cs           # Single-instance mutex, crash.log handler, composition root, deterministic teardown
│       ├── Assets/                          # ThirdEar.ico (multi-res) + ThirdEar.png
│       ├── Audio/
│       │   ├── WasapiComInterop.cs          # Pure [GeneratedComInterface] + [GeneratedComClass] CoreAudio COM wrapper
│       │   ├── WasapiCaptureSource.cs       # Zero-copy WASAPI loopback (HiResTimer) & mic (EventCallback) capture
│       │   └── WasapiDeviceProvider.cs      # Lazy IMMDeviceEnumerator + IMMNotificationClient hot-plug monitor
│       ├── Converters/UiConverters.cs       # WinUI 3 partial IValueConverters
│       ├── Interop/
│       │   ├── DwmBackdropHelper.cs         # DesktopAcrylicBackdrop/MicaBackdrop, DWM dark/round, layered opacity, SetWindowPos drag, GWLP_HWNDPARENT owner, MinTrackSize subclass
│       │   ├── Win32ClipboardService.cs     # Pure Win32 clipboard + CanIncludeInClipboardHistory=0 clutter-free Auto-Copy
│       │   ├── Win32GlobalHotkeyService.cs  # Dedicated HWND_MESSAGE WM_HOTKEY sink + WH_KEYBOARD_LL safety hook
│       │   └── Win32TrayIconService.cs      # Shell_NotifyIconW + TaskbarCreated subclass + zero-disk LoadImageW + native Win32 popup menu
│       ├── Resources/Styles.xaml            # Native WinUI 3 ThemeDictionaries (Default/Dark/Light) + VisualStateManager styles
│       ├── ViewModels/                      # C# partial [ObservableProperty] + compiled {x:Bind} ViewModels
│       │   ├── MainViewModel.cs
│       │   ├── SettingsViewModel.cs
│       │   └── TranscriptItemViewModel.cs
│       └── Views/
│           ├── MainWindow.xaml / .cs        # Native Win11 title bar + compact toolbar + RichTextBlock inline copy ribbon + status bar
│           └── SettingsWindow.xaml / .cs    # Mica extended title bar + SelectorBar 4-tab settings + hotkey capture
└── tests/
    └── ThirdEar.Tests/                      # 49 xUnit unit + live Sherpa-ONNX streaming integration tests (net11.0)
```

---

## Dual-SDK Environment (WSL2 + Windows Host)

This repository lives on WSL2 (`/home/arad/scratchpad/ThirdEar`) and targets Windows 11 x64:

1. **Linux `.NET 11` SDK** (`/home/arad/.local/share/dotnetup/dotnet/dotnet`) runs `ThirdEar.Core` (`net11.0`) and all 49 `ThirdEar.Tests` (`net11.0`). Do **not** run Linux `dotnet build ThirdEar.slnx` because `ThirdEar.App` requires Windows `XamlCompiler.exe` and MSVC `link.exe`.
2. **Windows `.NET 9.0.301` SDK** (`"/mnt/c/Program Files/dotnet/dotnet.exe"`) + **VS 2022 Community MSVC `14.44` + Windows 11 SDK `10.0.26100`** builds and publishes `ThirdEar.App` (`net9.0-windows10.0.19041.0`) as **pure NativeAOT**.
3. `ThirdEar.Core.csproj` conditionally selects `net11.0` on SDK `11.*` and `net9.0` otherwise so both toolchains compile cleanly with zero multi-targeting overhead.

---

## Runtime Data & Deployment Locations (Windows Host)

- **Fastest launch (native NTFS, ~150–200 ms cold start):** `C:\Users\Arad\AppData\Local\ThirdEar\app\ThirdEar.exe` (`/mnt/c/Users/Arad/AppData/Local/ThirdEar/app/`)
- **Workspace publish mirror:** `/home/arad/scratchpad/ThirdEar/publish/win-x64/` (gitignored)
- **Settings:** `C:\Users\Arad\AppData\Local\ThirdEar\settings.json`
- **Downloaded models:** `C:\Users\Arad\AppData\Local\ThirdEar\models\`
- **Diagnostics:** `C:\Users\Arad\AppData\Local\ThirdEar\audio-diag.log` and `crash.log`

---

## Skills to Load Before Making Changes

Load the matching skill under `.agents/skills/` before modifying any subsystem:

- **Building, publishing, deploying, or running tests:** `.agents/skills/build-and-deploy/SKILL.md`
- **Editing WinUI 3 XAML, ViewModels, Windows, or NativeAOT settings:** `.agents/skills/winui3-nativeaot-pitfalls/SKILL.md`
- **Editing WASAPI capture, audio DSP/AGC, Sherpa-ONNX, or speaker ID:** `.agents/skills/wasapi-and-asr-pipeline/SKILL.md`
- **Editing UI layout, controls, shortcuts, copy behavior, or styling:** `.agents/skills/ux-design-invariants/SKILL.md`
