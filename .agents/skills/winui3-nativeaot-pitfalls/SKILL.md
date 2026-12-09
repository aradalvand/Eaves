---
name: winui3-nativeaot-pitfalls
description: Battle-tested WinUI 3 + CsWinRT + NativeAOT pitfalls and working patterns specific to ThirdEar. Load before modifying XAML, ViewModels, Windows, styles, or csproj packaging.
---

# WinUI 3 + CsWinRT NativeAOT Pitfalls & Patterns

Every rule below corresponds to a real bug we hit and solved while migrating ThirdEar to NativeAOT WinUI 3 (`Microsoft.WindowsAppSDK.WinUI` 2.7.2).

## 1. Never Downcast `AppWindow.Presenter is OverlappedPresenter`
- **Bug:** Under `<PublishAot>true</PublishAot>`, CsWinRT trims runtime `GetRuntimeClassName` → `Type.GetType` reflection. `AppWindow.Presenter` returns base `AppWindowPresenter`, so `AppWindow.Presenter is OverlappedPresenter` silently evaluates to **`false`**, skipping `SetBorderAndTitleBar`, `IsAlwaysOnTop`, `IsMaximizable`, and `State`.
- **Fix:** Always construct `OverlappedPresenter.Create()` directly, call `AppWindow.SetPresenter(_presenter)`, and retain a strongly typed `private readonly OverlappedPresenter _presenter;` field on every window (`MainWindow` and `SettingsWindow`).

## 2. Never Bind `IReadOnlyList<T>` / `[...]` Arrays to WinUI `ItemsSource`
- **Bug:** C# collection expressions (`[...]`) assigned to `IReadOnlyList<T>` compile to the compiler-synthesized internal type `<>z__ReadOnlyArray<T>`. Under NativeAOT, CsWinRT cannot generate a WinRT `IBindableVector` CCW vtable for it, causing `IItemsControlMethods.set_ItemsSource` to throw `System.ArgumentException: Value does not fall within the expected range` at runtime.
- **Fix:** Always type `ItemsSource` properties as `ObservableCollection<T>` (`MainViewModel.Items`, `AvailableModels`, `SettingsViewModel.Models`, `Hotkeys`, `SystemDevices`, `MicrophoneDevices`, `ThemeOptionLabels`, `BackdropOptionLabels`, `ThreadOptionLabels`).

## 3. Never Use `DisplayMemberPath` on `ComboBox`
- **Bug:** `DisplayMemberPath="FriendlyName"` relies on WinRT runtime reflection (`ICustomPropertyProvider`), which fails/breaks under NativeAOT trimming.
- **Fix:** Use compiled `<ComboBox.ItemTemplate><DataTemplate x:DataType="...">` with `{x:Bind}` AND bind `SelectedIndex="{x:Bind ..., Mode=TwoWay}"` (`int <-> int`, zero boxing).

## 4. Keep `<EnableMsixTooling>true</EnableMsixTooling>` Even When Unpackaged
- **Bug:** With `<WindowsPackageType>None</WindowsPackageType>` alone, `dotnet publish` omits `ThirdEar.pri` and all `.xbf` files, causing startup failure.
- **Fix:** Always keep `<EnableMsixTooling>true</EnableMsixTooling>` alongside `<WindowsPackageType>None</WindowsPackageType>` and `<WindowsAppSDKSelfContained>true</WindowsAppSDKSelfContained>` so `ThirdEar.pri` embeds `App.xbf`, `Styles.xbf`, `MainWindow.xbf`, and `SettingsWindow.xbf`.
- **Also:** Do **not** add an explicit `Microsoft.Windows.SDK.BuildTools` package reference — `Microsoft.WindowsAppSDK.WinUI 2.7.2` pulls `10.0.26100.4654` automatically (an older pin causes `NU1605`).

## 5. Never Use `Converter={StaticResource ...}` Inside `{x:Bind}` Directly on a `Window`
- **Bug:** WinUI 3 XamlCompiler generates `bindings.SetConverterLookupRoot(this)` passing `Window` where `FrameworkElement` is expected (`error CS1503`).
- **Fix:** Don't attach converters to `{x:Bind}` on `Window`. WinUI 3's XamlCompiler natively handles `bool <-> bool?` on `ToggleButton.IsChecked` and `CheckBox.IsChecked` (since `IsThreeState` is `false`), and ViewModel computed properties handle visibility, widths, brushes, and formatted strings with zero converters.

## 6. Use C# `partial` `[ObservableProperty]` with `<LangVersion>preview</LangVersion>`
- **Why:** Field-based `[ObservableProperty]` emits `MVVMTK0045` (breaks CsWinRT AOT marshaling). Partial properties (`[ObservableProperty] public partial bool IsPaused { get; set; }`) require `<LangVersion>preview</LangVersion>` on .NET 9 SDK (`field` keyword + initializers) and produce 0 AOT warnings.
- **Constructor Trap:** Setting `partial` observable properties inside a constructor triggers `On*Changed` hooks! Guard side-effecting `On*Changed` methods in `MainViewModel` with `if (!_constructed) return;` and set `_constructed = true;` at the end of the constructor.

## 7. XAML & Styling Nuances in WinUI 3
- **`Styles.xaml` order:** `<ResourceDictionary.ThemeDictionaries>` (`Default`, `Dark`, `Light`) MUST appear **before** any direct items in `<ResourceDictionary>` (`WMC0035`).
- **`{ThemeResource}` only:** Never use WPF `{DynamicResource}`. Never assign a `SolidColorBrush` looked up from `Application.Current.Resources` to a `Grid.Background` in code-behind when switching Dark/Light — it breaks `{ThemeResource}` re-evaluation. Instead, toggle `Visibility` of `SolidBackdropLayer` (`Background="{ThemeResource TeSurfaceSolidBrush}"`) over `RootSurface` (`Background="{ThemeResource TeSurfaceAcrylicOverlayBrush}"`).
- **Never bind `Foreground` to `null`:** Setting `TextBlock.Foreground = null` in WinUI 3 makes text invisible rather than inheriting. Toggle visibility between two themed `TextBlock`s instead (e.g. `PauseNotActiveVisibility` / `PauseActiveVisibility`, `VoiceOffVisibility` / `VoiceOnVisibility`).
- **Icon font isolation:** Keep `FontFamily="{StaticResource FluentTextFont}"` on icon `Button`/`ToggleButton`s and set `FontFamily="{StaticResource FluentIconFont}"` only on the template's inner `ContentPresenter` so `ToolTipService.ToolTip` and `MenuFlyout` never render icon gibberish.
- **`RichTextBlock` for `InlineUIContainer`:** WinUI 3 `TextBlock` does **not** support `InlineUIContainer`; use `RichTextBlock` (`IsTextSelectionEnabled="False"`) with `<Paragraph>` for inline custom visual markers like the copy-bookmark ribbon.
- **WinUI 3 `CheckBox` `MinWidth`:** Defaults to `120`; always set `MinWidth="0"` on narrow grid-column checkboxes (`SettingsWindow` hotkeys table).
- **WinUI 3 `Slider` snapping:** Use `StepFrequency` + `SnapsTo="StepValues"` (not WPF's `IsSnapToTickEnabled`).
- **No `FontFamily` on `Grid`:** `Grid` does not define `FontFamily`; put it on a `Control` (`FocusHost` `ContentControl`) or rely on WinUI 3's default `Segoe UI Variable Text`.

## 8. Win32 Interop Inside WinUI 3
- **Window Dragging:** Never call synchronous `SendMessageW(hwnd, WM_NCLBUTTONDOWN, HTCAPTION, IntPtr.Zero)` from `PointerPressed` — it passes `(0,0)` screen coords and conflicts with WinUI 3's child `InputSite` HWND. Use `RootSurface.CapturePointer(e.Pointer)` + `GetCursorPos` + `SetWindowPos(..., SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE)` in physical pixels, with a 6px threshold on `CaptionRow` buttons (`_pressedCaptionButton.ReleasePointerCaptures()` before `RootSurface.CapturePointer`).
- **Owned Secondary Windows (`SettingsWindow`):** Set `SetWindowLongPtrW(settingsHwnd, GWLP_HWNDPARENT, mainHwnd)`, mirror `IsAlwaysOnTop` on `SettingsWindow`'s `_presenter`, call `BringToFront()`, and guard `MainWindow.EnsureKeyboardFocus()` with `DwmBackdropHelper.IsForegroundWindow(_hwnd)`.
- **DPI & Placement:** `AppWindow.Position`, `AppWindow.Size`, and `DisplayArea.WorkArea` are in **physical pixels**; `AppSettings` stores **DIPs**. Always convert via `DwmBackdropHelper.GetDpiScale(_hwnd)`.
- **Startup Latency:** Defer `_hotkeyService.Initialize`, `_trayService.Initialize`, `_deviceProvider.StartMonitoring()`, and `ViewModel.InitializeAsync()` to `DispatcherQueuePriority.Low` inside `RootSurface.Loaded` so Frame 1 paints in ~150–200 ms.
