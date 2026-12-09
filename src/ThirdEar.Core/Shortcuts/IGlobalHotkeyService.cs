namespace ThirdEar.Core.Shortcuts;

public sealed record HotkeyRegistrationResult(
    HotkeyAction Action,
    bool Succeeded,
    string? ErrorMessage = null);

public interface IGlobalHotkeyService : IDisposable
{
    bool IsSuspended { get; set; }

    event EventHandler<HotkeyAction>? HotkeyPressed;

    IReadOnlyList<HotkeyRegistrationResult> ApplyBindings(IEnumerable<HotkeyBinding> bindings);
    void UnregisterAll();
}
