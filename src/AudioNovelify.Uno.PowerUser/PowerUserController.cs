namespace AudioNovelify.Uno.PowerUser;

/// <summary>
/// Host-agnostic controller that owns the palette state machine + keyboard
/// service + registry wiring, and raises events the Reactor overlay component
/// subscribes to. Keeping this separate from the UI element makes the whole
/// feature testable and lets the editor surface reuse it.
/// </summary>
public sealed class PowerUserController
{
    public PowerUserController(CommandRegistry? registry = null)
    {
        Registry = registry ?? new CommandRegistry();
        Palette = new PaletteStateMachine(Registry);
        Shortcuts = new KeyboardShortcutService(Registry, Palette);

        Registry.Changed += () => RaiseChanged();
    }

    public CommandRegistry Registry { get; }
    public PaletteStateMachine Palette { get; }
    public KeyboardShortcutService Shortcuts { get; }

    /// <summary>Raised on any state change (open/close/query/selection) — overlay re-renders on this.</summary>
    public event Action? StateChanged;

    /// <summary>
    /// Routes a key press from the host element's PreviewKeyDown.
    /// Returns true when consumed (host should set e.Handled = true).
    /// </summary>
    public bool HandleKey(string key, bool ctrl, KeyboardContext context)
    {
        var outcome = Shortcuts.Feed(key, ctrl, context);
        var consumed = outcome == ShortcutOutcome.Handled;
        if (consumed)
            RaiseChanged();
        return consumed;
    }

    /// <summary>
    /// Routes a native VirtualKey from the host (already unwrapped from args).
    /// Hosts with WinUI types can call this instead of mapping names themselves.
    /// </summary>
    public bool HandleVirtualKey(int virtualKey, bool ctrl, KeyboardContext context)
    {
        var name = VirtualKeyName(virtualKey);
        return name is null ? false : HandleKey(name, ctrl, context);
    }

    private void RaiseChanged() => StateChanged?.Invoke();

    /// <summary>
    /// Maps the WinUI VirtualKey int values we route to their routing names.
    /// Kept here (no WinUI reference) so the test project can pin the mapping.
    /// Values match Windows.System.VirtualKey.
    /// </summary>
    public static string? VirtualKeyName(int virtualKey) => virtualKey switch
    {
        0x41 => "a", 0x42 => "b", 0x43 => "c", 0x44 => "d", 0x45 => "e",
        0x46 => "f", 0x47 => "g", 0x48 => "h", 0x49 => "i", 0x4A => "j",
        0x4B => "k", 0x4C => "l", 0x4D => "m", 0x4E => "n", 0x4F => "o",
        0x50 => "p", 0x51 => "q", 0x52 => "r", 0x53 => "s", 0x54 => "t",
        0x55 => "u", 0x56 => "v", 0x57 => "w", 0x58 => "x", 0x59 => "y",
        0x5A => "z",
        0x20 => "space",
        0x26 => "up",
        0x28 => "down",
        0x21 => "pageup",
        0x22 => "pagedown",
        0x24 => "home",
        0x23 => "end",
        0x0D => "enter",
        0x1B => "escape",
        _ => null,
    };
}