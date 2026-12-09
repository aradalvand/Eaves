using System.Text;

namespace ThirdEar.Core.Shortcuts;

public sealed record HotkeyBinding(
    HotkeyAction Action,
    HotkeyModifiers Modifiers,
    uint VirtualKey,
    bool Enabled = true)
{
    public string DisplayGesture => FormatGesture(Modifiers, VirtualKey);

    public static string ActionDisplayName(HotkeyAction action) => action switch
    {
        HotkeyAction.CopyLastUtterance => "Copy Last Utterance",
        HotkeyAction.CopyRecentTranscript => "Copy Recent (Last 30s)",
        HotkeyAction.CopyAllTranscript => "Copy All Transcript",
        HotkeyAction.ToggleMicrophone => "Toggle Microphone",
        HotkeyAction.ToggleSystemAudio => "Toggle System Audio",
        HotkeyAction.PauseResume => "Pause / Resume",
        HotkeyAction.ClearTranscript => "Clear Transcript",
        HotkeyAction.ToggleVisibility => "Show / Hide Overlay",
        HotkeyAction.ToggleAutoCopy => "Toggle Auto-Copy Mode",
        _ => action.ToString()
    };

    public static IReadOnlyList<HotkeyBinding> CreateDefaults() =>
    [
        new(HotkeyAction.CopyLastUtterance, HotkeyModifiers.Control | HotkeyModifiers.Alt, 'C'),
        new(HotkeyAction.CopyRecentTranscript, HotkeyModifiers.Control | HotkeyModifiers.Alt | HotkeyModifiers.Shift, 'C'),
        new(HotkeyAction.CopyAllTranscript, HotkeyModifiers.Control | HotkeyModifiers.Alt, 'A'),
        new(HotkeyAction.ToggleMicrophone, HotkeyModifiers.Control | HotkeyModifiers.Alt, 'M'),
        new(HotkeyAction.ToggleSystemAudio, HotkeyModifiers.Control | HotkeyModifiers.Alt, 'S'),
        new(HotkeyAction.PauseResume, HotkeyModifiers.Control | HotkeyModifiers.Alt, 'P'),
        new(HotkeyAction.ClearTranscript, HotkeyModifiers.Control | HotkeyModifiers.Alt, 'X'),
        new(HotkeyAction.ToggleVisibility, HotkeyModifiers.Control | HotkeyModifiers.Alt, 'H'),
        new(HotkeyAction.ToggleAutoCopy, HotkeyModifiers.Control | HotkeyModifiers.Alt, 'O')
    ];

    public static string FormatGesture(HotkeyModifiers modifiers, uint vk)
    {
        var sb = new StringBuilder();
        if (modifiers.HasFlag(HotkeyModifiers.Control)) sb.Append("Ctrl+");
        if (modifiers.HasFlag(HotkeyModifiers.Alt)) sb.Append("Alt+");
        if (modifiers.HasFlag(HotkeyModifiers.Shift)) sb.Append("Shift+");
        if (modifiers.HasFlag(HotkeyModifiers.Win)) sb.Append("Win+");
        sb.Append(FormatVirtualKey(vk));
        return sb.ToString();
    }

    public static string FormatVirtualKey(uint vk) => vk switch
    {
        >= '0' and <= '9' => ((char)vk).ToString(),
        >= 'A' and <= 'Z' => ((char)vk).ToString(),
        >= 0x70 and <= 0x7B => $"F{vk - 0x6F}",
        0x20 => "Space",
        0x0D => "Enter",
        0x1B => "Esc",
        0x09 => "Tab",
        0x08 => "Backspace",
        0x2E => "Delete",
        0x2D => "Insert",
        0x24 => "Home",
        0x23 => "End",
        0x21 => "PgUp",
        0x22 => "PgDn",
        0x25 => "Left",
        0x26 => "Up",
        0x27 => "Right",
        0x28 => "Down",
        0xC0 => "`",
        0xBD => "-",
        0xBB => "=",
        0xDB => "[",
        0xDD => "]",
        0xDC => "\\",
        0xBA => ";",
        0xDE => "'",
        0xBC => ",",
        0xBE => ".",
        0xBF => "/",
        _ => $"VK_{vk:X2}"
    };
}
