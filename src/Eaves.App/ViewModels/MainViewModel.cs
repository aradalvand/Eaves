using System.Collections.ObjectModel;
using System.IO;
using System.Threading.Channels;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Eaves.App.Interop;
using Eaves.Core.Audio;
using Eaves.Core.Models;
using Eaves.Core.Settings;
using Eaves.Core.Shortcuts;
using Eaves.Core.Speakers;
using Eaves.Core.Transcript;
using Eaves.Core.Transcription;
using Windows.UI;

namespace Eaves.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private const int MaxVisibleItems = 200;

    private readonly SettingsStore _settingsStore;
    private readonly ModelManager _modelManager;
    private readonly ITranscriptionEngine _engine;
    private readonly ISpeakerIdentifier _speakerIdentifier;
    private readonly DualTranscriptionCoordinator _coordinator;
    private readonly IAudioDeviceProvider _deviceProvider;
    private readonly IGlobalHotkeyService _hotkeyService;
    private readonly IClipboardService _clipboardService;
    private readonly TranscriptStore _transcriptStore;
    private readonly DispatcherQueue _dispatcherQueue;

    private readonly Dictionary<AudioSourceKind, TranscriptItemViewModel?> _activePartials = new()
    {
        [AudioSourceKind.System] = null,
        [AudioSourceKind.Microphone] = null
    };

    private readonly SemaphoreSlim _modelLoadGate = new(1, 1);
    private readonly Lock _deviceDebounceLock = new();
    private readonly Channel<Action> _controlChannel;
    private readonly Channel<string> _settingsSaveChannel;
    private readonly Channel<string> _autoCopyChannel;
    private CancellationTokenSource? _modelLoadCts;
    private CancellationTokenSource? _downloadCts;
    private CancellationTokenSource? _speakerDownloadCts;
    private CancellationTokenSource? _sysDeviceDebounceCts;
    private CancellationTokenSource? _micDeviceDebounceCts;
    private volatile float _latestSystemLevel;
    private volatile float _latestMicLevel;
    private string _lastAutoCopiedText = string.Empty;
    private CopyActionMode _lastManualCopyMode = CopyActionMode.CopyAndClear;
    private string _lastTooltipKey = string.Empty;
    private TranscriptItemViewModel? _checkpointItem;
    private int _meterTickCounter;
    private bool _constructed;
    private bool _disposed;
    private readonly DispatcherQueueTimer _meterTimer;
    private readonly DispatcherQueueTimer _autoCopyTimer;
    private readonly DispatcherQueueTimer _toastTimer;

    // UI-thread cached brushes for zero-allocation x:Bind visual states
    private readonly SolidColorBrush _slateDotBrush = new(Color.FromArgb(255, 100, 116, 139));
    private readonly SolidColorBrush _slateIdleBrush = new(Color.FromArgb(255, 148, 163, 184));
    private readonly SolidColorBrush _emeraldDotBrush = new(Color.FromArgb(255, 52, 211, 153));
    private readonly SolidColorBrush _amberDotBrush = new(Color.FromArgb(255, 251, 191, 36));
    private readonly SolidColorBrush _skyDotBrush = new(Color.FromArgb(255, 56, 189, 248));
    private readonly SolidColorBrush _cudaDotBrush = new(Color.FromArgb(255, 132, 204, 22));
    private readonly SolidColorBrush _violetDotBrush = new(Color.FromArgb(255, 167, 139, 250));
    private readonly SolidColorBrush _voiceActiveBgBrush = new(Color.FromArgb(0x24, 167, 139, 250));
    private readonly SolidColorBrush _transparentBrush = new(Color.FromArgb(0, 0, 0, 0));

    public MainViewModel(
        AppSettings settings,
        SettingsStore settingsStore,
        ModelManager modelManager,
        ITranscriptionEngine engine,
        ISpeakerIdentifier speakerIdentifier,
        DualTranscriptionCoordinator coordinator,
        IAudioDeviceProvider deviceProvider,
        IGlobalHotkeyService hotkeyService,
        IClipboardService clipboardService,
        TranscriptStore transcriptStore,
        DispatcherQueue dispatcherQueue)
    {
        Settings = settings;
        _settingsStore = settingsStore;
        _modelManager = modelManager;
        _engine = engine;
        _speakerIdentifier = speakerIdentifier;
        _coordinator = coordinator;
        _deviceProvider = deviceProvider;
        _hotkeyService = hotkeyService;
        _clipboardService = clipboardService;
        _transcriptStore = transcriptStore;
        _dispatcherQueue = dispatcherQueue;

        AvailableModels = new ObservableCollection<AsrModelDescriptor>(AsrModelCatalog.All);
        SelectedOnboardingModel = AsrModelCatalog.FindOrDefault(settings.SelectedModelId);

        IsSystemEnabled = settings.CaptureSystemAudio;
        IsMicEnabled = settings.CaptureMicrophone;
        IsAlwaysOnTop = settings.AlwaysOnTop;
        IsCompactMode = settings.CompactMode;
        ShowSourceBadges = settings.ShowSourceBadges;
        CaptionFontSize = settings.CaptionFontSize;
        WindowOpacity = settings.WindowOpacity;
        IncludeLabelsWhenCopying = settings.IncludeLabelsWhenCopying;
        QuoteUtterancesWhenCopying = settings.QuoteUtterancesWhenCopying;
        ActiveCopyMode = settings.CopyMode;
        if (settings.CopyMode != CopyActionMode.AutoCopy)
            _lastManualCopyMode = settings.CopyMode;
        IsAutoCopyEnabled = settings.CopyMode == CopyActionMode.AutoCopy;
        IsVoiceDistinctionEnabled = settings.DistinguishSystemSpeakers;

        _speakerIdentifier.SimilarityThreshold = settings.SpeakerSimilarityThreshold;

        _transcriptStore.PartialUpdated += OnPartialUpdated;
        _transcriptStore.EntryFinalized += OnEntryFinalized;
        _transcriptStore.EntryUpdated += OnEntryUpdated;
        _transcriptStore.PartialCleared += OnPartialCleared;
        _transcriptStore.Cleared += OnTranscriptCleared;

        _coordinator.AudioLevelUpdated += OnAudioLevelUpdated;
        _coordinator.SourceError += OnSourceError;
        _deviceProvider.DefaultDeviceChanged += OnDefaultDeviceChanged;
        _hotkeyService.HotkeyPressed += OnHotkeyPressed;

        _meterTimer = _dispatcherQueue.CreateTimer();
        _meterTimer.Interval = TimeSpan.FromMilliseconds(45);
        _meterTimer.IsRepeating = true;
        _meterTimer.Tick += OnMeterTimerTick;
        _meterTimer.Start();

        _autoCopyTimer = _dispatcherQueue.CreateTimer();
        _autoCopyTimer.Interval = TimeSpan.FromMilliseconds(160);
        _autoCopyTimer.IsRepeating = false;
        _autoCopyTimer.Tick += OnAutoCopyTimerTick;

        _toastTimer = _dispatcherQueue.CreateTimer();
        _toastTimer.Interval = TimeSpan.FromMilliseconds(1700);
        _toastTimer.IsRepeating = false;
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            IsToastVisible = false;
        };

        _controlChannel = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        _settingsSaveChannel = Channel.CreateBounded<string>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        _autoCopyChannel = Channel.CreateBounded<string>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        _ = Task.Run(RunControlWorkerAsync);
        _ = Task.Run(RunSettingsSaveWorkerAsync);
        _ = Task.Run(RunAutoCopyWorkerAsync);

        RefreshShortcutHints();
        _constructed = true;
    }

    public AppSettings Settings { get; }
    public DispatcherQueue DispatcherQueue => _dispatcherQueue;
    public ObservableCollection<AsrModelDescriptor> AvailableModels { get; }
    public ObservableCollection<TranscriptItemViewModel> Items { get; } = [];
    public IReadOnlyList<HotkeyRegistrationResult> LastHotkeyResults { get; private set; } = [];

    public event EventHandler? TranscriptAppended;
    public event EventHandler? ToggleVisibilityRequested;
    public event EventHandler<int>? OpenSettingsRequested;
    public event EventHandler? AppearanceChanged;
    public event EventHandler<bool>? AutoGainChanged;
    public event EventHandler<bool>? AlwaysOnTopChanged;
    public event EventHandler<double>? WindowOpacityChanged;

    [ObservableProperty] public partial bool IsSystemEnabled { get; set; }
    [ObservableProperty] public partial bool IsMicEnabled { get; set; }
    [ObservableProperty] public partial bool IsPaused { get; set; }
    [ObservableProperty] public partial bool IsAlwaysOnTop { get; set; }
    [ObservableProperty] public partial bool IsCompactMode { get; set; }
    [ObservableProperty] public partial bool ShowSourceBadges { get; set; }
    [ObservableProperty] public partial bool IncludeLabelsWhenCopying { get; set; }
    [ObservableProperty] public partial bool QuoteUtterancesWhenCopying { get; set; }
    [ObservableProperty] public partial CopyActionMode ActiveCopyMode { get; set; } = CopyActionMode.CopyAndClear;
    [ObservableProperty] public partial bool IsAutoCopyEnabled { get; set; }
    [ObservableProperty] public partial bool IsVoiceDistinctionEnabled { get; set; }
    [ObservableProperty] public partial bool IsSpeakerModelLoading { get; set; }
    [ObservableProperty] public partial double CaptionFontSize { get; set; }
    [ObservableProperty] public partial double WindowOpacity { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SystemLevelWidth))]
    public partial float SystemAudioLevel { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MicLevelWidth))]
    public partial float MicAudioLevel { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MicAccentBrush))]
    [NotifyPropertyChangedFor(nameof(MicMeterVisibility))]
    [NotifyPropertyChangedFor(nameof(MicIdleBadgeVisibility))]
    [NotifyPropertyChangedFor(nameof(MicToggleToolTip))]
    public partial bool IsMicIdleGated { get; set; }

    [ObservableProperty] public partial bool IsModelLoaded { get; set; }
    [ObservableProperty] public partial bool IsLoadingModel { get; set; }
    [ObservableProperty] public partial bool NeedsModelDownload { get; set; }
    [ObservableProperty] public partial bool IsDownloadingModel { get; set; }
    [ObservableProperty] public partial double DownloadProgress { get; set; }
    [ObservableProperty] public partial string DownloadStatusText { get; set; } = string.Empty;
    [ObservableProperty] public partial string ActiveModelName { get; set; } = "No model loaded";
    [ObservableProperty] public partial string ModelChipText { get; set; } = "No model · Sherpa-ONNX";
    [ObservableProperty] public partial string VoiceIdChipText { get; set; } = "Voice ID off";
    [ObservableProperty] public partial string CaptureBackendToolTip { get; set; } = "WASAPI Direct · Speech AGC ON";
    [ObservableProperty] public partial string LatencyText { get; set; } = "—";
    [ObservableProperty] public partial string TranscriptCountText { get; set; } = "0 lines";
    [ObservableProperty] public partial string TranscriptStatsToolTip { get; set; } = "0 lines · 0 words";
    [ObservableProperty] public partial string AutoCopyStatusText { get; set; } = "Auto-Copy live";
    [ObservableProperty] public partial string StatusMessage { get; set; } = "Initializing...";
    [ObservableProperty] public partial string ErrorBanner { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedOnboardingModelIndex))]
    public partial AsrModelDescriptor SelectedOnboardingModel { get; set; } = AsrModelCatalog.All[0];

    public int SelectedOnboardingModelIndex
    {
        get
        {
            for (int i = 0; i < AvailableModels.Count; i++)
            {
                if (ReferenceEquals(AvailableModels[i], SelectedOnboardingModel)
                    || string.Equals(AvailableModels[i].Id, SelectedOnboardingModel?.Id, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return 0;
        }
        set
        {
            if (value >= 0 && value < AvailableModels.Count && !ReferenceEquals(SelectedOnboardingModel, AvailableModels[value]))
            {
                SelectedOnboardingModel = AvailableModels[value];
                OnPropertyChanged();
            }
        }
    }

    [ObservableProperty] public partial string ToastMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsToastVisible { get; set; }

    [ObservableProperty] public partial string CopyLastShortcutHint { get; set; } = "Ctrl+Alt+C";
    [ObservableProperty] public partial string CopyRecentShortcutHint { get; set; } = "Ctrl+Alt+Shift+C";
    [ObservableProperty] public partial string CopyRecentMenuHeader { get; set; } = "Copy Recent (Last 30s)";
    [ObservableProperty] public partial string CopyRecentFooterLabel { get; set; } = "30s";
    [ObservableProperty] public partial string CopyAllShortcutHint { get; set; } = "Ctrl+Alt+A";
    [ObservableProperty] public partial string ToggleMicShortcutHint { get; set; } = "Ctrl+Alt+M";
    [ObservableProperty] public partial string ToggleSystemShortcutHint { get; set; } = "Ctrl+Alt+S";
    [ObservableProperty] public partial string PauseShortcutHint { get; set; } = "Ctrl+Alt+P";
    [ObservableProperty] public partial string ClearShortcutHint { get; set; } = "Ctrl+Alt+X";
    [ObservableProperty] public partial string AutoCopyShortcutHint { get; set; } = "Ctrl+Alt+O";

    // Compiled x:Bind UI helper properties (zero reflection, zero DataTrigger overhead)
    public bool HasTranscript => Items.Count > 0;
    public bool IsMicNeuralVadActive => _coordinator.IsMicNeuralVadActive || _modelManager.ResolveInstalledSileroVad() is not null;
    public bool ShowEmptyListeningPrompt => IsModelLoaded && !IsLoadingModel && !NeedsModelDownload && Items.Count == 0;
    public bool IsActivelyListening => IsModelLoaded && !IsPaused && (IsSystemEnabled || IsMicEnabled);

    public double SystemLevelWidth => ComputeMeterWidth(SystemAudioLevel, 22.0);
    public double MicLevelWidth => ComputeMeterWidth(MicAudioLevel, 24.0);

    public SolidColorBrush MicAccentBrush => IsMicIdleGated ? _slateIdleBrush : _emeraldDotBrush;
    public Visibility MicMeterVisibility => IsMicIdleGated ? Visibility.Collapsed : Visibility.Visible;
    public Visibility MicIdleBadgeVisibility => IsMicIdleGated ? Visibility.Visible : Visibility.Collapsed;

    public SolidColorBrush StatusDotBrush => IsPaused
        ? _amberDotBrush
        : (IsActivelyListening ? _emeraldDotBrush : _slateDotBrush);

    public Visibility PauseNotActiveVisibility => IsPaused ? Visibility.Collapsed : Visibility.Visible;
    public Visibility PauseActiveVisibility => IsPaused ? Visibility.Visible : Visibility.Collapsed;
    public string CompactGlyph => IsCompactMode ? "\uE740" : "\uE73F";

    public SolidColorBrush ModelDotBrush => !IsModelLoaded
        ? _slateDotBrush
        : (string.Equals(_engine.ActiveExecutionProvider, "CUDA", StringComparison.OrdinalIgnoreCase)
            ? _cudaDotBrush
            : _skyDotBrush);
    public SolidColorBrush VoiceDotBrush => IsVoiceDistinctionEnabled ? _violetDotBrush : _slateDotBrush;
    public double VoiceChipOpacity => IsVoiceDistinctionEnabled ? 1.0 : 0.72;
    public SolidColorBrush VoiceChipBackground => IsVoiceDistinctionEnabled ? _voiceActiveBgBrush : _transparentBrush;
    public Visibility VoiceOffVisibility => IsVoiceDistinctionEnabled ? Visibility.Collapsed : Visibility.Visible;
    public Visibility VoiceOnVisibility => IsVoiceDistinctionEnabled ? Visibility.Visible : Visibility.Collapsed;

    public string SystemToggleToolTip => $"System Audio (Output Loopback)  ·  {ToggleSystemShortcutHint}";
    public string MicToggleToolTip => !IsMicEnabled
        ? $"Microphone (Muted)  ·  {ToggleMicShortcutHint}"
        : (IsMicIdleGated
            ? $"Microphone (Idle-gated · saving GPU/CPU, wakes on speech)  ·  {ToggleMicShortcutHint}"
            : $"Microphone (Active · listening)  ·  {ToggleMicShortcutHint}");
    public bool IsCopyAndClearMode => ActiveCopyMode == CopyActionMode.CopyAndClear;
    public bool IsCopyAndResumeMode => ActiveCopyMode == CopyActionMode.CopyAndResume;
    public bool IsAutoCopyMode => ActiveCopyMode == CopyActionMode.AutoCopy;
    public Visibility CopyClearIconVisibility => IsCopyAndClearMode ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CopyResumeIconVisibility => IsCopyAndResumeMode ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CopyAutoIconVisibility => IsAutoCopyMode ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ResetCopyCheckpointVisibility => IsCopyAndResumeMode ? Visibility.Visible : Visibility.Collapsed;
    public string PrimaryCopyToolTip => ActiveCopyMode switch
    {
        CopyActionMode.CopyAndClear => "Copy & Clear: copies transcript and clears window  ·  Ctrl+C",
        CopyActionMode.CopyAndResume => "Copy & Resume: copies new transcript since last copy  ·  Ctrl+C",
        CopyActionMode.AutoCopy => $"Auto-Copy active: keeps Ctrl+V live without Win+V clutter (click to sync now)  ·  {AutoCopyShortcutHint}",
        _ => "Copy  ·  Ctrl+C"
    };
    public string AutoCopyToolTip => $"Auto-Copy Mode: keeps Ctrl+V updated live after every output without cluttering Win+V  ·  {AutoCopyShortcutHint}";
    public string ClearToolTip => $"Clear transcript & reset voices  ·  {ClearShortcutHint}";
    public string PauseToolTip => $"Pause / Resume  ·  {PauseShortcutHint}";
    public string EmptyPromptHintText => $"Press {CopyLastShortcutHint} anytime to copy the latest line · Click any caption to copy";

    public Visibility CaptionStreamVisibility => IsModelLoaded ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyListeningVisibility => ShowEmptyListeningPrompt ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LoadingModelVisibility => IsLoadingModel ? Visibility.Visible : Visibility.Collapsed;
    public Visibility OnboardingVisibility => NeedsModelDownload ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ModelPickerVisibility => IsDownloadingModel ? Visibility.Collapsed : Visibility.Visible;
    public Visibility DownloadingVisibility => IsDownloadingModel ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ErrorBannerVisibility => string.IsNullOrWhiteSpace(ErrorBanner) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ToastVisibility => IsToastVisible ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StatusBarVisibility => IsCompactMode ? Visibility.Collapsed : Visibility.Visible;
    public Visibility AutoCopyStatusVisibility => IsAutoCopyEnabled ? Visibility.Visible : Visibility.Collapsed;

    private static double ComputeMeterWidth(float level, double maxWidth)
    {
        double normalized = Math.Clamp(Math.Sqrt(Math.Max(0, level) * 4.5), 0, 1);
        return normalized * maxWidth;
    }

    partial void OnIsModelLoadedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEmptyListeningPrompt));
        OnPropertyChanged(nameof(EmptyListeningVisibility));
        OnPropertyChanged(nameof(CaptionStreamVisibility));
        OnPropertyChanged(nameof(IsActivelyListening));
        OnPropertyChanged(nameof(StatusDotBrush));
        OnPropertyChanged(nameof(ModelDotBrush));
    }

    partial void OnIsLoadingModelChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEmptyListeningPrompt));
        OnPropertyChanged(nameof(EmptyListeningVisibility));
        OnPropertyChanged(nameof(LoadingModelVisibility));
    }

    partial void OnNeedsModelDownloadChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEmptyListeningPrompt));
        OnPropertyChanged(nameof(EmptyListeningVisibility));
        OnPropertyChanged(nameof(OnboardingVisibility));
    }

    partial void OnIsDownloadingModelChanged(bool value)
    {
        OnPropertyChanged(nameof(ModelPickerVisibility));
        OnPropertyChanged(nameof(DownloadingVisibility));
    }

    partial void OnErrorBannerChanged(string value) => OnPropertyChanged(nameof(ErrorBannerVisibility));
    partial void OnIsToastVisibleChanged(bool value) => OnPropertyChanged(nameof(ToastVisibility));

    partial void OnIsPausedChanged(bool value)
    {
        if (value && IsMicIdleGated)
            IsMicIdleGated = false;
        OnPropertyChanged(nameof(IsActivelyListening));
        OnPropertyChanged(nameof(StatusDotBrush));
        OnPropertyChanged(nameof(PauseNotActiveVisibility));
        OnPropertyChanged(nameof(PauseActiveVisibility));
        StatusMessage = value ? "Paused" : BuildListeningStatus();
    }

    partial void OnIsSystemEnabledChanged(bool value)
    {
        if (!_constructed) return;
        Settings.CaptureSystemAudio = value;
        SaveSettingsQuietly();
        OnPropertyChanged(nameof(IsActivelyListening));
        OnPropertyChanged(nameof(StatusDotBrush));
        StatusMessage = BuildListeningStatus();
        EnqueueControlAction(() => _coordinator.SetSystemEnabled(value));
    }

    partial void OnIsMicEnabledChanged(bool value)
    {
        if (!_constructed) return;
        Settings.CaptureMicrophone = value;
        SaveSettingsQuietly();
        if (!value && IsMicIdleGated)
            IsMicIdleGated = false;
        OnPropertyChanged(nameof(IsActivelyListening));
        OnPropertyChanged(nameof(StatusDotBrush));
        OnPropertyChanged(nameof(MicToggleToolTip));
        StatusMessage = BuildListeningStatus();
        EnqueueControlAction(() => _coordinator.SetMicrophoneEnabled(value));
    }

    partial void OnIsAlwaysOnTopChanged(bool value)
    {
        if (!_constructed) return;
        Settings.AlwaysOnTop = value;
        SaveSettingsQuietly();
        AlwaysOnTopChanged?.Invoke(this, value);
    }

    partial void OnIsCompactModeChanged(bool value)
    {
        if (!_constructed) return;
        Settings.CompactMode = value;
        SaveSettingsQuietly();
        OnPropertyChanged(nameof(CompactGlyph));
        OnPropertyChanged(nameof(StatusBarVisibility));
    }

    partial void OnShowSourceBadgesChanged(bool value)
    {
        if (!_constructed) return;
        Settings.ShowSourceBadges = value;
        for (int i = 0; i < Items.Count; i++)
            Items[i].ShowSourceBadge = value;
        SaveSettingsQuietly();
    }

    partial void OnCaptionFontSizeChanged(double value)
    {
        if (!_constructed) return;
        for (int i = 0; i < Items.Count; i++)
            Items[i].CaptionFontSize = value;
    }

    partial void OnWindowOpacityChanged(double value)
    {
        if (!_constructed) return;
        WindowOpacityChanged?.Invoke(this, value);
    }

    partial void OnIncludeLabelsWhenCopyingChanged(bool value)
    {
        if (!_constructed) return;
        Settings.IncludeLabelsWhenCopying = value;
        SaveSettingsQuietly();
        ScheduleLiveAutoCopy(immediate: true);
    }

    partial void OnQuoteUtterancesWhenCopyingChanged(bool value)
    {
        if (!_constructed) return;
        Settings.QuoteUtterancesWhenCopying = value;
        SaveSettingsQuietly();
        ScheduleLiveAutoCopy(immediate: true);
    }

    partial void OnActiveModelNameChanged(string value) => RefreshModelChipText();

    private void RefreshModelChipText()
    {
        if (string.IsNullOrWhiteSpace(ActiveModelName) || ActiveModelName == "No model loaded")
        {
            ModelChipText = "No model · Sherpa-ONNX";
            return;
        }

        string providerSuffix = string.Equals(_engine.ActiveExecutionProvider, "CUDA", StringComparison.OrdinalIgnoreCase)
            ? "CUDA"
            : "Sherpa-ONNX";

        if (_engine.SupportsStreamingLanguage)
        {
            var lang = AsrModelCatalog.FindLanguageOrDefault(Settings.StreamingLanguage);
            ModelChipText = $"{ActiveModelName} ({lang.ShortBadge}) · {providerSuffix}";
        }
        else
        {
            ModelChipText = $"{ActiveModelName} · {providerSuffix}";
        }
        OnPropertyChanged(nameof(ModelDotBrush));
    }

    partial void OnIsSpeakerModelLoadingChanged(bool value) => RefreshStatusChips();

    partial void OnActiveCopyModeChanged(CopyActionMode value)
    {
        if (!_constructed) return;

        Settings.CopyMode = value;
        Settings.AutoCopyEnabled = value == CopyActionMode.AutoCopy;
        if (value != CopyActionMode.AutoCopy)
            _lastManualCopyMode = value;

        OnPropertyChanged(nameof(IsCopyAndClearMode));
        OnPropertyChanged(nameof(IsCopyAndResumeMode));
        OnPropertyChanged(nameof(IsAutoCopyMode));
        OnPropertyChanged(nameof(CopyClearIconVisibility));
        OnPropertyChanged(nameof(CopyResumeIconVisibility));
        OnPropertyChanged(nameof(CopyAutoIconVisibility));
        OnPropertyChanged(nameof(ResetCopyCheckpointVisibility));
        OnPropertyChanged(nameof(PrimaryCopyToolTip));

        if (value != CopyActionMode.CopyAndResume)
        {
            _transcriptStore.ResetCopyCursor();
            RefreshCopyCheckpointVisual();
        }

        bool wantAuto = value == CopyActionMode.AutoCopy;
        if (IsAutoCopyEnabled != wantAuto)
        {
            IsAutoCopyEnabled = wantAuto;
        }
        else
        {
            SaveSettingsQuietly();
            string modeLabel = value switch
            {
                CopyActionMode.CopyAndClear => "Copy mode: Copy & Clear",
                CopyActionMode.CopyAndResume => "Copy mode: Copy & Resume",
                CopyActionMode.AutoCopy => "Copy mode: Auto-Copy (live Ctrl+V)",
                _ => "Copy mode updated"
            };
            ShowToast(modeLabel);
        }
    }

    partial void OnIsAutoCopyEnabledChanged(bool value)
    {
        if (!_constructed) return;
        Settings.AutoCopyEnabled = value;
        Settings.CopyMode = value ? CopyActionMode.AutoCopy : _lastManualCopyMode;
        if (ActiveCopyMode != Settings.CopyMode)
        {
            ActiveCopyMode = Settings.CopyMode;
            return;
        }

        SaveSettingsQuietly();
        OnPropertyChanged(nameof(AutoCopyStatusVisibility));
        OnPropertyChanged(nameof(PrimaryCopyToolTip));

        if (value)
        {
            _lastAutoCopiedText = string.Empty;
            AutoCopyStatusText = "Auto-Copy live";
            SyncLiveClipboardNow();
            ShowToast("Copy mode: Auto-Copy (live Ctrl+V)");
        }
        else
        {
            _autoCopyTimer.Stop();
            ShowToast(ActiveCopyMode == CopyActionMode.CopyAndResume
                ? "Copy mode: Copy & Resume"
                : "Copy mode: Copy & Clear");
        }
    }

    partial void OnIsVoiceDistinctionEnabledChanged(bool value)
    {
        if (!_constructed) return;
        Settings.DistinguishSystemSpeakers = value;
        SaveSettingsQuietly();
        OnPropertyChanged(nameof(VoiceDotBrush));
        OnPropertyChanged(nameof(VoiceChipOpacity));
        OnPropertyChanged(nameof(VoiceChipBackground));
        OnPropertyChanged(nameof(VoiceOffVisibility));
        OnPropertyChanged(nameof(VoiceOnVisibility));

        if (value)
        {
            _ = EnsureSpeakerIdentifierReadyAsync();
        }
        else
        {
            _coordinator.DistinguishSystemSpeakers = false;
            ShowToast("SYS voice distinction OFF");
        }

        RefreshStatusChips();
    }

    public async Task InitializeAsync()
    {
        ApplyGlobalHotkeys();

        if (Settings.DistinguishSystemSpeakers)
            _ = EnsureSpeakerIdentifierReadyAsync(silentIfInstalled: true);

        bool capSys = Settings.CaptureSystemAudio;
        string sysId = Settings.SystemDeviceId;
        bool capMic = Settings.CaptureMicrophone;
        string micId = Settings.MicrophoneDeviceId;
        float micGateSens = Settings.MicIdleGateSensitivity;
        EnqueueControlAction(() =>
        {
            _coordinator.ConfigureMicVoiceGate(_modelManager.ResolveInstalledSileroVad(), micGateSens);
            _coordinator.ConfigureSources(capSys, sysId, capMic, micId);
        });

        string? customDir = Settings.CustomModelDirectory;
        if (!string.IsNullOrWhiteSpace(customDir))
        {
            var custom = await Task.Run(() => ModelManager.TryDetectCustomModel(customDir));
            if (custom is not null)
            {
                await LoadModelFilesAsync(custom);
                return;
            }
        }

        var descriptor = AsrModelCatalog.FindOrDefault(Settings.SelectedModelId);
        SelectedOnboardingModel = descriptor;

        var (installed, fallbackDescriptor) = await Task.Run(() =>
        {
            var primary = _modelManager.ResolveInstalledModel(descriptor);
            if (primary is not null)
                return (primary, (AsrModelDescriptor?)null);

            foreach (var candidate in AsrModelCatalog.All)
            {
                var found = _modelManager.ResolveInstalledModel(candidate);
                if (found is not null)
                    return (found, candidate);
            }

            return ((AsrModelFiles?)null, (AsrModelDescriptor?)null);
        });

        if (installed is not null)
        {
            if (fallbackDescriptor is not null)
            {
                Settings.SelectedModelId = fallbackDescriptor.Id;
                SelectedOnboardingModel = fallbackDescriptor;
                SaveSettingsQuietly();
            }
            await LoadModelFilesAsync(installed);
            return;
        }

        NeedsModelDownload = true;
        IsModelLoaded = false;
        StatusMessage = "Download a speech model to start live captions";
    }

    public async Task LoadModelFilesAsync(AsrModelFiles modelFiles)
    {
        _modelLoadCts?.Cancel();
        var loadCts = new CancellationTokenSource();
        _modelLoadCts = loadCts;
        CancellationToken ct = loadCts.Token;

        await _modelLoadGate.WaitAsync();
        try
        {
            if (ct.IsCancellationRequested || _disposed)
                return;

            ErrorBanner = string.Empty;
            NeedsModelDownload = false;
            IsLoadingModel = true;
            StatusMessage = $"Loading {modelFiles.DisplayName}...";

            if (modelFiles.Architecture.UsesOfflineVadEngine()
                && (string.IsNullOrEmpty(modelFiles.SileroVadPath) || !File.Exists(modelFiles.SileroVadPath)))
            {
                StatusMessage = "Fetching Silero VAD (630 KB)...";
                string vadPath = await _modelManager.EnsureSileroVadAsync(ct);
                modelFiles = modelFiles with { SileroVadPath = vadPath };
                StatusMessage = $"Loading {modelFiles.DisplayName}...";
            }

            await _engine.LoadModelAsync(
                modelFiles,
                Settings.InferenceThreads,
                Settings.EndpointTrailingSilenceSeconds,
                ct,
                streamingLanguage: Settings.StreamingLanguage,
                computeDevice: Settings.ComputeDevice);

            if (ct.IsCancellationRequested || _disposed)
                return;

            ActiveModelName = modelFiles.DisplayName;
            RefreshModelChipText();
            IsModelLoaded = true;
            StatusMessage = BuildListeningStatus();
            await EnqueueControlActionAsync(() => _coordinator.NotifyModelStateChanged());
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer load or shutdown
        }
        catch (Exception ex)
        {
            IsModelLoaded = false;
            ErrorBanner = $"Failed to load model: {ex.Message}";
            StatusMessage = "Model load failed";
        }
        finally
        {
            if (ReferenceEquals(_modelLoadCts, loadCts))
            {
                IsLoadingModel = false;
                _modelLoadCts = null;
            }
            loadCts.Dispose();
            try { _modelLoadGate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public async Task SwitchModelAsync(AsrModelDescriptor model)
    {
        Settings.SelectedModelId = model.Id;
        Settings.CustomModelDirectory = null;
        SelectedOnboardingModel = model;
        SaveSettingsQuietly();

        var installed = await Task.Run(() => _modelManager.ResolveInstalledModel(model));
        if (installed is not null)
            await LoadModelFilesAsync(installed);
        else
            await DownloadAndActivateModelAsync(model);
    }

    public async Task ApplySettingsUpdateAsync(bool reloadModel, bool restartAudio)
    {
        ShowSourceBadges = Settings.ShowSourceBadges;
        IncludeLabelsWhenCopying = Settings.IncludeLabelsWhenCopying;
        QuoteUtterancesWhenCopying = Settings.QuoteUtterancesWhenCopying;
        if (ActiveCopyMode != Settings.CopyMode)
            ActiveCopyMode = Settings.CopyMode;
        _speakerIdentifier.SimilarityThreshold = Settings.SpeakerSimilarityThreshold;
        _coordinator.ConfigureMicVoiceGate(_modelManager.ResolveInstalledSileroVad(), Settings.MicIdleGateSensitivity);
        _engine.SetStreamingLanguage(Settings.StreamingLanguage);
        RefreshModelChipText();
        if (IsVoiceDistinctionEnabled != Settings.DistinguishSystemSpeakers)
            IsVoiceDistinctionEnabled = Settings.DistinguishSystemSpeakers;
        CaptionFontSize = Settings.CaptionFontSize;
        WindowOpacity = Settings.WindowOpacity;
        IsAlwaysOnTop = Settings.AlwaysOnTop;

        ApplyGlobalHotkeys();
        RefreshShortcutHints();
        SaveSettingsQuietly();
        AppearanceChanged?.Invoke(this, EventArgs.Empty);
        AutoGainChanged?.Invoke(this, Settings.EnableVolumeIndependentGain);

        if (reloadModel)
        {
            string? customDir = Settings.CustomModelDirectory;
            if (!string.IsNullOrWhiteSpace(customDir))
            {
                var custom = await Task.Run(() => ModelManager.TryDetectCustomModel(customDir));
                if (custom is not null)
                    await LoadModelFilesAsync(custom);
            }
            else
            {
                var model = AsrModelCatalog.FindOrDefault(Settings.SelectedModelId);
                var installed = await Task.Run(() => _modelManager.ResolveInstalledModel(model));
                if (installed is not null)
                    await LoadModelFilesAsync(installed);
            }
        }

        if (restartAudio)
        {
            string sysDev = Settings.SystemDeviceId;
            string micDev = Settings.MicrophoneDeviceId;
            await EnqueueControlActionAsync(() =>
            {
                _coordinator.RestartSource(AudioSourceKind.System, sysDev);
                _coordinator.RestartSource(AudioSourceKind.Microphone, micDev);
            });
        }
    }

    public void ApplyGlobalHotkeys()
    {
        LastHotkeyResults = _hotkeyService.ApplyBindings(Settings.Hotkeys);
        RefreshShortcutHints();

        var failed = LastHotkeyResults.Where(r => !r.Succeeded).ToList();
        if (failed.Count > 0)
            ShowToast($"{failed.Count} shortcut(s) conflicted — adjust in Settings");
    }

    [RelayCommand]
    private async Task DownloadSelectedModelAsync()
    {
        if (SelectedOnboardingModel is null)
            return;

        await DownloadAndActivateModelAsync(SelectedOnboardingModel);
    }

    public async Task DownloadAndActivateModelAsync(AsrModelDescriptor model)
    {
        if (IsDownloadingModel)
            return;

        ErrorBanner = string.Empty;
        IsDownloadingModel = true;
        DownloadProgress = 0;
        DownloadStatusText = $"Preparing {model.DisplayName}...";

        _downloadCts?.Dispose();
        _downloadCts = new CancellationTokenSource();

        try
        {
            var progress = new Progress<ModelDownloadProgress>(p =>
            {
                DownloadProgress = p.Phase == ModelDownloadPhase.Downloading ? p.Fraction * 100.0 : 100.0;
                DownloadStatusText = p.StatusText;
            });

            var files = await _modelManager.DownloadAndInstallAsync(model, progress, _downloadCts.Token);

            Settings.SelectedModelId = model.Id;
            Settings.CustomModelDirectory = null;
            SaveSettingsQuietly();

            IsDownloadingModel = false;
            await LoadModelFilesAsync(files);
            ShowToast($"{model.DisplayName} ready");
        }
        catch (OperationCanceledException)
        {
            DownloadStatusText = "Download cancelled";
            NeedsModelDownload = !IsModelLoaded;
        }
        catch (Exception ex)
        {
            ErrorBanner = $"Download failed: {ex.Message}";
            NeedsModelDownload = !IsModelLoaded;
        }
        finally
        {
            IsDownloadingModel = false;
            _downloadCts?.Dispose();
            _downloadCts = null;
        }
    }

    [RelayCommand]
    private void CancelDownload() => _downloadCts?.Cancel();

    [RelayCommand]
    private void ToggleSystem() => IsSystemEnabled = !IsSystemEnabled;

    [RelayCommand]
    private void ToggleMic() => IsMicEnabled = !IsMicEnabled;

    [RelayCommand]
    private void TogglePause()
    {
        bool paused = !IsPaused;
        IsPaused = paused;
        ShowToast(paused ? "Paused" : "Listening");
        EnqueueControlAction(() => _coordinator.SetPaused(paused));
    }

    [RelayCommand]
    private void ToggleAlwaysOnTop()
    {
        IsAlwaysOnTop = !IsAlwaysOnTop;
        ShowToast(IsAlwaysOnTop ? "Pinned on top" : "Unpinned");
    }

    [RelayCommand]
    private void ToggleCompactMode() => IsCompactMode = !IsCompactMode;

    [RelayCommand]
    private void ToggleAutoCopy() =>
        ActiveCopyMode = ActiveCopyMode == CopyActionMode.AutoCopy
            ? _lastManualCopyMode
            : CopyActionMode.AutoCopy;

    [RelayCommand]
    private void SetCopyAndClearMode() => ActiveCopyMode = CopyActionMode.CopyAndClear;

    [RelayCommand]
    private void SetCopyAndResumeMode() => ActiveCopyMode = CopyActionMode.CopyAndResume;

    [RelayCommand]
    private void SetAutoCopyMode() => ActiveCopyMode = CopyActionMode.AutoCopy;

    [RelayCommand]
    private void ResetDetectedVoices()
    {
        ShowToast("Speaker voice profiles reset");
        EnqueueControlAction(() =>
        {
            _coordinator.ResetSpeakers();
            _ = _dispatcherQueue.TryEnqueue(RefreshStatusChips);
        });
    }

    public async Task EnsureSpeakerIdentifierReadyAsync(bool silentIfInstalled = false)
    {
        if (IsSpeakerModelLoading)
            return;

        IsSpeakerModelLoading = true;
        try
        {
            _speakerIdentifier.SimilarityThreshold = Settings.SpeakerSimilarityThreshold;
        _coordinator.ConfigureMicVoiceGate(_modelManager.ResolveInstalledSileroVad(), Settings.MicIdleGateSensitivity);
        _engine.SetStreamingLanguage(Settings.StreamingLanguage);
        RefreshModelChipText();

            string? path = await Task.Run(() => _modelManager.ResolveInstalledSpeakerModel());
            if (path is null)
            {
                ShowToast($"Downloading Voice ID model ({SpeakerModelDescriptor.Default.FormattedSize})...");
                _speakerDownloadCts?.Dispose();
                _speakerDownloadCts = new CancellationTokenSource();

                var progress = new Progress<ModelDownloadProgress>(p =>
                {
                    if (p.Phase == ModelDownloadPhase.Downloading)
                        StatusMessage = p.StatusText;
                });

                path = await _modelManager.DownloadSpeakerModelAsync(
                    SpeakerModelDescriptor.Default,
                    progress,
                    _speakerDownloadCts.Token);
            }

            if (!_speakerIdentifier.IsLoaded)
                await _speakerIdentifier.LoadModelAsync(path, numThreads: 2);

            _coordinator.DistinguishSystemSpeakers = IsVoiceDistinctionEnabled;
            StatusMessage = BuildListeningStatus();
            RefreshStatusChips();

            if (!silentIfInstalled && IsVoiceDistinctionEnabled)
                ShowToast("SYS voice distinction ON (Speaker 1, 2...)");
        }
        catch (OperationCanceledException)
        {
            IsVoiceDistinctionEnabled = false;
            _coordinator.DistinguishSystemSpeakers = false;
        }
        catch (Exception ex)
        {
            IsVoiceDistinctionEnabled = false;
            _coordinator.DistinguishSystemSpeakers = false;
            ShowToast($"Voice ID setup failed: {ex.Message}");
        }
        finally
        {
            IsSpeakerModelLoading = false;
        }
    }

    [RelayCommand]
    private void ClearTranscript()
    {
        _coordinator.BeginClear();
        _transcriptStore.Clear();
        _lastAutoCopiedText = string.Empty;
        AutoCopyStatusText = "Auto-Copy live";
        RefreshTranscriptStats();
        RefreshStatusChips();
        ShowToast("Transcript cleared");
        EnqueueControlAction(() =>
        {
            _coordinator.ResetTranscriptionState();
            _ = _dispatcherQueue.TryEnqueue(RefreshStatusChips);
        });
    }

    [RelayCommand]
    private void OpenSettings() => OpenSettingsRequested?.Invoke(this, 0);

    [RelayCommand]
    private void OpenSettingsTab(string? tabIndexText)
    {
        int tab = int.TryParse(tabIndexText, out int parsed) ? parsed : 0;
        OpenSettingsRequested?.Invoke(this, tab);
    }

    [RelayCommand]
    private void CopyPrimary()
    {
        switch (ActiveCopyMode)
        {
            case CopyActionMode.CopyAndClear:
                CopyAllAndClear();
                break;
            case CopyActionMode.CopyAndResume:
                CopyNew();
                break;
            case CopyActionMode.AutoCopy:
                SyncAutoCopyNow();
                break;
        }
    }

    private void CopyAllAndClear()
    {
        var (text, count) = _transcriptStore.GetCopyText(TranscriptCopyMode.All, CreateCopyOptions());
        if (count == 0 || string.IsNullOrWhiteSpace(text))
        {
            ShowToast("No transcript yet");
            return;
        }

        if (_clipboardService.TryCopyText(text))
        {
            _coordinator.BeginClear();
            _transcriptStore.Clear();
            _lastAutoCopiedText = string.Empty;
            RefreshTranscriptStats();
            RefreshStatusChips();
            string noun = count == 1 ? "line" : "lines";
            ShowToast($"Copied {count} {noun} & cleared");
            EnqueueControlAction(() =>
            {
                _coordinator.ResetTranscriptionState();
                _ = _dispatcherQueue.TryEnqueue(RefreshStatusChips);
            });
        }
        else
        {
            ShowToast("Clipboard busy — try again");
        }
    }

    private void SyncAutoCopyNow()
    {
        var (text, count) = _transcriptStore.GetCopyText(TranscriptCopyMode.All, CreateCopyOptions());
        if (count == 0 || string.IsNullOrWhiteSpace(text))
        {
            ShowToast("No transcript yet");
            return;
        }

        if (_clipboardService.TryUpdateLiveClipboard(text))
        {
            _lastAutoCopiedText = text;
            AutoCopyStatusText = "Auto-Copy synced";
            ShowToast($"Synced {count} {(count == 1 ? "line" : "lines")} to clipboard");
        }
        else
        {
            ShowToast("Clipboard busy — try again");
        }
    }

    [RelayCommand]
    private void CopyNew()
    {
        bool hadBookmark = _transcriptStore.HasCopyBookmark;
        var (text, count, cursorSnapshot) = _transcriptStore.GetCopySinceLastCursor(CreateCopyOptions(), advanceCursor: false);
        if (count == 0 || string.IsNullOrWhiteSpace(text))
        {
            ShowToast(HasTranscript && hadBookmark ? "Nothing new since last copy" : "No transcript yet");
            return;
        }

        if (_clipboardService.TryCopyText(text))
        {
            _transcriptStore.CommitCopyCursor(cursorSnapshot);
            _lastAutoCopiedText = text;
            RefreshCopyCheckpointVisual();
            TranscriptAppended?.Invoke(this, EventArgs.Empty);
            string noun = count == 1 ? "line" : "lines";
            ShowToast(hadBookmark ? $"Copied {count} new {noun}" : $"Copied {count} {noun}");
        }
        else
        {
            ShowToast("Clipboard busy — try again");
        }
    }

    [RelayCommand]
    private void ResetCopyCursor()
    {
        _transcriptStore.ResetCopyCursor();
        _lastAutoCopiedText = string.Empty;
        RefreshCopyCheckpointVisual();
        ShowToast("Copy position reset to start");
        ScheduleLiveAutoCopy(immediate: true);
    }

    [RelayCommand]
    private void CopyLast() => CopyByMode(TranscriptCopyMode.LastUtterance, "Copied last caption");

    [RelayCommand]
    private void CopyRecent() => CopyByMode(
        TranscriptCopyMode.RecentWindow,
        $"Copied last {Settings.RecentCopyWindowSeconds}s");

    [RelayCommand]
    private void CopyAll()
    {
        var (text, count) = _transcriptStore.GetCopyText(TranscriptCopyMode.All, CreateCopyOptions());
        if (count == 0 || string.IsNullOrWhiteSpace(text))
        {
            ShowToast("No transcript yet");
            return;
        }

        if (_clipboardService.TryCopyText(text))
        {
            if (ActiveCopyMode == CopyActionMode.CopyAndResume)
            {
                _transcriptStore.MarkCurrentAsCopied();
                RefreshCopyCheckpointVisual();
            }
            _lastAutoCopiedText = text;
            TranscriptAppended?.Invoke(this, EventArgs.Empty);
            ShowToast($"Copied all ({count} {(count == 1 ? "line" : "lines")})");
        }
        else
        {
            ShowToast("Clipboard busy — try again");
        }
    }

    [RelayCommand]
    private void CopySystemOnly() => CopyByMode(TranscriptCopyMode.SystemOnly, "Copied System audio");

    [RelayCommand]
    private void CopyMicOnly() => CopyByMode(TranscriptCopyMode.MicOnly, "Copied Mic audio");

    [RelayCommand]
    public void CopyEntry(TranscriptItemViewModel? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.Text))
            return;

        var opts = CreateCopyOptions();
        string text = TranscriptStore.FormatEntry(item.ToEntry(), opts);
        if (_clipboardService.TryCopyText(text))
        {
            FlashItemCopied(item);
            ShowToast("Copied line");
        }
    }

    public void CopyRecentByNumber(int oneBasedNumber)
    {
        var entry = _transcriptStore.GetRecentEntryByReverseIndex(oneBasedNumber - 1);
        if (entry is null)
        {
            ShowToast("Nothing to copy");
            return;
        }

        string text = TranscriptStore.FormatEntry(entry, CreateCopyOptions());
        if (_clipboardService.TryCopyText(text))
            ShowToast(oneBasedNumber == 1 ? "Copied latest line" : $"Copied line #{oneBasedNumber} from bottom");
    }

    private void CopyByMode(TranscriptCopyMode mode, string successLabel)
    {
        var (text, count) = _transcriptStore.GetCopyText(mode, CreateCopyOptions());
        if (count == 0 || string.IsNullOrWhiteSpace(text))
        {
            ShowToast("No transcript yet");
            return;
        }

        if (_clipboardService.TryCopyText(text))
        {
            string msg = mode == TranscriptCopyMode.LastUtterance
                ? successLabel
                : $"{successLabel} ({count} {(count == 1 ? "line" : "lines")})";
            ShowToast(msg);
        }
        else
        {
            ShowToast("Clipboard busy — try again");
        }
    }

    private TranscriptCopyOptions CreateCopyOptions() => new(
        IncludeSourceLabels: Settings.IncludeLabelsWhenCopying,
        QuoteUtterances: Settings.QuoteUtterancesWhenCopying,
        IncludeTimestamps: Settings.IncludeTimestampsWhenCopying,
        RecentWindowSeconds: Settings.RecentCopyWindowSeconds);

    public void TriggerHotkeyAction(HotkeyAction action) => OnHotkeyPressed(this, action);

    private async void FlashItemCopied(TranscriptItemViewModel item)
    {
        try
        {
            item.RecentlyCopied = true;
            await Task.Delay(900);
            item.RecentlyCopied = false;
        }
        catch
        {
            // Ignore shutdown races
        }
    }

    public void ShowToast(string message)
    {
        _ = _dispatcherQueue.TryEnqueue(() =>
        {
            ToastMessage = message;
            IsToastVisible = true;
            _toastTimer.Stop();
            _toastTimer.Start();
        });
    }

    private void OnPartialUpdated(object? sender, TranscriptEntry entry)
    {
        _ = _dispatcherQueue.TryEnqueue(() =>
        {
            if (_activePartials[entry.Source] is { } existing)
            {
                existing.UpdateFrom(entry);
            }
            else
            {
                var vm = new TranscriptItemViewModel(entry, CaptionFontSize, ShowSourceBadges);
                _activePartials[entry.Source] = vm;
                Items.Add(vm);
                TrimVisibleItems();
                OnPropertyChanged(nameof(HasTranscript));
                OnPropertyChanged(nameof(ShowEmptyListeningPrompt));
                OnPropertyChanged(nameof(EmptyListeningVisibility));
            }

            TranscriptAppended?.Invoke(this, EventArgs.Empty);
            RefreshCopyCheckpointVisual();
            RefreshTranscriptStats();
            ScheduleLiveAutoCopy(immediate: false);
        });
    }

    private void OnEntryFinalized(object? sender, TranscriptEntry entry)
    {
        _ = _dispatcherQueue.TryEnqueue(() =>
        {
            if (_activePartials[entry.Source] is { } existing && existing.Id == entry.Id)
            {
                existing.UpdateFrom(entry);
                _activePartials[entry.Source] = null;
            }
            else
            {
                if (_activePartials[entry.Source] is { } stale)
                {
                    Items.Remove(stale);
                    _activePartials[entry.Source] = null;
                }

                Items.Add(new TranscriptItemViewModel(entry, CaptionFontSize, ShowSourceBadges));
                TrimVisibleItems();
            }

            OnPropertyChanged(nameof(HasTranscript));
            OnPropertyChanged(nameof(ShowEmptyListeningPrompt));
            OnPropertyChanged(nameof(EmptyListeningVisibility));
            TranscriptAppended?.Invoke(this, EventArgs.Empty);
            RefreshCopyCheckpointVisual();
            RefreshTranscriptStats();
            RefreshStatusChips();
            ScheduleLiveAutoCopy(immediate: true);
        });
    }

    private void OnEntryUpdated(object? sender, TranscriptEntry entry)
    {
        _ = _dispatcherQueue.TryEnqueue(() =>
        {
            for (int i = Items.Count - 1; i >= 0; i--)
            {
                if (Items[i].Id == entry.Id)
                {
                    Items[i].UpdateFrom(entry);
                    break;
                }
            }

            RefreshStatusChips();
            ScheduleLiveAutoCopy(immediate: true);
        });
    }

    private void ScheduleLiveAutoCopy(bool immediate)
    {
        if (!IsAutoCopyEnabled)
            return;

        if (immediate)
        {
            _autoCopyTimer.Stop();
            SyncLiveClipboardNow();
        }
        else if (!_autoCopyTimer.IsRunning)
        {
            _autoCopyTimer.Start();
        }
    }

    private void OnAutoCopyTimerTick(DispatcherQueueTimer sender, object args)
    {
        _autoCopyTimer.Stop();
        if (IsAutoCopyEnabled)
            SyncLiveClipboardNow();
    }

    private void SyncLiveClipboardNow()
    {
        var (text, count, _) = _transcriptStore.GetCopySinceLastCursor(CreateCopyOptions(), advanceCursor: false);
        if (count == 0 || string.IsNullOrWhiteSpace(text))
            return;

        if (string.Equals(text, _lastAutoCopiedText, StringComparison.Ordinal))
            return;

        _lastAutoCopiedText = text;
        _ = _autoCopyChannel.Writer.TryWrite(text);
    }

    private void OnPartialCleared(object? sender, AudioSourceKind source)
    {
        _ = _dispatcherQueue.TryEnqueue(() =>
        {
            if (_activePartials[source] is { } existing && !existing.IsFinal)
            {
                Items.Remove(existing);
                _activePartials[source] = null;
                OnPropertyChanged(nameof(HasTranscript));
                OnPropertyChanged(nameof(ShowEmptyListeningPrompt));
                OnPropertyChanged(nameof(EmptyListeningVisibility));
            }
        });
    }

    private void OnTranscriptCleared(object? sender, EventArgs e)
    {
        _ = _dispatcherQueue.TryEnqueue(() =>
        {
            _checkpointItem = null;
            Items.Clear();
            _activePartials[AudioSourceKind.System] = null;
            _activePartials[AudioSourceKind.Microphone] = null;
            OnPropertyChanged(nameof(HasTranscript));
            OnPropertyChanged(nameof(ShowEmptyListeningPrompt));
            OnPropertyChanged(nameof(EmptyListeningVisibility));
            RefreshTranscriptStats();
        });
    }

    private void RefreshCopyCheckpointVisual()
    {
        if (ActiveCopyMode != CopyActionMode.CopyAndResume)
        {
            _checkpointItem?.ClearCopyCheckpoint();
            _checkpointItem = null;
            return;
        }

        var state = _transcriptStore.GetCopyCheckpointState();
        if (!state.HasCheckpoint)
        {
            _checkpointItem?.ClearCopyCheckpoint();
            _checkpointItem = null;
            return;
        }

        TranscriptItemViewModel? target = _checkpointItem is not null && _checkpointItem.Id == state.EntryId
            ? _checkpointItem
            : null;

        if (target is null)
        {
            for (int i = Items.Count - 1; i >= 0; i--)
            {
                if (Items[i].Id == state.EntryId)
                {
                    target = Items[i];
                    break;
                }
            }
        }

        if (!ReferenceEquals(_checkpointItem, target))
        {
            _checkpointItem?.ClearCopyCheckpoint();
            _checkpointItem = target;
        }

        if (target is not null)
        {
            target.SetCopyCheckpoint(
                copiedPrefix: state.CopiedPrefix,
                uncopiedSuffix: state.UncopiedSuffix);
        }
    }

    private void TrimVisibleItems()
    {
        while (Items.Count > MaxVisibleItems)
        {
            if (Items[0].IsFinal)
            {
                if (ReferenceEquals(Items[0], _checkpointItem))
                    _checkpointItem = null;
                Items.RemoveAt(0);
            }
            else
            {
                break;
            }
        }
    }

    private void OnAudioLevelUpdated(object? sender, (AudioSourceKind Source, float Level) e)
    {
        if (e.Source == AudioSourceKind.System)
            _latestSystemLevel = e.Level;
        else
            _latestMicLevel = e.Level;
    }

    private void OnMeterTimerTick(DispatcherQueueTimer sender, object args)
    {
        float rawSys = _latestSystemLevel;
        float rawMic = _latestMicLevel;

        if (rawSys > 0.0005f || SystemAudioLevel > 0f)
        {
            float nextSys = rawSys > SystemAudioLevel ? rawSys : SystemAudioLevel * 0.72f;
            SystemAudioLevel = nextSys < 0.002f ? 0f : nextSys;
            _latestSystemLevel = rawSys * 0.8f;
        }

        if (rawMic > 0.0005f || MicAudioLevel > 0f)
        {
            float nextMic = rawMic > MicAudioLevel ? rawMic : MicAudioLevel * 0.72f;
            MicAudioLevel = nextMic < 0.002f ? 0f : nextMic;
            _latestMicLevel = rawMic * 0.8f;
        }

        bool micIdle = IsMicEnabled && !IsPaused && IsModelLoaded && _coordinator.IsMicIdleGated;
        if (IsMicIdleGated != micIdle)
            IsMicIdleGated = micIdle;

        if (++_meterTickCounter >= 8)
        {
            _meterTickCounter = 0;
            RefreshStatusChips();
        }
    }

    private void RefreshTranscriptStats()
    {
        int lineCount = Items.Count;
        int wordCount = 0;
        for (int i = 0; i < lineCount; i++)
            wordCount += Items[i].WordCount;

        TranscriptCountText = lineCount == 1 ? "1 line" : $"{lineCount} lines";
        TranscriptStatsToolTip = $"{TranscriptCountText} · {(wordCount == 1 ? "1 word" : $"{wordCount} words")}";
    }

    private void RefreshStatusChips()
    {
        double ms = _coordinator.LastDecodeMilliseconds;
        string nextLatency = ms > 0.05 ? $"{Math.Max(1, Math.Round(ms)):F0} ms" : "—";
        if (!string.Equals(LatencyText, nextLatency, StringComparison.Ordinal))
            LatencyText = nextLatency;

        string nextVoiceChip;
        if (IsSpeakerModelLoading)
        {
            nextVoiceChip = "WeSpeaker · Loading...";
        }
        else if (IsVoiceDistinctionEnabled && _speakerIdentifier.IsLoaded)
        {
            int count = _coordinator.DiscoveredSpeakerCount;
            nextVoiceChip = count switch
            {
                0 => "WeSpeaker · Ready",
                1 => "WeSpeaker · 1 voice",
                _ => $"WeSpeaker · {count} voices"
            };
        }
        else
        {
            nextVoiceChip = "Voice ID off";
        }

        if (!string.Equals(VoiceIdChipText, nextVoiceChip, StringComparison.Ordinal))
            VoiceIdChipText = nextVoiceChip;

        string sysName = IsSystemEnabled
            ? (_coordinator.ActiveSystemDeviceName ?? "Default Output")
            : "Muted";
        string micName = IsMicEnabled
            ? (_coordinator.ActiveMicrophoneDeviceName ?? "Default Microphone")
            : "Muted";
        string sysDiag = IsSystemEnabled && !string.IsNullOrWhiteSpace(_coordinator.SystemDiagnosticsSummary)
            ? $" ({_coordinator.SystemDiagnosticsSummary})"
            : string.Empty;
        string micDiag = IsMicEnabled && !string.IsNullOrWhiteSpace(_coordinator.MicrophoneDiagnosticsSummary)
            ? $" ({_coordinator.MicrophoneDiagnosticsSummary})"
            : string.Empty;
        string agcState = Settings.EnableVolumeIndependentGain ? "ON" : "OFF";
        long drops = _coordinator.SystemDiscontinuityCount + _coordinator.MicrophoneDiscontinuityCount;
        string tooltipKey = $"{agcState}|{sysName}{sysDiag}|{micName}{micDiag}|{drops}";
        if (!string.Equals(_lastTooltipKey, tooltipKey, StringComparison.Ordinal))
        {
            _lastTooltipKey = tooltipKey;
            string dropNote = drops == 0 ? "0 drops" : $"{drops} hw drops";
            CaptureBackendToolTip = $"WASAPI Direct · Speech AGC {agcState} ({dropNote}){Environment.NewLine}System: {sysName}{sysDiag}{Environment.NewLine}Mic: {micName}{micDiag}{Environment.NewLine}Click to configure audio devices";
        }
    }

    private void OnSourceError(object? sender, (AudioSourceKind Source, string Message) e)
    {
        _ = _dispatcherQueue.TryEnqueue(() =>
        {
            string label = e.Source == AudioSourceKind.System ? "System audio" : "Microphone";
            ShowToast($"{label}: {e.Message}");
        });
    }

    private void OnDefaultDeviceChanged(object? sender, AudioSourceKind kind)
    {
        if (_disposed)
            return;

        bool usesDefault = kind == AudioSourceKind.System
            ? Settings.SystemDeviceId is AudioDeviceInfo.DefaultDeviceId or AudioDeviceInfo.DefaultCommunicationsDeviceId
            : Settings.MicrophoneDeviceId is AudioDeviceInfo.DefaultDeviceId or AudioDeviceInfo.DefaultCommunicationsDeviceId;

        if (!usesDefault)
            return;

        CancellationToken token;
        lock (_deviceDebounceLock)
        {
            if (kind == AudioSourceKind.System)
            {
                _sysDeviceDebounceCts?.Cancel();
                _sysDeviceDebounceCts?.Dispose();
                _sysDeviceDebounceCts = new CancellationTokenSource();
                token = _sysDeviceDebounceCts.Token;
            }
            else
            {
                _micDeviceDebounceCts?.Cancel();
                _micDeviceDebounceCts?.Dispose();
                _micDeviceDebounceCts = new CancellationTokenSource();
                token = _micDeviceDebounceCts.Token;
            }
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, token);
                if (_disposed || token.IsCancellationRequested)
                    return;

                bool useComm = kind == AudioSourceKind.Microphone
                    || Settings.SystemDeviceId == AudioDeviceInfo.DefaultCommunicationsDeviceId;
                string? currentDefaultId = _deviceProvider.GetDefaultDeviceId(kind, communicationsRole: useComm);
                string? activeId = kind == AudioSourceKind.System
                    ? _coordinator.ActiveSystemDeviceId
                    : _coordinator.ActiveMicrophoneDeviceId;

                if (!string.IsNullOrEmpty(currentDefaultId)
                    && string.Equals(currentDefaultId, activeId, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                await EnqueueControlActionAsync(() => _coordinator.RestartSource(kind));
                ShowToast(kind == AudioSourceKind.System ? "Switched to new default output" : "Switched to new default mic");
            }
            catch (OperationCanceledException)
            {
                // Coalesced or shutdown
            }
        }, token);
    }

    private void OnHotkeyPressed(object? sender, HotkeyAction action)
    {
        _ = _dispatcherQueue.TryEnqueue(() =>
        {
            switch (action)
            {
                case HotkeyAction.CopyLastUtterance: CopyLast(); break;
                case HotkeyAction.CopyRecentTranscript: CopyRecent(); break;
                case HotkeyAction.CopyAllTranscript: CopyAll(); break;
                case HotkeyAction.ToggleMicrophone:
                    ToggleMic();
                    ShowToast(IsMicEnabled ? "Mic listening" : "Mic muted");
                    break;
                case HotkeyAction.ToggleSystemAudio:
                    ToggleSystem();
                    ShowToast(IsSystemEnabled ? "System audio listening" : "System audio muted");
                    break;
                case HotkeyAction.PauseResume: TogglePause(); break;
                case HotkeyAction.ClearTranscript: ClearTranscript(); break;
                case HotkeyAction.ToggleVisibility: ToggleVisibilityRequested?.Invoke(this, EventArgs.Empty); break;
                case HotkeyAction.ToggleAutoCopy: ToggleAutoCopy(); break;
            }
        });
    }

    private void RefreshShortcutHints()
    {
        string Find(HotkeyAction action) =>
            Settings.Hotkeys.FirstOrDefault(h => h.Action == action && h.Enabled)?.DisplayGesture ?? "Unbound";

        CopyLastShortcutHint = Find(HotkeyAction.CopyLastUtterance);
        CopyRecentShortcutHint = Find(HotkeyAction.CopyRecentTranscript);
        CopyRecentMenuHeader = $"Copy Recent (Last {Settings.RecentCopyWindowSeconds}s)";
        CopyRecentFooterLabel = $"{Settings.RecentCopyWindowSeconds}s";
        CopyAllShortcutHint = Find(HotkeyAction.CopyAllTranscript);
        ToggleMicShortcutHint = Find(HotkeyAction.ToggleMicrophone);
        ToggleSystemShortcutHint = Find(HotkeyAction.ToggleSystemAudio);
        PauseShortcutHint = Find(HotkeyAction.PauseResume);
        ClearShortcutHint = Find(HotkeyAction.ClearTranscript);
        AutoCopyShortcutHint = Find(HotkeyAction.ToggleAutoCopy);

        OnPropertyChanged(nameof(SystemToggleToolTip));
        OnPropertyChanged(nameof(MicToggleToolTip));
        OnPropertyChanged(nameof(PrimaryCopyToolTip));
        OnPropertyChanged(nameof(AutoCopyToolTip));
        OnPropertyChanged(nameof(ClearToolTip));
        OnPropertyChanged(nameof(PauseToolTip));
        OnPropertyChanged(nameof(EmptyPromptHintText));
    }

    private string BuildListeningStatus()
    {
        if (!IsModelLoaded) return "Model not loaded";
        if (IsPaused) return "Paused";
        return (IsSystemEnabled, IsMicEnabled) switch
        {
            (true, true) => $"Listening to System + Mic · {ActiveModelName}",
            (true, false) => $"Listening to System audio · {ActiveModelName}",
            (false, true) => $"Listening to Microphone · {ActiveModelName}",
            (false, false) => "Both audio sources muted"
        };
    }

    public void SaveSettingsQuietly()
    {
        if (_disposed)
            return;

        try
        {
            string json = _settingsStore.Serialize(Settings);
            _ = _settingsSaveChannel.Writer.TryWrite(json);
        }
        catch
        {
            // Ignore serialization errors during shutdown
        }
    }

    public void SaveSettingsSync()
    {
        try { _settingsStore.Save(Settings); } catch { }
    }

    private void EnqueueControlAction(Action action)
    {
        if (!_disposed)
            _ = _controlChannel.Writer.TryWrite(action);
    }

    private Task EnqueueControlActionAsync(Action action)
    {
        if (_disposed)
            return Task.CompletedTask;

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_controlChannel.Writer.TryWrite(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }))
        {
            tcs.TrySetResult();
        }
        return tcs.Task;
    }

    private async Task RunControlWorkerAsync()
    {
        try
        {
            await foreach (var action in _controlChannel.Reader.ReadAllAsync())
            {
                if (_disposed)
                    break;

                try { action(); } catch { }
            }
        }
        catch
        {
            // Channel completed during teardown
        }
    }

    private async Task RunSettingsSaveWorkerAsync()
    {
        try
        {
            await foreach (string json in _settingsSaveChannel.Reader.ReadAllAsync())
            {
                try { _settingsStore.SaveRawJson(json); } catch { }
            }
        }
        catch
        {
            // Channel completed during teardown
        }
    }

    private async Task RunAutoCopyWorkerAsync()
    {
        try
        {
            await foreach (string text in _autoCopyChannel.Reader.ReadAllAsync())
            {
                if (_disposed)
                    break;

                bool ok = false;
                try { ok = _clipboardService.TryUpdateLiveClipboard(text); } catch { }
                if (ok && !_disposed)
                {
                    _ = _dispatcherQueue.TryEnqueue(() =>
                    {
                        if (IsAutoCopyEnabled)
                            AutoCopyStatusText = "Auto-Copy synced";
                    });
                }
            }
        }
        catch
        {
            // Channel completed during teardown
        }
    }

    public void DisposeSync(int timeoutMs = 900)
    {
        if (_disposed)
            return;

        _disposed = true;
        DetachTimersAndEvents();
        _coordinator.StopCaptureImmediate();

        try
        {
            Task.Run(async () => await _coordinator.DisposeAsync()).Wait(timeoutMs);
        }
        catch
        {
            // Continue deterministic native teardown
        }

        try { _speakerIdentifier.Dispose(); } catch { }
        try { _engine.Dispose(); } catch { }
        _modelLoadGate.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;
        DetachTimersAndEvents();

        await _coordinator.DisposeAsync();
        _speakerIdentifier.Dispose();
        _engine.Dispose();
        _modelLoadGate.Dispose();
    }

    private void DetachTimersAndEvents()
    {
        _meterTimer.Stop();
        _autoCopyTimer.Stop();
        _toastTimer.Stop();

        _controlChannel.Writer.TryComplete();
        _settingsSaveChannel.Writer.TryComplete();
        _autoCopyChannel.Writer.TryComplete();

        try { _modelLoadCts?.Cancel(); } catch { }
        try { _downloadCts?.Cancel(); } catch { }
        try { _downloadCts?.Dispose(); } catch { }
        try { _speakerDownloadCts?.Cancel(); } catch { }
        try { _speakerDownloadCts?.Dispose(); } catch { }
        lock (_deviceDebounceLock)
        {
            try { _sysDeviceDebounceCts?.Cancel(); } catch { }
            try { _sysDeviceDebounceCts?.Dispose(); } catch { }
            try { _micDeviceDebounceCts?.Cancel(); } catch { }
            try { _micDeviceDebounceCts?.Dispose(); } catch { }
        }

        _transcriptStore.PartialUpdated -= OnPartialUpdated;
        _transcriptStore.EntryFinalized -= OnEntryFinalized;
        _transcriptStore.EntryUpdated -= OnEntryUpdated;
        _transcriptStore.PartialCleared -= OnPartialCleared;
        _transcriptStore.Cleared -= OnTranscriptCleared;
        _coordinator.AudioLevelUpdated -= OnAudioLevelUpdated;
        _coordinator.SourceError -= OnSourceError;
        _deviceProvider.DefaultDeviceChanged -= OnDefaultDeviceChanged;
        _hotkeyService.HotkeyPressed -= OnHotkeyPressed;
    }
}
