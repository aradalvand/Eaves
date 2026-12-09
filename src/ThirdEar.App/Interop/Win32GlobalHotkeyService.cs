using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using ThirdEar.Core.Shortcuts;

namespace ThirdEar.App.Interop;

/// <summary>
/// Bulletproof Windows global hotkey manager for WinUI 3:
/// 1. Owns a dedicated invisible Win32 HWND_MESSAGE window on the UI thread, completely
///    decoupled from MainWindow visibility, backdrops, and focus.
/// 2. Receives OS WM_HOTKEY directly via its native WndProc.
/// 3. Keeps an ultra-lightweight non-blocking WH_KEYBOARD_LL safety net so shortcuts still
///    work if another app claimed RegisterHotKey (error 1409) or WM_HOTKEY is swallowed.
/// </summary>
public sealed class Win32GlobalHotkeyService : IGlobalHotkeyService
{
    private const uint WmHotkey = 0x0312;
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const int WhKeyboardLl = 13;
    private const uint ModNoRepeat = 0x4000;
    private const uint LlkhfInjected = 0x00000010;
    private static readonly IntPtr HwndMessage = new(-3);

    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12; // Alt
    private const int VkLWin = 0x5B;
    private const int VkRWin = 0x5C;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WndClassEx lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    private readonly Dictionary<int, HotkeyAction> _registeredIds = [];
    private readonly Dictionary<HotkeyAction, long> _lastFiredTickByAction = [];
    private readonly WndProcDelegate _wndProc;
    private readonly LowLevelKeyboardProc _llHookProc;
    private readonly string _windowClassName = $"ThirdEar_HotkeySink_{Environment.ProcessId}";

    private volatile HotkeyBinding[] _activeBindings = [];
    private volatile HashSet<HotkeyAction> _osRegisteredActions = [];

    private DispatcherQueue? _dispatcherQueue;
    private IntPtr _hInstance;
    private IntPtr _hwnd;
    private IntPtr _llHookHandle;
    private HotkeyAction _lastLlAction;
    private long _lastLlTick;
    private bool _classRegistered;
    private bool _disposed;

    public Win32GlobalHotkeyService()
    {
        _wndProc = MessageWindowProc;
        _llHookProc = LowLevelKeyboardCallback;
    }

    public bool IsSuspended { get; set; }

    public event EventHandler<HotkeyAction>? HotkeyPressed;

    /// <summary>
    /// Creates the dedicated Win32 HWND_MESSAGE sink and low-level keyboard safety hook on the UI thread.
    /// Must be called on the WinUI DispatcherQueue thread.
    /// </summary>
    public void Initialize(DispatcherQueue dispatcherQueue)
    {
        if (_disposed || _hwnd != IntPtr.Zero)
            return;

        _dispatcherQueue = dispatcherQueue;
        _hInstance = GetModuleHandleW(null);

        var wc = new WndClassEx
        {
            cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
            lpfnWndProc = _wndProc,
            hInstance = _hInstance,
            lpszClassName = _windowClassName
        };

        if (RegisterClassExW(ref wc) != 0)
        {
            _classRegistered = true;
            _hwnd = CreateWindowExW(
                0, _windowClassName, "ThirdEar_GlobalHotkeySink", 0,
                0, 0, 0, 0,
                HwndMessage, IntPtr.Zero, _hInstance, IntPtr.Zero);
        }

        // Install lightweight low-level keyboard hook as a non-blocking safety net
        try
        {
            _llHookHandle = SetWindowsHookExW(WhKeyboardLl, _llHookProc, _hInstance, 0);
        }
        catch
        {
            _llHookHandle = IntPtr.Zero;
        }
    }

    public IReadOnlyList<HotkeyRegistrationResult> ApplyBindings(IEnumerable<HotkeyBinding> bindings)
    {
        var list = bindings.ToList();
        if (_disposed)
            return [];

        if (_dispatcherQueue is not null && !_dispatcherQueue.HasThreadAccess)
        {
            IReadOnlyList<HotkeyRegistrationResult> result = [];
            using var done = new ManualResetEventSlim(false);
            if (_dispatcherQueue.TryEnqueue(() =>
            {
                try { result = ApplyBindingsOnUiThread(list); }
                finally { done.Set(); }
            }))
            {
                done.Wait(TimeSpan.FromSeconds(2));
            }
            return result;
        }

        return ApplyBindingsOnUiThread(list);
    }

    private IReadOnlyList<HotkeyRegistrationResult> ApplyBindingsOnUiThread(List<HotkeyBinding> bindings)
    {
        UnregisterAllOnUiThread();

        var results = new List<HotkeyRegistrationResult>(bindings.Count);
        var enabledBindings = new List<HotkeyBinding>(bindings.Count);
        var osRegistered = new HashSet<HotkeyAction>();

        foreach (var binding in bindings)
        {
            if (!binding.Enabled || binding.VirtualKey == 0)
            {
                results.Add(new HotkeyRegistrationResult(binding.Action, true));
                continue;
            }

            enabledBindings.Add(binding);

            if (_hwnd == IntPtr.Zero)
            {
                results.Add(new HotkeyRegistrationResult(
                    binding.Action,
                    _llHookHandle != IntPtr.Zero,
                    _llHookHandle != IntPtr.Zero ? "Active (hook)" : "Hotkey sink not initialized."));
                continue;
            }

            int id = 0x3E00 + (int)binding.Action;
            uint modsWithNoRepeat = (uint)binding.Modifiers | ModNoRepeat;
            bool ok = RegisterHotKey(_hwnd, id, modsWithNoRepeat, binding.VirtualKey);

            if (!ok && Marshal.GetLastWin32Error() == 87) // ERROR_INVALID_PARAMETER
            {
                ok = RegisterHotKey(_hwnd, id, (uint)binding.Modifiers, binding.VirtualKey);
            }

            if (ok)
            {
                _registeredIds[id] = binding.Action;
                osRegistered.Add(binding.Action);
                results.Add(new HotkeyRegistrationResult(binding.Action, true));
            }
            else
            {
                int err = Marshal.GetLastWin32Error();
                if (_llHookHandle != IntPtr.Zero)
                {
                    results.Add(new HotkeyRegistrationResult(
                        binding.Action,
                        true,
                        err == 1409 ? "Active (shared hook)" : $"Active (hook, Win32 {err})"));
                }
                else
                {
                    string msg = err == 1409
                        ? $"{binding.DisplayGesture} is already in use by another app."
                        : $"Could not register {binding.DisplayGesture} (Win32 error {err}).";
                    results.Add(new HotkeyRegistrationResult(binding.Action, false, msg));
                }
            }
        }

        _activeBindings = enabledBindings.ToArray();
        _osRegisteredActions = osRegistered;
        return results;
    }

    public void UnregisterAll()
    {
        if (_dispatcherQueue is not null && !_dispatcherQueue.HasThreadAccess)
        {
            using var done = new ManualResetEventSlim(false);
            if (_dispatcherQueue.TryEnqueue(() =>
            {
                try { UnregisterAllOnUiThread(); }
                finally { done.Set(); }
            }))
            {
                done.Wait(TimeSpan.FromSeconds(1));
            }
            return;
        }

        UnregisterAllOnUiThread();
    }

    private void UnregisterAllOnUiThread()
    {
        if (_hwnd != IntPtr.Zero)
        {
            foreach (int id in _registeredIds.Keys)
                _ = UnregisterHotKey(_hwnd, id);
        }

        _registeredIds.Clear();
        _activeBindings = [];
        _osRegisteredActions = [];
    }

    private IntPtr MessageWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmHotkey && _registeredIds.TryGetValue(wParam.ToInt32(), out var action))
        {
            FireActionIfNotDuplicate(action);
            return IntPtr.Zero;
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private IntPtr LowLevelKeyboardCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            int msg = wParam.ToInt32();
            if (nCode >= 0 && !IsSuspended && (msg == WmKeyDown || msg == WmSysKeyDown))
            {
                uint vk = unchecked((uint)Marshal.ReadInt32(lParam, 0));
                uint flags = unchecked((uint)Marshal.ReadInt32(lParam, 8));

                if ((flags & LlkhfInjected) == 0)
                {
                    var bindings = _activeBindings;
                    if (bindings.Length > 0)
                    {
                        var currentMods = ReadCurrentModifiers();
                        for (int i = 0; i < bindings.Length; i++)
                        {
                            var b = bindings[i];
                            if (b.VirtualKey == vk && b.Modifiers == currentMods)
                            {
                                var action = b.Action;
                                long nowTick = Environment.TickCount64;
                                if (action != _lastLlAction || (nowTick - _lastLlTick) >= 220)
                                {
                                    _lastLlAction = action;
                                    _lastLlTick = nowTick;
                                    bool hasOsReg = _osRegisteredActions.Contains(action);
                                    ScheduleFallbackFire(action, delayMs: hasOsReg ? 45 : 0);
                                }
                                break;
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // Never throw across native hook boundary
        }

        return CallNextHookEx(_llHookHandle, nCode, wParam, lParam);
    }

    private static HotkeyModifiers ReadCurrentModifiers()
    {
        var mods = HotkeyModifiers.None;
        if ((GetAsyncKeyState(VkControl) & 0x8000) != 0) mods |= HotkeyModifiers.Control;
        if ((GetAsyncKeyState(VkMenu) & 0x8000) != 0) mods |= HotkeyModifiers.Alt;
        if ((GetAsyncKeyState(VkShift) & 0x8000) != 0) mods |= HotkeyModifiers.Shift;
        if (((GetAsyncKeyState(VkLWin) | GetAsyncKeyState(VkRWin)) & 0x8000) != 0) mods |= HotkeyModifiers.Win;
        return mods;
    }

    private void ScheduleFallbackFire(HotkeyAction action, int delayMs)
    {
        var queue = _dispatcherQueue;
        if (queue is null || _disposed)
            return;

        if (delayMs <= 0)
        {
            _ = queue.TryEnqueue(() => FireActionIfNotDuplicate(action));
            return;
        }

        _ = Task.Delay(delayMs).ContinueWith(static (t, state) =>
        {
            var (self, q, act) = ((Win32GlobalHotkeyService, DispatcherQueue, HotkeyAction))state!;
            if (!self._disposed)
                q.TryEnqueue(() => self.FireActionIfNotDuplicate(act));
        }, (this, queue, action), TaskScheduler.Default);
    }

    public void FireActionIfNotDuplicate(HotkeyAction action)
    {
        if (IsSuspended || _disposed)
            return;

        long now = Environment.TickCount64;
        if (_lastFiredTickByAction.TryGetValue(action, out long prev) && (now - prev) < 220)
            return;

        _lastFiredTickByAction[action] = now;
        HotkeyPressed?.Invoke(this, action);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        UnregisterAllOnUiThread();

        if (_llHookHandle != IntPtr.Zero)
        {
            _ = UnhookWindowsHookEx(_llHookHandle);
            _llHookHandle = IntPtr.Zero;
        }

        if (_hwnd != IntPtr.Zero)
        {
            _ = DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        if (_classRegistered)
        {
            _ = UnregisterClassW(_windowClassName, _hInstance);
            _classRegistered = false;
        }
    }
}
