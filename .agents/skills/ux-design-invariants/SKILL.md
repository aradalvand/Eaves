---
name: ux-design-invariants
description: User-validated UI/UX, shortcut, copy-checkpoint, and layout invariants for Eaves. Load before making any visual, interaction, or workflow change to avoid regressing user preferences.
---

# Eaves UI/UX Design Invariants

Every item below reflects an explicit user preference established during iterative design. Preserve these unless the user explicitly asks to change them:

## 1. Window Chrome & Dragging
- **Native Windows 11 Title Bar (`MainWindow`):** Keep the genuine Windows 11 upper title bar (`hasBorder: true, hasTitleBar: true`, `IsMinimizable = true`, `IsMaximizable = true`, `AppWindow.TitleBar.PreferredTheme` synced to Dark/Light/System) showing our `.ico` app icon + `"Eaves"` on the left and native Windows Minimize / Maximize / Close on the right.
- **No Duplicate Chrome in Toolbar:** Do **not** put an app icon, `"Eaves"` title text, Minimize button, or Close button inside the controls toolbar below the native title bar. Keep only the tiny live status dot (`7×7` green/amber/slate) next to the `SYS` / `MIC` toggle pills.
- **Whole Window Draggable:** Users can drag `MainWindow` from the native title bar **and** anywhere on the toolbar, empty caption body, status bar, or caption rows (caption rows trigger window drag after 6px pointer movement while suppressing click-to-copy; stationary clicks copy the line).
- **Never Close on `Escape`:** Pressing `Esc` in `MainWindow` must never close or hide the window. (In `SettingsWindow`, `Esc` only cancels active hotkey capture.)
- **Settings Above MainWindow:** `SettingsWindow` is Win32-owned by `MainWindow` (`GWLP_HWNDPARENT`), mirrors `IsAlwaysOnTop`, and calls `BringToFront()` so it never opens beneath the pinned overlay.

## 2. Toolbar Layout & Controls
- **Unified Copy Split Pill & Selectable Copy Modes:** Do **not** show a standalone `Auto` toggle button in the toolbar. Keep one compact split pill **`[ Copy | ▾ ]`** where the Copy menu (`▾`) lets the user choose the Copy button's mode via `RadioMenuFlyoutItem`:
  1. **`Copy & Clear` (Default):** Icon `&#xE8C6;` (Cut/scissors). Clicking `Copy` (or `Ctrl+C`) copies the transcript and immediately clears the window.
  2. **`Copy & Resume (Checkpoint)`:** Icon `&#xE9D5;` (CheckList). Clicking `Copy` (or `Ctrl+C`) copies only content added since the last copy, placing the inline bookmark ribbon.
  3. **`Auto-Copy (Live Clipboard)`:** Icon `&#xE895;` (Sync, sky-accented `#38BDF8` on the Copy pill). Live-updates the active Windows clipboard after every model output using `CanIncludeInClipboardHistory = 0` and `CanUploadToCloudClipboard = 0` (no `Win+V` clutter) and shows `Auto-Copy live/synced` in the bottom status bar.
- **First-Class `Clear` Button:** `Clear` is a text-based pill button (`🗑 Clear`) on the same visual level as `Copy`, not a bare icon button.
- **Icon Spacing:** Top toolbar icon buttons keep `Margin="1,0,0,0"` (`1px` gap) so two adjacent active/toggled buttons never visually fuse together.
- **Audio Source Pills:** `SYS` (sky `#38BDF8`) and `MIC` (emerald `#34D399`) toggle pills each show a live level bar (`22px` / `24px`) and dim to `0.52` opacity when muted. When the microphone is adaptively idle-gated (saving GPU/CPU on steady room hum), the `MIC` icon shifts to muted slate `#94A3B8` and its fixed `24px` meter slot swaps cleanly to an `IDLE` micro-label (zero layout shift).

## 3. Caption Stream, Cross-Source Ordering & Inline Copy-Bookmark Ribbon
- **Full Brightness on All Lines (No Dimming):** Do **not** gray out or dim finalized historical lines (`Opacity = 1.0` for all lines). The colored live dot (`5×5` ellipse) on the active line is sufficient on its own to mark the currently-transcribing item.
- **Chronological Cross-Source Interleaving (`SYS` ↔ `MIC`):** When one audio source starts a new line (e.g., `MIC` saying `"Right."`) while the other source (`SYS`) has an open line above it, seal the open line cleanly at a word/punctuation boundary so all subsequent speech from `SYS` starts on a new line **below** `MIC`'s line instead of appending above it.
- **Inline Copy-Bookmark Ribbon ONLY (in `Copy & Resume` mode — No Full-Width Divider):**
  - Never insert a full-width `---- Last copied ----` horizontal row below a caption item (it flashes and disappears whenever the speaker continues on the same line).
  - Only show the compact inline `RichTextBlock` + `InlineUIContainer` bookmark ribbon when `CopyMode == CopyActionMode.CopyAndResume`: softly dimmed `CopiedPrefixText` → sky-tinted micro-pill (`Copy` + `✓` icons) flush against a luminous cyan vertical gradient cutoff bar → bright `UncopiedSuffixText`.

## 4. Bottom Telemetry Status Bar (Hidden in Compact Mode)
- **Full-Height Flush Segments:** Left clickable segments stretch the full `26px` height of the bar and list **only models/engines** (never `WASAPI`):
  1. Active ASR model (`{Model} · Sherpa-ONNX`, opens Settings tab 0)
  2. Voice ID (`Voice ID off` vs `WeSpeaker · Ready / N voices`, opens Settings tab 1) — must have an unmistakable visual ON/OFF distinction (dimmed neutral when OFF; soft violet background `#24A78BFA`, violet dot `#A78BFA`, SemiBold violet-tinted text when ON).
- **Right Side:** Live decode latency (`ms`), line count (with line + word count tooltip), and `Auto-Copy live/synced` badge when enabled.

## 5. Typography & Settings Window UX
- **Space Grotesk UI Font:** The entire interface (`MainWindow`, captions, tooltips, flyouts, and `SettingsWindow`) uses bundled [SpaceGrotesk-Variable.ttf](file:///home/arad/scratchpad/ThirdEar/src/Eaves.App/Assets/Fonts/SpaceGrotesk-Variable.ttf) (`wght` 300–700) via `FluentTextFont`, `ContentControlThemeFontFamily` (in `App.xaml` + all `ThemeDictionaries` of `Styles.xaml`), and implicit `TextBlock`/`RichTextBlock` styles, with `Segoe UI Variable Text, Segoe UI` fallback for non-Latin scripts and `Segoe Fluent Icons` strictly preserved for icons.
- Native WinUI 3 Fluent 2 controls throughout (`SelectorBar` 4 tabs, WinUI 3 `Button`/`ComboBox`/`Slider`/`CheckBox` — never WinForms-looking buttons).
- Model delete trash button is sized cleanly (`34×32`, `Padding="0"`, `<FontIcon>`) so the icon is never clipped.
- Clicking **`Apply`** saves changes and **closes** the Settings window cleanly.
