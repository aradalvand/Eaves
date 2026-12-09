using System.Runtime.InteropServices;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using ThirdEar.Core.Settings;
using WinRT.Interop;

namespace ThirdEar.App.Interop;

/// <summary>
/// Configures authentic WinUI 3 SystemBackdrops (DesktopAcrylic / Mica), Win32 DWM dark frame &amp;
/// rounded corners, layered window opacity, native borderless drag-move, and DPI-aware MinTrackSize.
/// </summary>
public static class DwmBackdropHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    private const int GwlExStyle = -20;
    private const long WsExLayered = 0x00080000L;
    private const uint LwaAlpha = 0x00000002;

    private const uint WmGetMinMaxInfo = 0x0024;
    private const int GwlpHwndParent = -8;
    private const int VkLButton = 0x01;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private static readonly IntPtr HwndTop = IntPtr.Zero;
    private static readonly IntPtr HwndTopMost = new(-1);
    private static readonly IntPtr HwndNoTopMost = new(-2);

    private const int SwHide = 0;
    private const int SwShow = 5;
    private const int SwMinimize = 6;
    private const int SwRestore = 9;
    private const uint MbOk = 0x00000000;
    private const uint MbIconInformation = 0x00000040;

    [StructLayout(LayoutKind.Sequential)]
    private struct Point32
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Point32 Reserved;
        public Point32 MaxSize;
        public Point32 MaxPosition;
        public Point32 MinTrackSize;
        public Point32 MaxTrackSize;
    }

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point32 lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    public static IntPtr GetHwnd(Window window) => WindowNative.GetWindowHandle(window);

    public static double GetDpiScale(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return 1.0;
        uint dpi = GetDpiForWindow(hwnd);
        return dpi > 0 ? dpi / 96.0 : 1.0;
    }

    public static void ApplyBackdrop(Window window, WindowBackdropPreference backdrop, bool isDark)
    {
        IntPtr hwnd = GetHwnd(window);
        if (hwnd != IntPtr.Zero)
        {
            int darkFlag = isDark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkFlag, sizeof(int));

            int cornerPref = DwmwcpRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPref, sizeof(int));
        }

        try
        {
            window.SystemBackdrop = backdrop switch
            {
                WindowBackdropPreference.Acrylic when DesktopAcrylicController.IsSupported() => new DesktopAcrylicBackdrop(),
                WindowBackdropPreference.Mica when MicaController.IsSupported() => new MicaBackdrop { Kind = MicaKind.Base },
                WindowBackdropPreference.Acrylic when MicaController.IsSupported() => new MicaBackdrop { Kind = MicaKind.Base },
                _ => null
            };
        }
        catch
        {
            window.SystemBackdrop = null;
        }
    }

    public static void SetWindowOpacity(IntPtr hwnd, double opacity)
    {
        if (hwnd == IntPtr.Zero)
            return;

        double clamped = Math.Clamp(opacity, 0.35, 1.0);
        long exStyle = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();

        if (clamped >= 0.995)
        {
            if ((exStyle & WsExLayered) != 0)
                _ = SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(exStyle & ~WsExLayered));
            return;
        }

        if ((exStyle & WsExLayered) == 0)
            _ = SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(exStyle | WsExLayered));

        byte alpha = (byte)Math.Clamp(Math.Round(clamped * 255.0), 80, 255);
        _ = SetLayeredWindowAttributes(hwnd, 0, alpha, LwaAlpha);
    }

    public static bool TryGetCursorPos(out int x, out int y)
    {
        if (GetCursorPos(out Point32 pt))
        {
            x = pt.X;
            y = pt.Y;
            return true;
        }

        x = 0;
        y = 0;
        return false;
    }

    public static bool IsLeftMouseButtonDown() => (GetAsyncKeyState(VkLButton) & 0x8000) != 0;

    public static void MoveWindow(IntPtr hwnd, int x, int y)
    {
        if (hwnd != IntPtr.Zero)
            _ = SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }

    public static void SetOwnerWindow(IntPtr ownedHwnd, IntPtr ownerHwnd)
    {
        if (ownedHwnd != IntPtr.Zero && ownerHwnd != IntPtr.Zero)
            _ = SetWindowLongPtr(ownedHwnd, GwlpHwndParent, ownerHwnd);
    }

    public static void BringToFront(IntPtr hwnd, bool topmost)
    {
        if (hwnd == IntPtr.Zero)
            return;

        _ = ShowWindow(hwnd, IsIconic(hwnd) ? SwRestore : SwShow);
        _ = SetWindowPos(
            hwnd,
            topmost ? HwndTopMost : HwndNoTopMost,
            0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpShowWindow);
        if (!topmost)
            _ = SetWindowPos(hwnd, HwndTop, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
        _ = SetForegroundWindow(hwnd);
    }

    public static void HideWindow(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero)
            _ = ShowWindow(hwnd, SwHide);
    }

    public static void MinimizeWindow(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero)
            _ = ShowWindow(hwnd, SwMinimize);
    }

    public static void ShowAndActivateWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return;

        _ = ShowWindow(hwnd, IsIconic(hwnd) ? SwRestore : SwShow);
        _ = SetForegroundWindow(hwnd);
    }

    public static bool IsWindowShownAndNotMinimized(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && IsWindowVisible(hwnd) && !IsIconic(hwnd);

    public static bool IsForegroundWindow(IntPtr hwnd) =>
        hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd;

    public static void ShowInfoMessageBox(string text, string caption) =>
        _ = MessageBoxW(IntPtr.Zero, text, caption, MbOk | MbIconInformation);

    public static IDisposable InstallMinSizeConstraint(IntPtr hwnd, int minWidthDip, int minHeightDip) =>
        new MinSizeSubclassHandle(hwnd, minWidthDip, minHeightDip);

    private sealed class MinSizeSubclassHandle : IDisposable
    {
        private static readonly UIntPtr SubclassId = new(0x3E11);
        private readonly IntPtr _hwnd;
        private readonly int _minW;
        private readonly int _minH;
        private readonly SubclassProc _proc;
        private bool _disposed;

        public MinSizeSubclassHandle(IntPtr hwnd, int minW, int minH)
        {
            _hwnd = hwnd;
            _minW = minW;
            _minH = minH;
            _proc = OnWndProc;
            if (_hwnd != IntPtr.Zero)
                _ = SetWindowSubclass(_hwnd, _proc, SubclassId, IntPtr.Zero);
        }

        private IntPtr OnWndProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData)
        {
            if (uMsg == WmGetMinMaxInfo && lParam != IntPtr.Zero)
            {
                double scale = GetDpiScale(hWnd);
                var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
                mmi.MinTrackSize.X = Math.Max(mmi.MinTrackSize.X, (int)Math.Round(_minW * scale));
                mmi.MinTrackSize.Y = Math.Max(mmi.MinTrackSize.Y, (int)Math.Round(_minH * scale));
                Marshal.StructureToPtr(mmi, lParam, fDeleteOld: false);
                return IntPtr.Zero;
            }

            return DefSubclassProc(hWnd, uMsg, wParam, lParam);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_hwnd != IntPtr.Zero)
                _ = RemoveWindowSubclass(_hwnd, _proc, SubclassId);
        }
    }
}
