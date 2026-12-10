using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Eaves.Core.Audio;
using Eaves.Core.Models;
using Eaves.Core.Settings;
using Eaves.Core.Shortcuts;
using Eaves.Core.Transcription;
using Windows.UI;

namespace Eaves.App.ViewModels;

public sealed partial class ModelVariantOption : ObservableObject
{
    public ModelVariantOption(AsrModelDescriptor descriptor, bool isInstalled, bool isActive)
    {
        Descriptor = descriptor;
        IsInstalled = isInstalled;
        IsActive = isActive;
    }

    public AsrModelDescriptor Descriptor { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayText))]
    public partial bool IsInstalled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayText))]
    public partial bool IsActive { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayText))]
    public partial bool HasGpuWeights { get; set; }

    public string DisplayText => IsActive
        ? $"{Descriptor.EffectiveVariantLabel} · Active"
        : (IsInstalled
            ? (HasGpuWeights ? $"{Descriptor.EffectiveVariantLabel} · Installed (GPU)" : $"{Descriptor.EffectiveVariantLabel} · Installed")
            : Descriptor.EffectiveVariantLabel);
}

public sealed partial class ModelItemViewModel : ObservableObject
{
    private readonly Action<StreamingLanguageOption>? _onLanguageChanged;
    private int _selectedVariantIndex;
    private int _selectedStreamingLanguageIndex;

    public ModelItemViewModel(
        AsrModelFamily family,
        string? activeModelId,
        bool isActiveModelLoaded,
        IReadOnlyList<StreamingLanguageOption>? streamingLanguages = null,
        StreamingLanguageOption? initialLanguage = null,
        Action<StreamingLanguageOption>? onLanguageChanged = null)
    {
        Family = family;
        _onLanguageChanged = onLanguageChanged;

        int initialIdx = -1;
        for (int i = 0; i < family.Variants.Count; i++)
        {
            var v = family.Variants[i];
            bool active = !string.IsNullOrEmpty(activeModelId)
                          && string.Equals(v.Id, activeModelId, StringComparison.OrdinalIgnoreCase);
            Variants.Add(new ModelVariantOption(v, isInstalled: active && isActiveModelLoaded, isActive: active));
            if (active)
                initialIdx = i;
        }

        if (initialIdx < 0)
        {
            for (int i = 0; i < family.Variants.Count; i++)
            {
                if (string.Equals(family.Variants[i].Id, family.DefaultVariantId, StringComparison.OrdinalIgnoreCase))
                {
                    initialIdx = i;
                    break;
                }
            }
        }

        _selectedVariantIndex = Math.Max(0, initialIdx);

        if (family.SupportsLanguagePrompt && streamingLanguages is not null)
        {
            foreach (var lang in streamingLanguages)
                StreamingLanguages.Add(lang);

            if (initialLanguage is not null)
            {
                for (int i = 0; i < StreamingLanguages.Count; i++)
                {
                    if (string.Equals(StreamingLanguages[i].Code, initialLanguage.Code, StringComparison.OrdinalIgnoreCase))
                    {
                        _selectedStreamingLanguageIndex = i;
                        break;
                    }
                }
            }
        }
    }

    public AsrModelFamily Family { get; }
    public ObservableCollection<ModelVariantOption> Variants { get; } = [];
    public ObservableCollection<StreamingLanguageOption> StreamingLanguages { get; } = [];

    public ModelVariantOption SelectedVariant => Variants[_selectedVariantIndex];
    public AsrModelDescriptor Descriptor => SelectedVariant.Descriptor;

    public string DisplayName => Family.DisplayName;
    public string VariantSelectorLabel => Family.VariantSelectorLabel;
    public string Tagline => Descriptor.Tagline;
    public string Description => Descriptor.Description;
    public string SizeText => Descriptor.FormattedSize;
    public string LatencyBadge => Descriptor.LatencyBadge;
    public string PunctuationBadge => Descriptor.HasNativePunctuationAndCasing ? "Native Punctuation" : "Smart Case";
    public string HuggingFaceRepoId => Descriptor.HuggingFaceRepoId;
    public string HuggingFaceUrl => Descriptor.HuggingFaceUrl;
    public Visibility HuggingFaceVisibility => string.IsNullOrWhiteSpace(Descriptor.HuggingFaceRepoId)
        ? Visibility.Collapsed
        : Visibility.Visible;

    public Visibility VariantSelectorVisibility => Family.HasMultipleVariants ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LanguagePickerVisibility => Family.SupportsLanguagePrompt ? Visibility.Visible : Visibility.Collapsed;
    public Visibility InlineOptionsVisibility =>
        (Family.HasMultipleVariants || Family.SupportsLanguagePrompt) ? Visibility.Visible : Visibility.Collapsed;

    public int SelectedVariantIndex
    {
        get => _selectedVariantIndex;
        set
        {
            if (value >= 0 && value < Variants.Count && _selectedVariantIndex != value)
            {
                _selectedVariantIndex = value;
                NotifySelectedVariantPropertiesChanged();
            }
        }
    }

    public int SelectedStreamingLanguageIndex
    {
        get => _selectedStreamingLanguageIndex;
        set
        {
            if (value >= 0 && value < StreamingLanguages.Count && _selectedStreamingLanguageIndex != value)
            {
                _selectedStreamingLanguageIndex = value;
                OnPropertyChanged();
                _onLanguageChanged?.Invoke(StreamingLanguages[value]);
            }
        }
    }

    public bool IsInstalled => SelectedVariant.IsInstalled;
    public bool IsSelected => SelectedVariant.IsActive;
    public Visibility GpuBadgeVisibility => SelectedVariant.HasGpuWeights ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanActivate))]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    [NotifyPropertyChangedFor(nameof(CanChangeVariant))]
    [NotifyPropertyChangedFor(nameof(BusyVisibility))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty] public partial double DownloadPercent { get; set; }
    [ObservableProperty] public partial string StatusLabel { get; set; } = string.Empty;

    public bool CanChangeVariant => !IsBusy;
    public bool CanActivate => !IsBusy && !IsSelected;
    public bool CanDelete => IsInstalled && !IsSelected && !IsBusy;
    public string ActionLabel => IsSelected ? "Active ✓" : (IsInstalled ? "Use" : "Download");
    public Visibility BusyVisibility => IsBusy ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DeleteVisibility => IsInstalled ? Visibility.Visible : Visibility.Collapsed;

    public void UpdateInstalledStates(IReadOnlyDictionary<string, bool> installedById, IReadOnlyDictionary<string, bool>? gpuById = null)
    {
        foreach (var v in Variants)
        {
            if (installedById.TryGetValue(v.Descriptor.Id, out bool installed))
                v.IsInstalled = installed;
            if (gpuById is not null && gpuById.TryGetValue(v.Descriptor.Id, out bool hasGpu))
                v.HasGpuWeights = hasGpu;
        }
        NotifySelectedVariantPropertiesChanged();
    }

    public void SetVariantInstalled(string modelId, bool installed, bool? hasGpu = null)
    {
        foreach (var v in Variants)
        {
            if (string.Equals(v.Descriptor.Id, modelId, StringComparison.OrdinalIgnoreCase))
            {
                v.IsInstalled = installed;
                if (hasGpu.HasValue)
                    v.HasGpuWeights = hasGpu.Value;
                else if (!installed)
                    v.HasGpuWeights = false;
            }
        }
        NotifySelectedVariantPropertiesChanged();
    }

    public void UpdateActiveModelId(string? activeModelId)
    {
        foreach (var v in Variants)
        {
            v.IsActive = !string.IsNullOrEmpty(activeModelId)
                         && string.Equals(v.Descriptor.Id, activeModelId, StringComparison.OrdinalIgnoreCase);
        }
        NotifySelectedVariantPropertiesChanged();
    }

    private void NotifySelectedVariantPropertiesChanged()
    {
        OnPropertyChanged(nameof(SelectedVariantIndex));
        OnPropertyChanged(nameof(SelectedVariant));
        OnPropertyChanged(nameof(Descriptor));
        OnPropertyChanged(nameof(Tagline));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(LatencyBadge));
        OnPropertyChanged(nameof(PunctuationBadge));
        OnPropertyChanged(nameof(HuggingFaceRepoId));
        OnPropertyChanged(nameof(HuggingFaceUrl));
        OnPropertyChanged(nameof(HuggingFaceVisibility));
        OnPropertyChanged(nameof(IsInstalled));
        OnPropertyChanged(nameof(IsSelected));
        OnPropertyChanged(nameof(GpuBadgeVisibility));
        OnPropertyChanged(nameof(CanActivate));
        OnPropertyChanged(nameof(CanDelete));
        OnPropertyChanged(nameof(ActionLabel));
        OnPropertyChanged(nameof(DeleteVisibility));
    }
}

public sealed partial class HotkeyItemViewModel : ObservableObject
{
    private static SolidColorBrush? _okBrush;
    private static SolidColorBrush? _errBrush;

    public HotkeyItemViewModel(HotkeyBinding binding, HotkeyRegistrationResult? status)
    {
        Action = binding.Action;
        ActionName = HotkeyBinding.ActionDisplayName(binding.Action);
        Modifiers = binding.Modifiers;
        VirtualKey = binding.VirtualKey;
        Enabled = binding.Enabled;
        ApplyStatus(status);
    }

    public HotkeyAction Action { get; }
    public string ActionName { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GestureText))]
    public partial HotkeyModifiers Modifiers { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GestureText))]
    public partial uint VirtualKey { get; set; }

    [ObservableProperty]
    public partial bool Enabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GestureText))]
    public partial bool IsCapturing { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusForegroundBrush))]
    public partial bool HasError { get; set; }

    public string GestureText => IsCapturing
        ? "Press key combo..."
        : HotkeyBinding.FormatGesture(Modifiers, VirtualKey);

    public SolidColorBrush StatusForegroundBrush => HasError
        ? (_errBrush ??= new SolidColorBrush(Color.FromArgb(255, 248, 113, 113)))
        : (_okBrush ??= new SolidColorBrush(Color.FromArgb(255, 52, 211, 153)));

    public HotkeyBinding ToBinding() => new(Action, Modifiers, VirtualKey, Enabled);

    public void ApplyStatus(HotkeyRegistrationResult? status)
    {
        if (status is null || status.Succeeded)
        {
            HasError = false;
            StatusMessage = !Enabled
                ? "Disabled"
                : string.IsNullOrWhiteSpace(status?.ErrorMessage) ? "Active" : status.ErrorMessage;
        }
        else
        {
            HasError = true;
            StatusMessage = status.ErrorMessage ?? "Conflict";
        }
    }
}

public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _mainVm;
    private readonly ModelManager _modelManager;
    private readonly IAudioDeviceProvider _deviceProvider;
    private readonly DispatcherQueue _dispatcherQueue;
    private bool _disposed;

    public SettingsViewModel(
        MainViewModel mainVm,
        ModelManager modelManager,
        IAudioDeviceProvider deviceProvider,
        DispatcherQueue dispatcherQueue)
    {
        _mainVm = mainVm;
        _modelManager = modelManager;
        _deviceProvider = deviceProvider;
        _dispatcherQueue = dispatcherQueue;

        var s = mainVm.Settings;
        SelectedTheme = s.Theme;
        SelectedBackdrop = s.Backdrop;
        CaptionFontSize = s.CaptionFontSize;
        WindowOpacity = s.WindowOpacity;
        ShowSourceBadges = s.ShowSourceBadges;
        IncludeLabelsWhenCopying = s.IncludeLabelsWhenCopying;
        QuoteUtterancesWhenCopying = s.QuoteUtterancesWhenCopying;
        IncludeTimestampsWhenCopying = s.IncludeTimestampsWhenCopying;
        SelectedCopyMode = s.CopyMode;
        DistinguishSystemSpeakers = s.DistinguishSystemSpeakers;
        SpeakerSimilarityThreshold = s.SpeakerSimilarityThreshold;
        EnableVolumeIndependentGain = s.EnableVolumeIndependentGain;
        RecentCopyWindowSeconds = s.RecentCopyWindowSeconds;
        EndpointTrailingSilence = s.EndpointTrailingSilenceSeconds;
        MicIdleGateSensitivity = s.MicIdleGateSensitivity;
        InferenceThreads = s.InferenceThreads;
        SelectedComputeDevice = s.ComputeDevice;
        MinimizeToTrayOnClose = s.MinimizeToTrayOnClose;
        CustomModelDirectory = s.CustomModelDirectory ?? string.Empty;
        SelectedStreamingLanguage = AsrModelCatalog.FindLanguageOrDefault(s.StreamingLanguage);

        ModelsDirectoryPath = _modelManager.ModelsRootDirectory;
        SpeakerModelInfoText = $"{SpeakerModelDescriptor.Default.DisplayName} · {SpeakerModelDescriptor.Default.FormattedSize}";

        SeedModels();
        SeedDefaultDevices();
        LoadHotkeys();

        _deviceProvider.DevicesChanged += OnDevicesChanged;
        _ = RefreshInitialStateAsync();
    }

    private void OnDevicesChanged(object? sender, EventArgs e)
    {
        if (_disposed)
            return;

        _ = RefreshDevicesAsync();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _deviceProvider.DevicesChanged -= OnDevicesChanged;
    }

    public string ModelsDirectoryPath { get; }
    public ObservableCollection<ModelItemViewModel> Models { get; } = [];
    public ObservableCollection<AudioDeviceInfo> SystemDevices { get; } = [];
    public ObservableCollection<AudioDeviceInfo> MicrophoneDevices { get; } = [];
    public ObservableCollection<HotkeyItemViewModel> Hotkeys { get; } = [];

    public IReadOnlyList<CopyActionMode> CopyModeOptions { get; } =
    [
        CopyActionMode.CopyAndClear,
        CopyActionMode.CopyAndResume,
        CopyActionMode.AutoCopy
    ];
    public ObservableCollection<string> CopyModeOptionLabels { get; } =
    [
        "Copy & Clear (Default)",
        "Copy & Resume (Checkpoint)",
        "Auto-Copy (Live Clipboard · no Win+V clutter)"
    ];
    public IReadOnlyList<AppThemePreference> ThemeOptions { get; } = Enum.GetValues<AppThemePreference>();
    public ObservableCollection<string> ThemeOptionLabels { get; } = ["System", "Dark", "Light"];
    public IReadOnlyList<WindowBackdropPreference> BackdropOptions { get; } = Enum.GetValues<WindowBackdropPreference>();
    public ObservableCollection<string> BackdropOptionLabels { get; } = ["Acrylic", "Mica", "Solid"];
    public IReadOnlyList<int> ThreadOptions { get; } = [0, 1, 2, 4, 6, 8];
    public ObservableCollection<string> ThreadOptionLabels { get; } = ["0 (Auto)", "1", "2", "4", "6", "8"];
    public IReadOnlyList<ComputeDevicePreference> ComputeDeviceOptions { get; } =
    [
        ComputeDevicePreference.Auto,
        ComputeDevicePreference.Cpu,
        ComputeDevicePreference.Cuda
    ];
    public ObservableCollection<string> ComputeDeviceOptionLabels { get; } =
    [
        "Auto (CUDA GPU if ready)",
        "CPU only",
        "NVIDIA CUDA (GPU)"
    ];

    public int SelectedSystemDeviceIndex
    {
        get => SelectedSystemDevice is not null ? Math.Max(0, SystemDevices.IndexOf(SelectedSystemDevice)) : -1;
        set
        {
            if (value >= 0 && value < SystemDevices.Count && !ReferenceEquals(SelectedSystemDevice, SystemDevices[value]))
            {
                SelectedSystemDevice = SystemDevices[value];
                OnPropertyChanged();
            }
        }
    }

    public int SelectedMicrophoneDeviceIndex
    {
        get => SelectedMicrophoneDevice is not null ? Math.Max(0, MicrophoneDevices.IndexOf(SelectedMicrophoneDevice)) : -1;
        set
        {
            if (value >= 0 && value < MicrophoneDevices.Count && !ReferenceEquals(SelectedMicrophoneDevice, MicrophoneDevices[value]))
            {
                SelectedMicrophoneDevice = MicrophoneDevices[value];
                OnPropertyChanged();
            }
        }
    }

    public int SelectedThemeIndex
    {
        get => Math.Max(0, IndexOf(ThemeOptions, SelectedTheme));
        set
        {
            if (value >= 0 && value < ThemeOptions.Count && SelectedTheme != ThemeOptions[value])
            {
                SelectedTheme = ThemeOptions[value];
                OnPropertyChanged();
            }
        }
    }

    public int SelectedBackdropIndex
    {
        get => Math.Max(0, IndexOf(BackdropOptions, SelectedBackdrop));
        set
        {
            if (value >= 0 && value < BackdropOptions.Count && SelectedBackdrop != BackdropOptions[value])
            {
                SelectedBackdrop = BackdropOptions[value];
                OnPropertyChanged();
            }
        }
    }

    public int SelectedThreadIndex
    {
        get => Math.Max(0, IndexOf(ThreadOptions, InferenceThreads));
        set
        {
            if (value >= 0 && value < ThreadOptions.Count && InferenceThreads != ThreadOptions[value])
            {
                InferenceThreads = ThreadOptions[value];
                OnPropertyChanged();
            }
        }
    }

    public int SelectedComputeDeviceIndex
    {
        get => Math.Max(0, IndexOf(ComputeDeviceOptions, SelectedComputeDevice));
        set
        {
            if (value >= 0 && value < ComputeDeviceOptions.Count && SelectedComputeDevice != ComputeDeviceOptions[value])
            {
                SelectedComputeDevice = ComputeDeviceOptions[value];
                OnPropertyChanged();
            }
        }
    }

    private static int IndexOf<T>(IReadOnlyList<T> list, T item)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (EqualityComparer<T>.Default.Equals(list[i], item))
                return i;
        }
        return -1;
    }

    [ObservableProperty] public partial StreamingLanguageOption SelectedStreamingLanguage { get; set; } = AsrModelCatalog.StreamingLanguages[0];
    [ObservableProperty] public partial AudioDeviceInfo? SelectedSystemDevice { get; set; }
    [ObservableProperty] public partial AudioDeviceInfo? SelectedMicrophoneDevice { get; set; }
    [ObservableProperty] public partial AppThemePreference SelectedTheme { get; set; }
    [ObservableProperty] public partial WindowBackdropPreference SelectedBackdrop { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CaptionFontSizeLabel))]
    public partial double CaptionFontSize { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowOpacityLabel))]
    public partial double WindowOpacity { get; set; }

    [ObservableProperty] public partial bool ShowSourceBadges { get; set; }
    [ObservableProperty] public partial bool IncludeLabelsWhenCopying { get; set; }
    [ObservableProperty] public partial bool QuoteUtterancesWhenCopying { get; set; }
    [ObservableProperty] public partial bool IncludeTimestampsWhenCopying { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedCopyModeIndex))]
    public partial CopyActionMode SelectedCopyMode { get; set; } = CopyActionMode.CopyAndClear;

    public int SelectedCopyModeIndex
    {
        get
        {
            for (int i = 0; i < CopyModeOptions.Count; i++)
            {
                if (CopyModeOptions[i] == SelectedCopyMode)
                    return i;
            }
            return 0;
        }
        set
        {
            if (value >= 0 && value < CopyModeOptions.Count && SelectedCopyMode != CopyModeOptions[value])
                SelectedCopyMode = CopyModeOptions[value];
        }
    }

    [ObservableProperty] public partial bool DistinguishSystemSpeakers { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpeakerSensitivityLabel))]
    public partial double SpeakerSimilarityThreshold { get; set; }

    [ObservableProperty] public partial bool EnableVolumeIndependentGain { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecentCopyWindowLabel))]
    public partial double RecentCopyWindowSeconds { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EndpointTrailingSilenceLabel))]
    public partial double EndpointTrailingSilence { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MicIdleGateSensitivityLabel))]
    public partial double MicIdleGateSensitivity { get; set; }

    [ObservableProperty] public partial int InferenceThreads { get; set; }
    [ObservableProperty] public partial ComputeDevicePreference SelectedComputeDevice { get; set; }
    [ObservableProperty] public partial string ComputeRuntimeStatusText { get; set; } = "Checking compute runtime...";
    [ObservableProperty] public partial bool MinimizeToTrayOnClose { get; set; }
    [ObservableProperty] public partial string CustomModelDirectory { get; set; } = string.Empty;
    [ObservableProperty] public partial string StatusNote { get; set; } = string.Empty;
    [ObservableProperty] public partial string SpeakerModelInfoText { get; set; } = string.Empty;

    public string EndpointTrailingSilenceLabel => $"{EndpointTrailingSilence:F2}s";
    public string MicIdleGateSensitivityLabel => MicIdleGateSensitivity switch
    {
        <= 0.01 => "Off",
        < 0.35 => $"{MicIdleGateSensitivity:F2} · Light",
        < 0.65 => $"{MicIdleGateSensitivity:F2} · Balanced",
        < 0.85 => $"{MicIdleGateSensitivity:F2} · Strict",
        _ => $"{MicIdleGateSensitivity:F2} · Max"
    };
    public string MicIdleGateHintText => _mainVm.IsMicNeuralVadActive
        ? "Silero neural voice gate active — ignores keystrokes, clicks & room hum while entering MIC IDLE faster (0 = Off)."
        : "Adaptive energy mic gate — higher values enter MIC IDLE faster and ignore more room noise (0 = Off).";
    public string SpeakerSensitivityLabel => $"{SpeakerSimilarityThreshold:F2}";
    public string RecentCopyWindowLabel => $"{(int)Math.Round(RecentCopyWindowSeconds)}s";
    public string CaptionFontSizeLabel => $"{CaptionFontSize:F1} pt";
    public string WindowOpacityLabel => $"{WindowOpacity:P0}";

    private void SeedModels()
    {
        Models.Clear();
        string? activeModelId = string.IsNullOrWhiteSpace(_mainVm.Settings.CustomModelDirectory)
            ? _mainVm.Settings.SelectedModelId
            : null;
        foreach (var family in AsrModelCatalog.Families)
        {
            Models.Add(new ModelItemViewModel(
                family,
                activeModelId: activeModelId,
                isActiveModelLoaded: _mainVm.IsModelLoaded,
                streamingLanguages: family.SupportsLanguagePrompt ? AsrModelCatalog.StreamingLanguages : null,
                initialLanguage: SelectedStreamingLanguage,
                onLanguageChanged: family.SupportsLanguagePrompt
                    ? lang => SelectedStreamingLanguage = lang
                    : null));
        }
    }

    private void SeedDefaultDevices()
    {
        SystemDevices.Clear();
        SystemDevices.Add(AudioDeviceInfo.SystemDefault(AudioSourceKind.System));
        SystemDevices.Add(AudioDeviceInfo.CommunicationsDefault(AudioSourceKind.System));

        MicrophoneDevices.Clear();
        MicrophoneDevices.Add(AudioDeviceInfo.SystemDefault(AudioSourceKind.Microphone));

        SelectedSystemDevice = SystemDevices.FirstOrDefault(d => d.Id == _mainVm.Settings.SystemDeviceId)
                               ?? SystemDevices.FirstOrDefault();
        SelectedMicrophoneDevice = MicrophoneDevices.FirstOrDefault(d => d.Id == _mainVm.Settings.MicrophoneDeviceId)
                                   ?? MicrophoneDevices.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedSystemDeviceIndex));
        OnPropertyChanged(nameof(SelectedMicrophoneDeviceIndex));
    }

    private async Task RefreshInitialStateAsync()
    {
        var modelTask = Task.Run(() =>
        {
            var installedById = new Dictionary<string, bool>(AsrModelCatalog.All.Count, StringComparer.OrdinalIgnoreCase);
            var gpuById = new Dictionary<string, bool>(AsrModelCatalog.All.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var model in AsrModelCatalog.All)
            {
                var resolved = _modelManager.ResolveInstalledModel(model);
                installedById[model.Id] = resolved is not null;
                gpuById[model.Id] = resolved?.HasGpuWeights == true;
            }
            bool speakerInstalled = _modelManager.IsSpeakerModelInstalled();
            bool cudaReady = ComputeRuntimeHelper.IsCudaRuntimeAvailable();
            return (installedById, gpuById, speakerInstalled, cudaReady);
        });

        var devicesTask = RefreshDevicesAsync();

        try
        {
            var (installedById, gpuById, speakerInstalled, cudaReady) = await modelTask;
            if (!_disposed)
            {
                _ = _dispatcherQueue.TryEnqueue(() =>
                {
                    if (_disposed) return;
                    foreach (var m in Models)
                        m.UpdateInstalledStates(installedById, gpuById);

                    ComputeRuntimeStatusText = cudaReady
                        ? "NVIDIA CUDA 12 + cuDNN 9 ready · Uses FP16 weights on GPU (~1.4 GB VRAM); auto-falls back to CPU for INT8-only models."
                        : "CUDA runtime not installed · Running on CPU.";

                    SpeakerModelInfoText = speakerInstalled
                        ? $"{SpeakerModelDescriptor.Default.DisplayName} · Installed"
                        : $"{SpeakerModelDescriptor.Default.DisplayName} · {SpeakerModelDescriptor.Default.FormattedSize} (auto-downloads when enabled)";
                });
            }
        }
        catch
        {
            // Ignore transient IO failures during dialog close
        }

        try { await devicesTask; } catch { }
    }

    [RelayCommand]
    private async Task RefreshDevicesAsync()
    {
        if (_disposed)
            return;

        IReadOnlyList<AudioDeviceInfo> sysList;
        IReadOnlyList<AudioDeviceInfo> micList;
        try
        {
            (sysList, micList) = await Task.Run(() =>
                (_deviceProvider.GetDevices(AudioSourceKind.System),
                 _deviceProvider.GetDevices(AudioSourceKind.Microphone)));
        }
        catch
        {
            return;
        }

        if (_disposed)
            return;

        _ = _dispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed) return;

            string desiredSysId = SelectedSystemDevice?.Id ?? _mainVm.Settings.SystemDeviceId;
            string desiredMicId = SelectedMicrophoneDevice?.Id ?? _mainVm.Settings.MicrophoneDeviceId;

            SystemDevices.Clear();
            foreach (var dev in sysList)
                SystemDevices.Add(dev);

            MicrophoneDevices.Clear();
            foreach (var dev in micList)
                MicrophoneDevices.Add(dev);

            SelectedSystemDevice = SystemDevices.FirstOrDefault(d => d.Id == desiredSysId)
                                   ?? SystemDevices.FirstOrDefault();
            SelectedMicrophoneDevice = MicrophoneDevices.FirstOrDefault(d => d.Id == desiredMicId)
                                       ?? MicrophoneDevices.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedSystemDeviceIndex));
            OnPropertyChanged(nameof(SelectedMicrophoneDeviceIndex));
        });
    }

    private void LoadHotkeys()
    {
        Hotkeys.Clear();
        var statusMap = _mainVm.LastHotkeyResults.ToDictionary(r => r.Action);
        foreach (var binding in _mainVm.Settings.Hotkeys)
        {
            statusMap.TryGetValue(binding.Action, out var status);
            Hotkeys.Add(new HotkeyItemViewModel(binding, status));
        }
    }

    [RelayCommand]
    public async Task SelectOrDownloadModelAsync(ModelItemViewModel? item)
    {
        if (item is null || item.IsBusy)
            return;

        var variant = item.SelectedVariant;
        var descriptor = variant.Descriptor;

        item.IsBusy = true;
        item.StatusLabel = variant.IsInstalled ? "Loading..." : "Downloading...";

        try
        {
            if (!variant.IsInstalled)
            {
                var progress = new Progress<ModelDownloadProgress>(p =>
                {
                    item.DownloadPercent = p.Phase == ModelDownloadPhase.Downloading ? p.Fraction * 100.0 : 100.0;
                    item.StatusLabel = p.StatusText;
                });

                await _modelManager.DownloadAndInstallAsync(descriptor, progress);
                item.SetVariantInstalled(descriptor.Id, true);
            }

            CustomModelDirectory = string.Empty;
            _mainVm.Settings.StreamingLanguage = SelectedStreamingLanguage.Code;
            await _mainVm.SwitchModelAsync(descriptor);

            if (_mainVm.IsModelLoaded)
            {
                foreach (var m in Models)
                    m.UpdateActiveModelId(descriptor.Id);

                StatusNote = $"Active model: {descriptor.DisplayName}";
            }
            else
            {
                StatusNote = string.IsNullOrWhiteSpace(_mainVm.ErrorBanner)
                    ? $"Could not activate {descriptor.DisplayName}"
                    : _mainVm.ErrorBanner;
            }
        }
        catch (Exception ex)
        {
            StatusNote = $"Model error: {ex.Message}";
        }
        finally
        {
            item.IsBusy = false;
            item.StatusLabel = string.Empty;
        }
    }

    [RelayCommand]
    public async Task DeleteModelAsync(ModelItemViewModel? item)
    {
        if (item is null || item.IsBusy)
            return;

        var variant = item.SelectedVariant;
        if (!variant.IsInstalled || variant.IsActive)
            return;

        var descriptor = variant.Descriptor;
        item.IsBusy = true;
        item.StatusLabel = "Deleting...";
        try
        {
            await Task.Run(() => _modelManager.DeleteModel(descriptor));
            item.SetVariantInstalled(descriptor.Id, false);
            StatusNote = $"Deleted {descriptor.DisplayName}";
        }
        catch (Exception ex)
        {
            StatusNote = $"Could not delete: {ex.Message}";
        }
        finally
        {
            item.IsBusy = false;
            item.StatusLabel = string.Empty;
        }
    }

    [RelayCommand]
    private async Task LoadCustomModelAsync()
    {
        string dir = CustomModelDirectory;
        if (string.IsNullOrWhiteSpace(dir))
            return;

        var detected = await Task.Run(() => ModelManager.TryDetectCustomModel(dir));
        if (detected is null)
        {
            StatusNote = "No valid Sherpa-ONNX streaming model (tokens.txt + .onnx) found in that folder.";
            return;
        }

        _mainVm.Settings.CustomModelDirectory = dir.Trim();
        _mainVm.SaveSettingsQuietly();

        foreach (var m in Models)
            m.UpdateActiveModelId(null);

        await _mainVm.LoadModelFilesAsync(detected);
        StatusNote = $"Loaded custom model: {detected.DisplayName}";
    }

    [RelayCommand]
    public void BeginHotkeyCapture(HotkeyItemViewModel? item)
    {
        foreach (var hk in Hotkeys)
            hk.IsCapturing = ReferenceEquals(hk, item);
    }

    public async Task CompleteHotkeyCaptureAsync(HotkeyItemViewModel item, HotkeyModifiers modifiers, uint virtualKey)
    {
        item.Modifiers = modifiers;
        item.VirtualKey = virtualKey;
        item.Enabled = true;
        item.IsCapturing = false;
        await ApplyAllAsync(reloadModel: false, restartAudio: false);
    }

    [RelayCommand]
    private async Task ResetHotkeysAsync()
    {
        _mainVm.Settings.Hotkeys = [.. HotkeyBinding.CreateDefaults()];
        await _mainVm.ApplySettingsUpdateAsync(reloadModel: false, restartAudio: false);
        LoadHotkeys();
        StatusNote = "Shortcuts reset to defaults";
    }

    [RelayCommand]
    private void ResetDetectedVoices()
    {
        _mainVm.ResetDetectedVoicesCommand.Execute(null);
        StatusNote = "Speaker profiles reset (next voice starts at Speaker 1)";
    }

    [RelayCommand]
    private async Task ApplyChangesAsync()
    {
        var s = _mainVm.Settings;
        bool reloadModel = s.InferenceThreads != InferenceThreads
                           || s.ComputeDevice != SelectedComputeDevice
                           || Math.Abs(s.EndpointTrailingSilenceSeconds - (float)EndpointTrailingSilence) > 0.01f;
        bool restartAudio = (SelectedSystemDevice is not null && s.SystemDeviceId != SelectedSystemDevice.Id)
                            || (SelectedMicrophoneDevice is not null && s.MicrophoneDeviceId != SelectedMicrophoneDevice.Id);

        await ApplyAllAsync(reloadModel, restartAudio);
        StatusNote = "Settings saved";
    }

    private async Task ApplyAllAsync(bool reloadModel, bool restartAudio)
    {
        var s = _mainVm.Settings;
        s.Theme = SelectedTheme;
        s.Backdrop = SelectedBackdrop;
        s.CaptionFontSize = CaptionFontSize;
        s.WindowOpacity = WindowOpacity;
        s.ShowSourceBadges = ShowSourceBadges;
        s.IncludeLabelsWhenCopying = IncludeLabelsWhenCopying;
        s.QuoteUtterancesWhenCopying = QuoteUtterancesWhenCopying;
        s.IncludeTimestampsWhenCopying = IncludeTimestampsWhenCopying;
        s.CopyMode = SelectedCopyMode;
        s.AutoCopyEnabled = SelectedCopyMode == CopyActionMode.AutoCopy;
        s.DistinguishSystemSpeakers = DistinguishSystemSpeakers;
        s.SpeakerSimilarityThreshold = (float)SpeakerSimilarityThreshold;
        s.EnableVolumeIndependentGain = EnableVolumeIndependentGain;
        s.RecentCopyWindowSeconds = (int)Math.Round(RecentCopyWindowSeconds);
        s.EndpointTrailingSilenceSeconds = (float)EndpointTrailingSilence;
        s.MicIdleGateSensitivity = (float)MicIdleGateSensitivity;
        s.InferenceThreads = InferenceThreads;
        s.ComputeDevice = SelectedComputeDevice;
        s.MinimizeToTrayOnClose = MinimizeToTrayOnClose;
        s.StreamingLanguage = SelectedStreamingLanguage.Code;

        if (SelectedSystemDevice is not null)
            s.SystemDeviceId = SelectedSystemDevice.Id;
        if (SelectedMicrophoneDevice is not null)
            s.MicrophoneDeviceId = SelectedMicrophoneDevice.Id;

        s.Hotkeys = Hotkeys.Select(h => h.ToBinding()).ToList();

        await _mainVm.ApplySettingsUpdateAsync(reloadModel, restartAudio);

        var statusMap = _mainVm.LastHotkeyResults.ToDictionary(r => r.Action);
        foreach (var hk in Hotkeys)
        {
            statusMap.TryGetValue(hk.Action, out var status);
            hk.ApplyStatus(status);
        }
    }
}
