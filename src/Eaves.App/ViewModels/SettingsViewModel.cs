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
using Windows.UI;

namespace Eaves.App.ViewModels;

public sealed partial class ModelItemViewModel : ObservableObject
{
    public ModelItemViewModel(AsrModelDescriptor descriptor, bool isInstalled, bool isSelected)
    {
        Descriptor = descriptor;
        IsInstalled = isInstalled;
        IsSelected = isSelected;
    }

    public AsrModelDescriptor Descriptor { get; }
    public string DisplayName => Descriptor.DisplayName;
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

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanActivate))]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    [NotifyPropertyChangedFor(nameof(ActionLabel))]
    [NotifyPropertyChangedFor(nameof(DeleteVisibility))]
    public partial bool IsInstalled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanActivate))]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    [NotifyPropertyChangedFor(nameof(ActionLabel))]
    public partial bool IsSelected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanActivate))]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    [NotifyPropertyChangedFor(nameof(BusyVisibility))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty] public partial double DownloadPercent { get; set; }
    [ObservableProperty] public partial string StatusLabel { get; set; } = string.Empty;

    public bool CanActivate => !IsBusy && !IsSelected;
    public bool CanDelete => IsInstalled && !IsSelected && !IsBusy;
    public string ActionLabel => IsSelected ? "Active ✓" : (IsInstalled ? "Use" : "Download");
    public Visibility BusyVisibility => IsBusy ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DeleteVisibility => IsInstalled ? Visibility.Visible : Visibility.Collapsed;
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
        AutoCopyEnabled = s.AutoCopyEnabled;
        DistinguishSystemSpeakers = s.DistinguishSystemSpeakers;
        SpeakerSimilarityThreshold = s.SpeakerSimilarityThreshold;
        EnableVolumeIndependentGain = s.EnableVolumeIndependentGain;
        RecentCopyWindowSeconds = s.RecentCopyWindowSeconds;
        EndpointTrailingSilence = s.EndpointTrailingSilenceSeconds;
        InferenceThreads = s.InferenceThreads;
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
    public ObservableCollection<StreamingLanguageOption> StreamingLanguages { get; } = new(AsrModelCatalog.StreamingLanguages);
    public ObservableCollection<AudioDeviceInfo> SystemDevices { get; } = [];
    public ObservableCollection<AudioDeviceInfo> MicrophoneDevices { get; } = [];
    public ObservableCollection<HotkeyItemViewModel> Hotkeys { get; } = [];

    public IReadOnlyList<AppThemePreference> ThemeOptions { get; } = Enum.GetValues<AppThemePreference>();
    public ObservableCollection<string> ThemeOptionLabels { get; } = ["System", "Dark", "Light"];
    public IReadOnlyList<WindowBackdropPreference> BackdropOptions { get; } = Enum.GetValues<WindowBackdropPreference>();
    public ObservableCollection<string> BackdropOptionLabels { get; } = ["Acrylic", "Mica", "Solid"];
    public IReadOnlyList<int> ThreadOptions { get; } = [0, 1, 2, 4, 6, 8];
    public ObservableCollection<string> ThreadOptionLabels { get; } = ["0 (Auto)", "1", "2", "4", "6", "8"];

    public int SelectedStreamingLanguageIndex
    {
        get
        {
            for (int i = 0; i < StreamingLanguages.Count; i++)
            {
                if (string.Equals(StreamingLanguages[i].Code, SelectedStreamingLanguage.Code, StringComparison.OrdinalIgnoreCase))
                    return i;
            }
            return 0;
        }
        set
        {
            if (value >= 0 && value < StreamingLanguages.Count && !ReferenceEquals(SelectedStreamingLanguage, StreamingLanguages[value]))
            {
                SelectedStreamingLanguage = StreamingLanguages[value];
                OnPropertyChanged();
            }
        }
    }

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
    [ObservableProperty] public partial bool AutoCopyEnabled { get; set; }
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

    [ObservableProperty] public partial int InferenceThreads { get; set; }
    [ObservableProperty] public partial bool MinimizeToTrayOnClose { get; set; }
    [ObservableProperty] public partial string CustomModelDirectory { get; set; } = string.Empty;
    [ObservableProperty] public partial string StatusNote { get; set; } = string.Empty;
    [ObservableProperty] public partial string SpeakerModelInfoText { get; set; } = string.Empty;

    public string EndpointTrailingSilenceLabel => $"{EndpointTrailingSilence:F2}s";
    public string SpeakerSensitivityLabel => $"{SpeakerSimilarityThreshold:F2}";
    public string RecentCopyWindowLabel => $"{(int)Math.Round(RecentCopyWindowSeconds)}s";
    public string CaptionFontSizeLabel => $"{CaptionFontSize:F1} pt";
    public string WindowOpacityLabel => $"{WindowOpacity:P0}";

    private void SeedModels()
    {
        Models.Clear();
        string selectedId = _mainVm.Settings.SelectedModelId;
        foreach (var desc in AsrModelCatalog.All)
        {
            bool selected = string.IsNullOrWhiteSpace(_mainVm.Settings.CustomModelDirectory)
                            && string.Equals(desc.Id, selectedId, StringComparison.OrdinalIgnoreCase);
            Models.Add(new ModelItemViewModel(desc, isInstalled: selected && _mainVm.IsModelLoaded, isSelected: selected));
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
            var installedMap = new bool[AsrModelCatalog.All.Count];
            for (int i = 0; i < AsrModelCatalog.All.Count; i++)
                installedMap[i] = _modelManager.IsModelInstalled(AsrModelCatalog.All[i]);
            bool speakerInstalled = _modelManager.IsSpeakerModelInstalled();
            return (installedMap, speakerInstalled);
        });

        var devicesTask = RefreshDevicesAsync();

        try
        {
            var (installedMap, speakerInstalled) = await modelTask;
            if (!_disposed)
            {
                _ = _dispatcherQueue.TryEnqueue(() =>
                {
                    if (_disposed) return;
                    for (int i = 0; i < Math.Min(installedMap.Length, Models.Count); i++)
                        Models[i].IsInstalled = installedMap[i];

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

        item.IsBusy = true;
        item.StatusLabel = item.IsInstalled ? "Loading..." : "Downloading...";

        try
        {
            if (!item.IsInstalled)
            {
                var progress = new Progress<ModelDownloadProgress>(p =>
                {
                    item.DownloadPercent = p.Phase == ModelDownloadPhase.Downloading ? p.Fraction * 100.0 : 100.0;
                    item.StatusLabel = p.StatusText;
                });

                await _modelManager.DownloadAndInstallAsync(item.Descriptor, progress);
                item.IsInstalled = true;
            }

            CustomModelDirectory = string.Empty;
            _mainVm.Settings.StreamingLanguage = SelectedStreamingLanguage.Code;
            await _mainVm.SwitchModelAsync(item.Descriptor);

            if (_mainVm.IsModelLoaded)
            {
                foreach (var m in Models)
                    m.IsSelected = ReferenceEquals(m, item);

                StatusNote = $"Active model: {item.DisplayName}";
            }
            else
            {
                StatusNote = string.IsNullOrWhiteSpace(_mainVm.ErrorBanner)
                    ? $"Could not activate {item.DisplayName}"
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
        if (item is null || !item.IsInstalled || item.IsSelected || item.IsBusy)
            return;

        item.IsBusy = true;
        item.StatusLabel = "Deleting...";
        try
        {
            await Task.Run(() => _modelManager.DeleteModel(item.Descriptor));
            item.IsInstalled = false;
            StatusNote = $"Deleted {item.DisplayName}";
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
            m.IsSelected = false;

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
        s.AutoCopyEnabled = AutoCopyEnabled;
        s.DistinguishSystemSpeakers = DistinguishSystemSpeakers;
        s.SpeakerSimilarityThreshold = (float)SpeakerSimilarityThreshold;
        s.EnableVolumeIndependentGain = EnableVolumeIndependentGain;
        s.RecentCopyWindowSeconds = (int)Math.Round(RecentCopyWindowSeconds);
        s.EndpointTrailingSilenceSeconds = (float)EndpointTrailingSilence;
        s.InferenceThreads = InferenceThreads;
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
