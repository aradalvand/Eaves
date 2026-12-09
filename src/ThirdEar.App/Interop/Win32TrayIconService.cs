using System.Runtime.InteropServices;

namespace ThirdEar.App.Interop;

public readonly record struct TrayMenuItem(string? Label, Action? OnClick, bool IsSeparator = false)
{
    public static TrayMenuItem Separator() => new(null, null, IsSeparator: true);
    public static TrayMenuItem Action(string label, Action onClick) => new(label, onClick, IsSeparator: false);
}

/// <summary>
/// Pure Win32 Windows notification tray icon for WinUI 3 using Shell_NotifyIconW,
/// comctl32 SetWindowSubclass (for TaskbarCreated auto-restore + tray clicks),
/// zero-disk-I/O LoadImageW icon loading, and native Win32 popup context menus
/// (works reliably even when the main WinUI window is hidden in the tray).
/// </summary>
public sealed class Win32TrayIconService : IDisposable
{
    private const uint WmNull = 0x0000;
    private const uint WmUser = 0x0400;
    private const uint WmTrayCallback = WmUser + 0x55;
    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCmd = 0x0100;
    private const uint TpmNonotify = 0x0080;

    private static readonly UIntPtr SubclassId = new(0x3E22);
    private static readonly uint WmTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point32
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        public int fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapV5Header
    {
        public uint bV5Size;
        public int bV5Width;
        public int bV5Height;
        public ushort bV5Planes;
        public ushort bV5BitCount;
        public uint bV5Compression;
        public uint bV5SizeImage;
        public int bV5XPelsPerMeter;
        public int bV5YPelsPerMeter;
        public uint bV5ClrUsed;
        public uint bV5ClrImportant;
        public uint bV5RedMask;
        public uint bV5GreenMask;
        public uint bV5BlueMask;
        public uint bV5AlphaMask;
        public uint bV5CSType;
        public long bV5EndpointsA, bV5EndpointsB, bV5EndpointsC, bV5EndpointsD;
        public uint bV5EndpointsE;
        public uint bV5GammaRed;
        public uint bV5GammaGreen;
        public uint bV5GammaBlue;
        public uint bV5Intent;
        public uint bV5ProfileData;
        public uint bV5ProfileSize;
        public uint bV5Reserved;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImageW(IntPtr hInst, IntPtr name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconData lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point32 lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref IconInfo piconinfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapV5Header pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, IntPtr lpBits);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    private readonly SubclassProc _subclassProc;
    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private IReadOnlyList<TrayMenuItem> _menuItems = [];
    private string _lastTooltip = "ThirdEar";
    private bool _subclassed;
    private bool _added;
    private bool _disposed;

    public Win32TrayIconService()
    {
        _subclassProc = OnWndProc;
    }

    public event EventHandler? LeftClick;

    public void Initialize(IntPtr hwnd, string tooltip, IReadOnlyList<TrayMenuItem> menuItems)
    {
        if (hwnd == IntPtr.Zero || _disposed || _added)
            return;

        _hwnd = hwnd;
        _menuItems = menuItems;
        _lastTooltip = tooltip.Length > 127 ? tooltip[..127] : tooltip;
        _subclassed = SetWindowSubclass(_hwnd, _subclassProc, SubclassId, IntPtr.Zero);

        _hIcon = TryLoadExecutableTrayIcon();
        if (_hIcon == IntPtr.Zero)
            _hIcon = CreateGeneratedTrayIcon();

        AddNotifyIcon();
    }

    private void AddNotifyIcon()
    {
        if (_hwnd == IntPtr.Zero || _disposed)
            return;

        var data = new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NifMessage | NifIcon | NifTip,
            uCallbackMessage = WmTrayCallback,
            hIcon = _hIcon,
            szTip = _lastTooltip
        };

        _added = Shell_NotifyIconW(NimAdd, ref data);
    }

    public void UpdateTooltip(string tooltip)
    {
        _lastTooltip = tooltip.Length > 127 ? tooltip[..127] : tooltip;
        if (!_added || _hwnd == IntPtr.Zero)
            return;

        var data = new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NifTip,
            szTip = _lastTooltip
        };

        _ = Shell_NotifyIconW(NimModify, ref data);
    }

    private IntPtr OnWndProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData)
    {
        if (WmTaskbarCreated != 0 && uMsg == WmTaskbarCreated)
        {
            AddNotifyIcon();
            return IntPtr.Zero;
        }

        if (uMsg == WmTrayCallback)
        {
            int mouseMsg = unchecked((int)(lParam.ToInt64() & 0xFFFF));
            if (mouseMsg is WmLButtonUp or WmLButtonDblClk)
            {
                LeftClick?.Invoke(this, EventArgs.Empty);
                return IntPtr.Zero;
            }
            if (mouseMsg is WmRButtonUp or WmContextMenu)
            {
                ShowNativeContextMenu();
                return IntPtr.Zero;
            }
        }

        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    private void ShowNativeContextMenu()
    {
        if (_hwnd == IntPtr.Zero || _menuItems.Count == 0)
            return;

        IntPtr hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero)
            return;

        try
        {
            var actionsById = new Dictionary<uint, Action>(_menuItems.Count);
            uint nextId = 1001;

            foreach (var item in _menuItems)
            {
                if (item.IsSeparator)
                {
                    _ = AppendMenuW(hMenu, MfSeparator, UIntPtr.Zero, null);
                }
                else if (!string.IsNullOrEmpty(item.Label) && item.OnClick is not null)
                {
                    uint id = nextId++;
                    actionsById[id] = item.OnClick;
                    _ = AppendMenuW(hMenu, MfString, new UIntPtr(id), item.Label);
                }
            }

            _ = GetCursorPos(out Point32 pt);
            _ = SetForegroundWindow(_hwnd);
            uint chosen = TrackPopupMenuEx(hMenu, TpmRightButton | TpmReturnCmd | TpmNonotify, pt.X, pt.Y, _hwnd, IntPtr.Zero);
            _ = PostMessageW(_hwnd, WmNull, IntPtr.Zero, IntPtr.Zero);

            if (chosen != 0 && actionsById.TryGetValue(chosen, out var callback))
                callback();
        }
        finally
        {
            _ = DestroyMenu(hMenu);
        }
    }

    private static IntPtr TryLoadExecutableTrayIcon()
    {
        try
        {
            // Fast zero-disk-I/O path: load IDI_APPLICATION (32512) directly from the already-mapped PE image in RAM
            const uint imageIcon = 1;
            const uint lrDefaultColor = 0;
            IntPtr hMod = GetModuleHandleW(null);
            if (hMod != IntPtr.Zero)
            {
                IntPtr hMemIcon = LoadImageW(hMod, new IntPtr(32512), imageIcon, 16, 16, lrDefaultColor);
                if (hMemIcon != IntPtr.Zero)
                    return hMemIcon;
            }

            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                return IntPtr.Zero;

            var small = new IntPtr[1];
            uint count = ExtractIconExW(exePath, 0, null, small, 1);
            if (count > 0 && small[0] != IntPtr.Zero)
                return small[0];
        }
        catch
        {
            // Fall back to synthesized icon
        }

        return IntPtr.Zero;
    }

    private static IntPtr CreateGeneratedTrayIcon()
    {
        const int size = 32;
        var header = new BitmapV5Header
        {
            bV5Size = (uint)Marshal.SizeOf<BitmapV5Header>(),
            bV5Width = size,
            bV5Height = -size,
            bV5Planes = 1,
            bV5BitCount = 32,
            bV5Compression = 3,
            bV5RedMask = 0x00FF0000,
            bV5GreenMask = 0x0000FF00,
            bV5BlueMask = 0x000000FF,
            bV5AlphaMask = 0xFF000000
        };

        IntPtr hColor = CreateDIBSection(IntPtr.Zero, ref header, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (hColor == IntPtr.Zero || bits == IntPtr.Zero)
            return IntPtr.Zero;

        var pixels = new uint[size * size];

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = MathF.Max(MathF.Abs(x - 15.5f) - 8.5f, 0f);
                float dy = MathF.Max(MathF.Abs(y - 15.5f) - 8.5f, 0f);
                float dist = MathF.Sqrt(dx * dx + dy * dy);
                if (dist > 6.5f)
                {
                    pixels[y * size + x] = 0x00000000;
                    continue;
                }

                uint color = dist > 5.3f ? 0xFF3A4252 : 0xFF181C24;
                bool barLeft = x is >= 7 and <= 10 && y is >= 11 and <= 21;
                bool barMid = x is >= 14 and <= 17 && y is >= 7 and <= 25;
                bool barRight = x is >= 21 and <= 24 && y is >= 11 and <= 21;

                if (barLeft) color = 0xFF38BDF8;
                else if (barMid) color = 0xFFF8FAFC;
                else if (barRight) color = 0xFF34D399;

                pixels[y * size + x] = color;
            }
        }

        Marshal.Copy(Array.ConvertAll(pixels, static u => unchecked((int)u)), 0, bits, pixels.Length);

        IntPtr hMask = CreateBitmap(size, size, 1, 1, IntPtr.Zero);
        if (hMask == IntPtr.Zero)
        {
            _ = DeleteObject(hColor);
            return IntPtr.Zero;
        }

        var iconInfo = new IconInfo
        {
            fIcon = 1,
            hbmColor = hColor,
            hbmMask = hMask
        };

        IntPtr hIcon = CreateIconIndirect(ref iconInfo);
        _ = DeleteObject(hColor);
        _ = DeleteObject(hMask);
        return hIcon;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        if (_added && _hwnd != IntPtr.Zero)
        {
            var data = new NotifyIconData
            {
                cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
                hWnd = _hwnd,
                uID = 1
            };
            _ = Shell_NotifyIconW(NimDelete, ref data);
            _added = false;
        }

        if (_hIcon != IntPtr.Zero)
        {
            _ = DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }

        if (_subclassed && _hwnd != IntPtr.Zero)
        {
            _ = RemoveWindowSubclass(_hwnd, _subclassProc, SubclassId);
            _subclassed = false;
        }

        _hwnd = IntPtr.Zero;
    }
}
