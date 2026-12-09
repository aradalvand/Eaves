using System.IO;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using ThirdEar.App.Interop;
using ThirdEar.App.ViewModels;
using ThirdEar.Core.Audio;
using ThirdEar.Core.Models;
using ThirdEar.Core.Settings;
using ThirdEar.Core.Shortcuts;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;

namespace ThirdEar.App.Views;

public sealed partial class MainWindow : Window
{
    private const int MinWidthDip = 480;
    private const int MinHeightDip = 142;
    private const double CompactHeightDip = 150;

    private readonly Win32GlobalHotkeyService _hotkeyService;
    private readonly ModelManager _modelManager;
    private readonly IAudioDeviceProvider _deviceProvider;
    private readonly Win32TrayIconService _trayService = new();
    private readonly IntPtr _hwnd;
    private readonly OverlappedPresenter _presenter;
    private readonly IDisposable _minSizeHandle;

    private SettingsWindow? _settingsWindow;
    private bool _autoScrollEnabled = true;
    private double _expandedHeightDip = 236;
    private bool _isExplicitExit;
    private bool _startupInitialized;
    private bool _isDraggingWindow;
    private bool _pendingRowDrag;
    private bool _suppressNextRowClick;
    private int _dragStartCursorX;
    private int _dragStartCursorY;
    private PointInt32 _dragStartWindowPos;
    private ButtonBase? _pressedCaptionButton;

    public MainViewModel ViewModel { get; }

    public MainWindow(
        MainViewModel viewModel,
        Win32GlobalHotkeyService hotkeyService,
        ModelManager modelManager,
        IAudioDeviceProvider deviceProvider)
    {
        ViewModel = viewModel;
        _hotkeyService = hotkeyService;
        _modelManager = modelManager;
        _deviceProvider = deviceProvider;

        InitializeComponent();

        _hwnd = DwmBackdropHelper.GetHwnd(this);
        _presenter = OverlappedPresenter.Create();

        ConfigureWindowChrome();
        RestoreWindowPlacement();
        ApplyBackdropAndTheme();
        DwmBackdropHelper.SetWindowOpacity(_hwnd, ViewModel.WindowOpacity);
        _minSizeHandle = DwmBackdropHelper.InstallMinSizeConstraint(_hwnd, MinWidthDip, MinHeightDip);

        ViewModel.TranscriptAppended += OnTranscriptAppended;
        ViewModel.ToggleVisibilityRequested += OnToggleVisibilityRequested;
        ViewModel.OpenSettingsRequested += OnOpenSettingsRequested;
        ViewModel.AppearanceChanged += OnAppearanceChanged;
        ViewModel.AlwaysOnTopChanged += OnAlwaysOnTopChanged;
        ViewModel.WindowOpacityChanged += OnWindowOpacityChanged;
        FocusHost.ActualThemeChanged += OnHostActualThemeChanged;

        AppWindow.Closing += OnAppWindowClosing;
        Closed += OnWindowClosed;
        Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
                EnsureKeyboardFocus();
        };

        RootSurface.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnRootPointerPressed), handledEventsToo: true);
        RootSurface.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnRootPointerMoved), handledEventsToo: true);
        RootSurface.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnRootPointerReleased), handledEventsToo: true);
        RootSurface.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnRootPointerCanceledOrLost), handledEventsToo: true);
        RootSurface.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnRootPointerCanceledOrLost), handledEventsToo: true);
    }

    private void ConfigureWindowChrome()
    {
        Title = "ThirdEar";

        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "ThirdEar.ico");
        if (File.Exists(iconPath))
            AppWindow.SetIcon(iconPath);

        _presenter.IsResizable = true;
        _presenter.IsMinimizable = true;
        _presenter.IsMaximizable = true;
        _presenter.IsAlwaysOnTop = ViewModel.IsAlwaysOnTop;
        _presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: true);
        AppWindow.SetPresenter(_presenter);
    }

    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        if (_startupInitialized)
            return;
        _startupInitialized = true;

        // Defer non-visual Win32/COM/audio/ONNX initialization until right after Frame 1 paints
        _ = ViewModel.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            try
            {
                _hotkeyService.Initialize(ViewModel.DispatcherQueue);
                InitializeTrayIcon();
                _ = Task.Run(() => _deviceProvider.StartMonitoring());

                await ViewModel.InitializeAsync();
                EnsureKeyboardFocus();
            }
            catch (Exception ex)
            {
                ViewModel.ShowToast($"Startup error: {ex.Message}");
            }
        });
    }

    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _isDraggingWindow = false;
        _pendingRowDrag = false;
        _suppressNextRowClick = false;
        _pressedCaptionButton = null;

        var point = e.GetCurrentPoint(RootSurface);
        if (!point.Properties.IsLeftButtonPressed)
            return;

        if (e.OriginalSource is not DependencyObject dep)
            return;

        if (!DwmBackdropHelper.TryGetCursorPos(out int curX, out int curY))
            return;

        var (hitKind, captionBtn) = ClassifyPointerTarget(dep);
        if (hitKind == PointerTargetKind.DraggableBackground)
        {
            _dragStartCursorX = curX;
            _dragStartCursorY = curY;
            _dragStartWindowPos = AppWindow.Position;
            _isDraggingWindow = true;
            _ = RootSurface.CapturePointer(e.Pointer);
            e.Handled = true;
        }
        else if (hitKind == PointerTargetKind.CaptionRow)
        {
            _dragStartCursorX = curX;
            _dragStartCursorY = curY;
            _dragStartWindowPos = AppWindow.Position;
            _pendingRowDrag = true;
            _pressedCaptionButton = captionBtn;
        }
        else if (!IsInsideInteractiveOrTextInput(dep))
        {
            _ = ViewModel.DispatcherQueue.TryEnqueue(EnsureKeyboardFocus);
        }
    }

    private void OnRootPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingWindow && !_pendingRowDrag)
            return;

        if (!DwmBackdropHelper.IsLeftMouseButtonDown())
        {
            EndWindowDrag();
            return;
        }

        if (!DwmBackdropHelper.TryGetCursorPos(out int curX, out int curY))
            return;

        int dx = curX - _dragStartCursorX;
        int dy = curY - _dragStartCursorY;

        if (_pendingRowDrag)
        {
            if (Math.Abs(dx) < 6 && Math.Abs(dy) < 6)
                return;

            _pendingRowDrag = false;
            _isDraggingWindow = true;
            _suppressNextRowClick = true;

            _pressedCaptionButton?.ReleasePointerCaptures();
            _pressedCaptionButton = null;
            _ = RootSurface.CapturePointer(e.Pointer);
        }

        if (_isDraggingWindow && (dx != 0 || dy != 0))
        {
            DwmBackdropHelper.MoveWindow(_hwnd, _dragStartWindowPos.X + dx, _dragStartWindowPos.Y + dy);
            e.Handled = true;
        }
    }

    private void OnRootPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        bool wasDragging = _isDraggingWindow;
        EndWindowDrag();
        if (wasDragging)
        {
            e.Handled = true;
            _ = ViewModel.DispatcherQueue.TryEnqueue(EnsureKeyboardFocus);
        }
    }

    private void OnRootPointerCanceledOrLost(object sender, PointerRoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, RootSurface) || !DwmBackdropHelper.IsLeftMouseButtonDown())
            EndWindowDrag();
    }

    private void EndWindowDrag()
    {
        bool hadCapture = _isDraggingWindow;
        _isDraggingWindow = false;
        _pendingRowDrag = false;
        _pressedCaptionButton = null;
        if (hadCapture)
            RootSurface.ReleasePointerCaptures();
    }

    private void OnCaptionRowClick(object sender, RoutedEventArgs e)
    {
        if (_suppressNextRowClick)
        {
            _suppressNextRowClick = false;
            return;
        }

        if (sender is FrameworkElement fe && fe.DataContext is TranscriptItemViewModel item)
            ViewModel.CopyEntry(item);
    }

    private enum PointerTargetKind
    {
        InteractiveControl,
        CaptionRow,
        DraggableBackground
    }

    private static (PointerTargetKind Kind, ButtonBase? CaptionButton) ClassifyPointerTarget(DependencyObject dep)
    {
        DependencyObject? current = dep;
        while (current is not null)
        {
            if (current is Thumb
                or ScrollBar
                or ComboBox
                or ComboBoxItem
                or TextBox
                or MenuFlyoutItemBase)
            {
                return (PointerTargetKind.InteractiveControl, null);
            }

            if (current is ButtonBase btn)
            {
                return btn.Tag is string tag && tag == "CaptionRow"
                    ? (PointerTargetKind.CaptionRow, btn)
                    : (PointerTargetKind.InteractiveControl, null);
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return (PointerTargetKind.DraggableBackground, null);
    }

    private void EnsureKeyboardFocus()
    {
        if (_isDraggingWindow || RootSurface.XamlRoot is null || !DwmBackdropHelper.IsForegroundWindow(_hwnd))
            return;

        var focused = FocusManager.GetFocusedElement(RootSurface.XamlRoot);
        if (focused is ComboBox or ComboBoxItem or TextBox)
            return;

        _ = FocusHost.Focus(FocusState.Programmatic);
    }

    private static bool IsInsideInteractiveOrTextInput(DependencyObject dep)
    {
        DependencyObject? current = dep;
        while (current is not null)
        {
            if (current is ComboBox or ComboBoxItem or TextBox)
                return true;

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private void InitializeTrayIcon()
    {
        var items = new List<TrayMenuItem>
        {
            TrayMenuItem.Action("Show / Hide ThirdEar", ToggleWindowVisibility),
            TrayMenuItem.Separator(),
            TrayMenuItem.Action("Copy New (Since Last Copy)", () => ViewModel.CopyNewCommand.Execute(null)),
            TrayMenuItem.Action("Copy Last Caption", () => ViewModel.CopyLastCommand.Execute(null)),
            TrayMenuItem.Action($"Copy Recent ({ViewModel.Settings.RecentCopyWindowSeconds}s)", () => ViewModel.CopyRecentCommand.Execute(null)),
            TrayMenuItem.Action("Copy All Transcript", () => ViewModel.CopyAllCommand.Execute(null)),
            TrayMenuItem.Action("Toggle Auto-Copy Mode", () => ViewModel.ToggleAutoCopyCommand.Execute(null)),
            TrayMenuItem.Separator(),
            TrayMenuItem.Action("Toggle System Audio", () => ViewModel.ToggleSystemCommand.Execute(null)),
            TrayMenuItem.Action("Toggle Microphone", () => ViewModel.ToggleMicCommand.Execute(null)),
            TrayMenuItem.Action("Pause / Resume", () => ViewModel.TogglePauseCommand.Execute(null)),
            TrayMenuItem.Separator(),
            TrayMenuItem.Action("Settings...", () => OpenSettingsDialog()),
            TrayMenuItem.Action("Exit ThirdEar", () =>
            {
                _isExplicitExit = true;
                Close();
            })
        };

        _trayService.LeftClick += (_, _) => ToggleWindowVisibility();
        _trayService.Initialize(_hwnd, "ThirdEar — Live System & Mic Captions", items);
    }

    private void ApplyBackdropAndTheme()
    {
        var s = ViewModel.Settings;
        bool isDark = App.ResolveIsDarkTheme(s.Theme);
        FocusHost.RequestedTheme = App.ResolveElementTheme(s.Theme);
        AppWindow.TitleBar.PreferredTheme = s.Theme switch
        {
            AppThemePreference.Dark => TitleBarTheme.Dark,
            AppThemePreference.Light => TitleBarTheme.Light,
            _ => TitleBarTheme.UseDefaultAppMode
        };

        DwmBackdropHelper.ApplyBackdrop(this, s.Backdrop, isDark);

        SolidBackdropLayer.Visibility = (s.Backdrop == WindowBackdropPreference.Solid || SystemBackdrop is null)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnAppearanceChanged(object? sender, EventArgs e)
    {
        ApplyBackdropAndTheme();
        _settingsWindow?.RefreshBackdrop();
    }

    private void OnAlwaysOnTopChanged(object? sender, bool isAlwaysOnTop)
    {
        _presenter.IsAlwaysOnTop = isAlwaysOnTop;
        _settingsWindow?.SyncAlwaysOnTop(isAlwaysOnTop);
    }

    private void OnWindowOpacityChanged(object? sender, double opacity)
    {
        DwmBackdropHelper.SetWindowOpacity(_hwnd, opacity);
    }

    private void OnHostActualThemeChanged(FrameworkElement sender, object args)
    {
        if (ViewModel.Settings.Theme != AppThemePreference.System)
            return;

        ApplyBackdropAndTheme();
        _settingsWindow?.RefreshBackdrop();
    }

    private void RestoreWindowPlacement()
    {
        var s = ViewModel.Settings;
        double scale = DwmBackdropHelper.GetDpiScale(_hwnd);
        var primaryWorkArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;

        double maxDipW = Math.Max(MinWidthDip, primaryWorkArea.Width / scale);
        double maxDipH = Math.Max(192, (primaryWorkArea.Height / scale) * 0.85);

        double dipW = double.IsFinite(s.WindowWidth) ? Math.Clamp(s.WindowWidth, MinWidthDip, maxDipW) : 780;
        _expandedHeightDip = double.IsFinite(s.WindowHeight) ? Math.Clamp(s.WindowHeight, 180, maxDipH) : 236;
        double dipH = s.CompactMode ? CompactHeightDip : _expandedHeightDip;

        int pxW = (int)Math.Round(dipW * scale);
        int pxH = (int)Math.Round(dipH * scale);

        int pxX;
        int pxY;

        if (s.WindowLeft is double savedLeft && double.IsFinite(savedLeft)
            && s.WindowTop is double savedTop && double.IsFinite(savedTop))
        {
            int desiredX = (int)Math.Round(savedLeft * scale);
            int desiredY = (int)Math.Round(savedTop * scale);
            var targetWorkArea = DisplayArea.GetFromRect(
                new RectInt32(desiredX, desiredY, pxW, pxH),
                DisplayAreaFallback.Primary).WorkArea;

            int minX = targetWorkArea.X;
            int maxX = Math.Max(minX, targetWorkArea.X + targetWorkArea.Width - Math.Min(pxW, (int)Math.Round(120 * scale)));
            int minY = targetWorkArea.Y;
            int maxY = Math.Max(minY, targetWorkArea.Y + targetWorkArea.Height - Math.Min(pxH, (int)Math.Round(80 * scale)));

            pxX = Math.Clamp(desiredX, minX, maxX);
            pxY = Math.Clamp(desiredY, minY, maxY);
        }
        else
        {
            // Place cleanly centered near bottom of primary work area like Windows Live Captions
            pxX = primaryWorkArea.X + (primaryWorkArea.Width - pxW) / 2;
            pxY = primaryWorkArea.Y + primaryWorkArea.Height - pxH - (int)Math.Round(32 * scale);
        }

        AppWindow.MoveAndResize(new RectInt32(pxX, pxY, pxW, pxH));
    }

    private void SaveWindowPlacement(bool sync = false)
    {
        var s = ViewModel.Settings;
        if (_presenter.State == OverlappedPresenterState.Restored)
        {
            double scale = DwmBackdropHelper.GetDpiScale(_hwnd);
            if (scale <= 0) scale = 1.0;

            s.WindowLeft = Math.Round(AppWindow.Position.X / scale, 1);
            s.WindowTop = Math.Round(AppWindow.Position.Y / scale, 1);
            s.WindowWidth = Math.Round(AppWindow.Size.Width / scale, 1);
            s.WindowHeight = ViewModel.IsCompactMode
                ? _expandedHeightDip
                : Math.Round(AppWindow.Size.Height / scale, 1);
        }

        if (sync)
            ViewModel.SaveSettingsSync();
        else
            ViewModel.SaveSettingsQuietly();
    }

    private void OnCompactToggleClick(object sender, RoutedEventArgs e)
    {
        double scale = DwmBackdropHelper.GetDpiScale(_hwnd);
        bool compact = (sender as ToggleButton)?.IsChecked == true;
        int currentWidthPx = AppWindow.Size.Width;

        if (compact)
        {
            double currentHeightDip = AppWindow.Size.Height / scale;
            _expandedHeightDip = Math.Max(192, currentHeightDip);
            AppWindow.Resize(new SizeInt32(currentWidthPx, (int)Math.Round(CompactHeightDip * scale)));
        }
        else
        {
            double targetHeightDip = Math.Max(216, _expandedHeightDip);
            AppWindow.Resize(new SizeInt32(currentWidthPx, (int)Math.Round(targetHeightDip * scale)));
        }
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        bool hideToTray = !_isExplicitExit && ViewModel.Settings.MinimizeToTrayOnClose;
        SaveWindowPlacement(sync: !hideToTray);

        if (hideToTray)
        {
            args.Cancel = true;
            DwmBackdropHelper.HideWindow(_hwnd);
        }
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        ViewModel.TranscriptAppended -= OnTranscriptAppended;
        ViewModel.ToggleVisibilityRequested -= OnToggleVisibilityRequested;
        ViewModel.OpenSettingsRequested -= OnOpenSettingsRequested;
        ViewModel.AppearanceChanged -= OnAppearanceChanged;
        ViewModel.AlwaysOnTopChanged -= OnAlwaysOnTopChanged;
        ViewModel.WindowOpacityChanged -= OnWindowOpacityChanged;
        FocusHost.ActualThemeChanged -= OnHostActualThemeChanged;
        AppWindow.Closing -= OnAppWindowClosing;

        try { _settingsWindow?.Close(); } catch { }
        _settingsWindow = null;

        _trayService.Dispose();
        _minSizeHandle.Dispose();

        if (Application.Current is App app)
            app.CleanupResources();
    }

    private void OnToggleVisibilityRequested(object? sender, EventArgs e) => ToggleWindowVisibility();

    private void ToggleWindowVisibility()
    {
        if (DwmBackdropHelper.IsWindowShownAndNotMinimized(_hwnd))
        {
            DwmBackdropHelper.HideWindow(_hwnd);
        }
        else
        {
            DwmBackdropHelper.ShowAndActivateWindow(_hwnd);
            Activate();
        }
    }

    private void OnOpenSettingsRequested(object? sender, int tabIndex) => OpenSettingsDialog(tabIndex);

    private void OpenSettingsDialog(int initialTabIndex = 0)
    {
        if (_settingsWindow is not null)
        {
            _settingsWindow.SelectTab(initialTabIndex);
            _settingsWindow.BringToFront();
            return;
        }

        var vm = new SettingsViewModel(ViewModel, _modelManager, _deviceProvider, ViewModel.DispatcherQueue);
        _settingsWindow = new SettingsWindow(vm, ViewModel.Settings, _hotkeyService, _hwnd, AppWindow.Position, AppWindow.Size, initialTabIndex);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Activate();
        _settingsWindow.BringToFront();
    }

    private void OnTranscriptAppended(object? sender, EventArgs e)
    {
        if (_autoScrollEnabled)
            _ = ViewModel.DispatcherQueue.TryEnqueue(ScrollCaptionsToBottom);
    }

    private void OnCaptionItemsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_autoScrollEnabled)
            ScrollCaptionsToBottom();
    }

    private void ScrollCaptionsToBottom()
    {
        _ = CaptionScrollViewer.ChangeView(null, CaptionScrollViewer.ScrollableHeight, null, disableAnimation: true);
    }

    private void OnCaptionViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (CaptionScrollViewer.ScrollableHeight <= 1)
        {
            _autoScrollEnabled = true;
            return;
        }

        double distanceFromBottom = CaptionScrollViewer.ScrollableHeight - CaptionScrollViewer.VerticalOffset;
        _autoScrollEnabled = distanceFromBottom <= 18;
    }

    private void OnWindowPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Do not hijack keys while interacting with dropdowns or text inputs
        if (RootSurface.XamlRoot is not null
            && FocusManager.GetFocusedElement(RootSurface.XamlRoot) is ComboBox or ComboBoxItem or TextBox)
        {
            return;
        }

        var key = e.Key;
        var teMods = ReadWinUiModifiers();
        uint vk = (uint)key;

        // First match any configured global hotkey when the overlay itself is focused
        foreach (var binding in ViewModel.Settings.Hotkeys)
        {
            if (binding.Enabled && binding.Modifiers == teMods && binding.VirtualKey == vk)
            {
                _hotkeyService.FireActionIfNotDuplicate(binding.Action);
                e.Handled = true;
                return;
            }
        }

        if (teMods == HotkeyModifiers.Control && key == VirtualKey.C)
        {
            ViewModel.CopyNewCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (teMods == (HotkeyModifiers.Control | HotkeyModifiers.Shift) && key == VirtualKey.C)
        {
            ViewModel.CopyLastCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (teMods == HotkeyModifiers.Control && key == VirtualKey.A)
        {
            ViewModel.CopyAllCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (teMods == HotkeyModifiers.None && ViewModel.IsModelLoaded)
        {
            if (key >= VirtualKey.Number1 && key <= VirtualKey.Number9)
            {
                ViewModel.CopyRecentByNumber((int)(key - VirtualKey.Number1) + 1);
                e.Handled = true;
                return;
            }

            switch (key)
            {
                case VirtualKey.Space:
                    ViewModel.TogglePauseCommand.Execute(null);
                    e.Handled = true;
                    break;
                case VirtualKey.M:
                    ViewModel.ToggleMicCommand.Execute(null);
                    e.Handled = true;
                    break;
                case VirtualKey.S:
                    ViewModel.ToggleSystemCommand.Execute(null);
                    e.Handled = true;
                    break;
            }
        }
    }

    private static HotkeyModifiers ReadWinUiModifiers()
    {
        var mods = HotkeyModifiers.None;
        if (IsDown(VirtualKey.Control)) mods |= HotkeyModifiers.Control;
        if (IsDown(VirtualKey.Menu)) mods |= HotkeyModifiers.Alt;
        if (IsDown(VirtualKey.Shift)) mods |= HotkeyModifiers.Shift;
        if (IsDown(VirtualKey.LeftWindows) || IsDown(VirtualKey.RightWindows)) mods |= HotkeyModifiers.Win;
        return mods;

        static bool IsDown(VirtualKey key) =>
            (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
    }
}
