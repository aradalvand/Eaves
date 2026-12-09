using System.Buffers;
using System.Runtime.InteropServices;

namespace ThirdEar.App.Interop;

public interface IClipboardService
{
    /// <summary>
    /// Standard user-triggered clipboard copy (included in Windows Clipboard History).
    /// </summary>
    bool TryCopyText(string text);

    /// <summary>
    /// Mutates the active clipboard content in place without adding a new entry to
    /// Windows Clipboard History (Win+V) or Cloud Clipboard sync. Used by Auto-Copy mode
    /// so Ctrl+V always pastes the latest live transcript without cluttering clipboard history.
    /// </summary>
    bool TryUpdateLiveClipboard(string text);
}

/// <summary>
/// Non-reentrant, retry-hardened Win32 clipboard service.
/// Uses pure Win32 OpenClipboard / SetClipboardData and Microsoft's CanIncludeInClipboardHistory /
/// CanUploadToCloudClipboard / ExcludeClipboardContentFromMonitorProcessing formats for live updates.
/// </summary>
public sealed class Win32ClipboardService : IClipboardService
{
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;
    private const uint GmemZeroInit = 0x0040;

    private static readonly uint CfCanIncludeInHistory = RegisterClipboardFormatW("CanIncludeInClipboardHistory");
    private static readonly uint CfCanUploadToCloud = RegisterClipboardFormatW("CanUploadToCloudClipboard");
    private static readonly uint CfExcludeFromMonitor = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    public bool TryCopyText(string text) => TryWriteClipboard(text, excludeFromHistory: false);

    public bool TryUpdateLiveClipboard(string text) => TryWriteClipboard(text, excludeFromHistory: true);

    private static bool TryWriteClipboard(string text, bool excludeFromHistory)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        ReadOnlySpan<int> retryDelaysMs = [2, 4, 6, 8, 12];
        for (int attempt = 0; attempt <= retryDelaysMs.Length; attempt++)
        {
            if (!OpenClipboard(IntPtr.Zero))
            {
                if (attempt < retryDelaysMs.Length)
                    Thread.Sleep(retryDelaysMs[attempt]);
                continue;
            }

            try
            {
                if (!EmptyClipboard())
                    return false;

                int byteCount = (text.Length + 1) * sizeof(char);
                IntPtr hText = GlobalAlloc(GmemMoveable, (UIntPtr)byteCount);
                if (hText == IntPtr.Zero)
                    return false;

                IntPtr ptr = GlobalLock(hText);
                if (ptr == IntPtr.Zero)
                {
                    _ = GlobalFree(hText);
                    return false;
                }

                char[] rented = ArrayPool<char>.Shared.Rent(text.Length);
                try
                {
                    text.CopyTo(0, rented, 0, text.Length);
                    Marshal.Copy(rented, 0, ptr, text.Length);
                    Marshal.WriteInt16(ptr, text.Length * sizeof(char), 0);
                }
                finally
                {
                    ArrayPool<char>.Shared.Return(rented);
                    _ = GlobalUnlock(hText);
                }

                if (SetClipboardData(CfUnicodeText, hText) == IntPtr.Zero)
                {
                    _ = GlobalFree(hText);
                    return false;
                }

                if (excludeFromHistory)
                {
                    if (CfCanIncludeInHistory != 0)
                        SetDwordClipboardFormat(CfCanIncludeInHistory, 0);

                    if (CfCanUploadToCloud != 0)
                        SetDwordClipboardFormat(CfCanUploadToCloud, 0);

                    if (CfExcludeFromMonitor != 0)
                        SetDwordClipboardFormat(CfExcludeFromMonitor, 1);
                }

                return true;
            }
            finally
            {
                _ = CloseClipboard();
            }
        }

        return false;
    }

    private static void SetDwordClipboardFormat(uint format, int value)
    {
        IntPtr hMem = GlobalAlloc(GmemMoveable | GmemZeroInit, (UIntPtr)sizeof(int));
        if (hMem == IntPtr.Zero)
            return;

        if (value != 0)
        {
            IntPtr ptr = GlobalLock(hMem);
            if (ptr == IntPtr.Zero)
            {
                _ = GlobalFree(hMem);
                return;
            }

            try
            {
                Marshal.WriteInt32(ptr, value);
            }
            finally
            {
                _ = GlobalUnlock(hMem);
            }
        }

        if (SetClipboardData(format, hMem) == IntPtr.Zero)
            _ = GlobalFree(hMem);
    }
}
