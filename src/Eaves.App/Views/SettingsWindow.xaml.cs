using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Eaves.App.Interop;
using Eaves.App.ViewModels;
using Eaves.Core.Settings;
using Eaves.Core.Shortcuts;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;

namespace Eaves.App.Views;

public sealed partial class SettingsWindow : Window
{
    private const int DefaultWidthDip = 640;
    private const int DefaultHeightDip = 600;
    private const int MinWidthDip = 540;
    private const int MinHeightDip = 460;

    private readonly AppSettings _settings;
    private readonly IGlobalHotkeyService _hotkeyService;
    private readonly IntPtr _hwnd;
    private readonly OverlappedPresenter _presenter;
    private readonly IDisposable _minSizeHandle;
    private bool _isApplying;
    private bool _isClosed;

    public SettingsViewModel ViewModel { get; }

    public SettingsWindow(
        SettingsViewModel viewModel,
        AppSettings settings,
        IGlobalHotkeyService hotkeyService,
        IntPtr ownerHwnd,
        PointInt32 ownerPosition,
        SizeInt32 ownerSize,
        int initialTabIndex = 0)
    {
        ViewModel = viewModel;
        _settings = settings;
        _hotkeyService = hotkeyService;

        InitializeComponent();

        _hwnd = DwmBackdropHelper.GetHwnd(this);
        _presenter = OverlappedPresenter.Create();
        _presenter.IsAlwaysOnTop = _settings.AlwaysOnTop;
        AppWindow.SetPresenter(_presenter);
        DwmBackdropHelper.SetOwnerWindow(_hwnd, ownerHwnd);

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        string iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Eaves.ico");
        if (File.Exists(iconPath))
            AppWindow.SetIcon(iconPath);

        PositionRelativeToOwner(ownerPosition, ownerSize);
        _minSizeHandle = DwmBackdropHelper.InstallMinSizeConstraint(_hwnd, MinWidthDip, MinHeightDip);
        RefreshBackdrop();
        SelectTab(initialTabIndex);

        foreach (var hk in ViewModel.Hotkeys)
            hk.PropertyChanged += OnHotkeyItemPropertyChanged;
        ViewModel.Hotkeys.CollectionChanged += OnHotkeysCollectionChanged;

        Closed += OnWindowClosed;
    }

    private void PositionRelativeToOwner(PointInt32 ownerPos, SizeInt32 ownerSize)
    {
        double scale = DwmBackdropHelper.GetDpiScale(_hwnd);
        int widthPx = (int)Math.Round(DefaultWidthDip * scale);
        int heightPx = (int)Math.Round(DefaultHeightDip * scale);

        int centerX = ownerPos.X + (ownerSize.Width - widthPx) / 2;
        int centerY = ownerPos.Y + (ownerSize.Height - heightPx) / 2;

        var workArea = DisplayArea.GetFromRect(
            new RectInt32(ownerPos.X, ownerPos.Y, Math.Max(1, ownerSize.Width), Math.Max(1, ownerSize.Height)),
            DisplayAreaFallback.Primary).WorkArea;

        int clampedW = Math.Min(widthPx, workArea.Width);
        int clampedH = Math.Min(heightPx, workArea.Height);
        int clampedX = Math.Clamp(centerX, workArea.X, Math.Max(workArea.X, workArea.X + workArea.Width - clampedW));
        int clampedY = Math.Clamp(centerY, workArea.Y, Math.Max(workArea.Y, workArea.Y + workArea.Height - clampedH));

        AppWindow.MoveAndResize(new RectInt32(clampedX, clampedY, clampedW, clampedH));
    }

    public void SyncAlwaysOnTop(bool isAlwaysOnTop)
    {
        _presenter.IsAlwaysOnTop = isAlwaysOnTop;
    }

    public void BringToFront()
    {
        SyncAlwaysOnTop(_settings.AlwaysOnTop);
        Activate();
        DwmBackdropHelper.BringToFront(_hwnd, topmost: _settings.AlwaysOnTop);
    }

    public void SelectTab(int index)
    {
        int clamped = Math.Clamp(index, 0, SettingsSelectorBar.Items.Count - 1);
        SettingsSelectorBar.SelectedItem = SettingsSelectorBar.Items[clamped];
        UpdateTabPanels(clamped);
    }

    private void OnSelectorBarSelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        int idx = sender.SelectedItem is not null ? sender.Items.IndexOf(sender.SelectedItem) : 0;
        if (idx < 0) idx = 0;
        UpdateTabPanels(idx);
    }

    private void UpdateTabPanels(int index)
    {
        ModelsPanel.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        AudioPanel.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        ShortcutsPanel.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        AppearancePanel.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
    }

    public void RefreshBackdrop()
    {
        bool isDark = App.ResolveIsDarkTheme(_settings.Theme);
        var elementTheme = App.ResolveElementTheme(_settings.Theme);
        SettingsFontHost.RequestedTheme = elementTheme;
        SettingsRootGrid.RequestedTheme = elementTheme;
        AppWindow.TitleBar.PreferredTheme = _settings.Theme switch
        {
            AppThemePreference.Dark => TitleBarTheme.Dark,
            AppThemePreference.Light => TitleBarTheme.Light,
            _ => TitleBarTheme.UseDefaultAppMode
        };

        DwmBackdropHelper.ApplyBackdrop(this, WindowBackdropPreference.Mica, isDark);
    }

    private async void OnModelActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is ModelItemViewModel item)
            await ViewModel.SelectOrDownloadModelAsync(item);
    }

    private async void OnModelDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is ModelItemViewModel item)
            await ViewModel.DeleteModelAsync(item);
    }

    private void OnModelHuggingFaceClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is ModelItemViewModel item
            && !string.IsNullOrWhiteSpace(item.HuggingFaceUrl))
        {
            try
            {
                Process.Start(new ProcessStartInfo(item.HuggingFaceUrl) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                ViewModel.StatusNote = $"Could not open HuggingFace link: {ex.Message}";
            }
        }
    }

    private void OnBeginHotkeyCaptureClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is HotkeyItemViewModel item)
            ViewModel.BeginHotkeyCapture(item);
    }

    private void OnHotkeysCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is not null)
        {
            foreach (HotkeyItemViewModel hk in e.OldItems)
                hk.PropertyChanged -= OnHotkeyItemPropertyChanged;
        }
        if (e.NewItems is not null)
        {
            foreach (HotkeyItemViewModel hk in e.NewItems)
                hk.PropertyChanged += OnHotkeyItemPropertyChanged;
        }
        _hotkeyService.IsSuspended = ViewModel.Hotkeys.Any(h => h.IsCapturing);
    }

    private void OnHotkeyItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HotkeyItemViewModel.IsCapturing))
            _hotkeyService.IsSuspended = ViewModel.Hotkeys.Any(h => h.IsCapturing);
    }

    private async void OnSettingsPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var capturing = ViewModel.Hotkeys.FirstOrDefault(h => h.IsCapturing);
        if (capturing is null)
            return;

        e.Handled = true;
        var key = e.Key;

        if (key == VirtualKey.Escape)
        {
            capturing.IsCapturing = false;
            return;
        }

        // Ignore lone modifier key presses
        if (key is VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl
            or VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu
            or VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift
            or VirtualKey.LeftWindows or VirtualKey.RightWindows)
        {
            return;
        }

        var mods = ReadWinUiModifiers();
        uint vk = (uint)key;

        // Require at least one modifier for global hotkeys (except F1-F12)
        if (mods == HotkeyModifiers.None && vk is < 0x70 or > 0x7B)
        {
            ViewModel.StatusNote = "Global shortcuts need a modifier key (Ctrl, Alt, Shift, or Win) or F1-F12.";
            return;
        }

        try
        {
            await ViewModel.CompleteHotkeyCaptureAsync(capturing, mods, vk);
        }
        catch (Exception ex)
        {
            ViewModel.StatusNote = $"Could not update shortcut: {ex.Message}";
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

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _isClosed = true;
        _hotkeyService.IsSuspended = false;
        ViewModel.Hotkeys.CollectionChanged -= OnHotkeysCollectionChanged;
        foreach (var hk in ViewModel.Hotkeys)
            hk.PropertyChanged -= OnHotkeyItemPropertyChanged;
        ViewModel.Dispose();
        _minSizeHandle.Dispose();
    }

    private async void OnApplyClick(object sender, RoutedEventArgs e)
    {
        if (_isApplying)
            return;

        _isApplying = true;
        ApplyButton.IsEnabled = false;

        try
        {
            await ViewModel.ApplyChangesCommand.ExecuteAsync(null);
            if (!_isClosed)
                Close();
        }
        catch (Exception ex)
        {
            ViewModel.StatusNote = $"Could not apply settings: {ex.Message}";
        }
        finally
        {
            _isApplying = false;
            if (!_isClosed)
                ApplyButton.IsEnabled = true;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
