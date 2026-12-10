using System.IO;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Win32;
using Eaves.App.Audio;
using Eaves.App.Interop;
using Eaves.App.ViewModels;
using Eaves.App.Views;
using Eaves.Core.Audio;
using Eaves.Core.Models;
using Eaves.Core.Settings;
using Eaves.Core.Speakers;
using Eaves.Core.Transcript;
using Eaves.Core.Transcription;

namespace Eaves.App;

public partial class App : Application
{
    private Mutex? _singleInstanceMutex;
    private MainWindow? _mainWindow;
    private MainViewModel? _mainViewModel;
    private WasapiCaptureSource? _systemSource;
    private WasapiCaptureSource? _micSource;
    private WasapiDeviceProvider? _deviceProvider;
    private Win32GlobalHotkeyService? _hotkeyService;
    private ModelManager? _modelManager;
    private bool _cleanedUp;

    public App()
    {
        InitializeComponent();

        UnhandledException += (_, args) =>
        {
            LogCrash("WinUIUnhandledException", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                LogCrash("AppDomainUnhandledException", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => CleanupResources();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _singleInstanceMutex = new Mutex(initiallyOwned: true, "Global\\Eaves_SingleInstance_Mutex_v1", out bool createdNew);
        if (!createdNew)
        {
            try { _singleInstanceMutex.Dispose(); } catch { }
            _singleInstanceMutex = null;

            DwmBackdropHelper.ShowInfoMessageBox(
                "Eaves is already running (check your overlay or system tray).",
                "Eaves");
            Exit();
            return;
        }

        var settingsStore = new SettingsStore();
        var settings = settingsStore.Load();

        // Prevent Windows 11 EcoQoS / background timer throttling from starving WASAPI capture threads
        WasapiCaptureSource.DisableBackgroundPowerThrottling();

        // Register %LOCALAPPDATA%\Eaves\cuda on process PATH before Sherpa-ONNX loads any native DLL
        ComputeRuntimeHelper.RegisterCudaDllSearchPath();

        _modelManager = new ModelManager();
        var transcriptStore = new TranscriptStore(maxFinalizedEntries: 500);
        var engine = new SherpaStreamingEngine();
        var speakerIdentifier = new SherpaSpeakerIdentifier();
        _systemSource = new WasapiCaptureSource(AudioSourceKind.System) { EnableAutoGain = settings.EnableVolumeIndependentGain };
        _micSource = new WasapiCaptureSource(AudioSourceKind.Microphone) { EnableAutoGain = settings.EnableVolumeIndependentGain };
        _deviceProvider = new WasapiDeviceProvider();
        _hotkeyService = new Win32GlobalHotkeyService();
        var clipboard = new Win32ClipboardService();

        var coordinator = new DualTranscriptionCoordinator(
            engine,
            _systemSource,
            _micSource,
            transcriptStore,
            speakerIdentifier,
            new SileroMicVoiceGate());

        var dispatcherQueue = DispatcherQueue.GetForCurrentThread();

        _mainViewModel = new MainViewModel(
            settings,
            settingsStore,
            _modelManager,
            engine,
            speakerIdentifier,
            coordinator,
            _deviceProvider,
            _hotkeyService,
            clipboard,
            transcriptStore,
            dispatcherQueue);

        _mainViewModel.AutoGainChanged += (_, enabled) =>
        {
            if (_systemSource is not null) _systemSource.EnableAutoGain = enabled;
            if (_micSource is not null) _micSource.EnableAutoGain = enabled;
        };

        _mainWindow = new MainWindow(_mainViewModel, _hotkeyService, _modelManager, _deviceProvider);
        _mainWindow.Activate();
    }

    public static ElementTheme ResolveElementTheme(AppThemePreference preference) => preference switch
    {
        AppThemePreference.Dark => ElementTheme.Dark,
        AppThemePreference.Light => ElementTheme.Light,
        _ => ElementTheme.Default
    };

    public static bool ResolveIsDarkTheme(AppThemePreference preference)
    {
        if (preference == AppThemePreference.Dark) return true;
        if (preference == AppThemePreference.Light) return false;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value)
                return value == 0;
        }
        catch
        {
            // Default to dark captions when registry cannot be queried
        }

        return true;
    }

    public void CleanupResources()
    {
        if (_cleanedUp)
            return;
        _cleanedUp = true;

        // Clean up synchronously in deterministic order so global hooks, tray icon, WASAPI handles,
        // and the single-instance mutex are ALWAYS released before the process terminates.
        try { _hotkeyService?.Dispose(); } catch { }
        _hotkeyService = null;

        if (_mainViewModel is not null)
        {
            _mainViewModel.DisposeSync(timeoutMs: 900);
            _mainViewModel = null;
        }

        try { _deviceProvider?.Dispose(); } catch { }
        _deviceProvider = null;

        try { _systemSource?.Dispose(); } catch { }
        _systemSource = null;

        try { _micSource?.Dispose(); } catch { }
        _micSource = null;

        if (_singleInstanceMutex is not null)
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            try { _singleInstanceMutex.Dispose(); } catch { }
            _singleInstanceMutex = null;
        }
    }

    private static void LogCrash(string source, Exception ex)
    {
        try
        {
            string dir = SettingsStore.GetDefaultAppDataDirectory();
            Directory.CreateDirectory(dir);
            string logPath = Path.Combine(dir, "crash.log");
            string entry = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] {source}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}";
            File.AppendAllText(logPath, entry);
        }
        catch
        {
            // Never throw while logging
        }
    }
}
