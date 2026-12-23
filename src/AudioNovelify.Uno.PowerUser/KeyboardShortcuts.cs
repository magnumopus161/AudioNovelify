namespace AudioNovelify.Uno.PowerUser;

/// <summary>
/// Which UI surface currently owns key handling. The host (AudioNovelifyApp /
/// EditorComponent) reports it so the router can dispatch surface keys.
/// </summary>
public enum KeyboardContext
{
    /// <summary>Any page. Ctrl+K (palette) and Ctrl+S (save) work here.</summary>
    Global,

    /// <summary>Script editor grid. Adds R / Space / arrows.</summary>
    Editor,
}

/// <summary>
/// Result of routing one key press. The Reactor host uses this to decide
/// whether to mark the event handled.
/// </summary>
public enum ShortcutOutcome
{
    /// <summary>No binding matched; let the event fall through.</summary>
    Unhandled,

    /// <summary>A binding ran and consumed the event.</summary>
    Handled,
}

/// <summary>
/// A bound action with a human-readable display form for the help panel.
/// </summary>
public sealed record ShortcutBinding(
    string Id,
    string Display,
    string Description,
    KeyboardContext Context,
    string? Group = null);

/// <summary>
/// Central keyboard-shortcut service.
///
/// LIMITATION (documented per brief): Microsoft.UI.Reactor 0.1.1 has no
/// app-level global key hook — its own navigation back-button support
/// (UseSystemBackButton) attaches handlers per-window/per-element. This
/// service therefore routes key events that a host element forwards to it
/// (e.g. a focused Border/Grid with PreviewKeyDown, or the palette overlay).
/// Bindings marked Context.Global work wherever the host forwards events;
/// Editor keys require the editor surface to forward while focused.
/// The fallback is a visible "Keyboard shortcuts" help panel
/// (RenderShortcutHelp) so users can discover keys even before full wiring.
///
/// All dispatch is pure and testable: Feed(key, modifiers, context) -> outcome.
/// </summary>
public sealed class KeyboardShortcutService
{
    private readonly CommandRegistry _registry;
    private readonly PaletteStateMachine _palette;
    private readonly List<ShortcutBinding> _bindings = [];

    // Optional surface handlers set by the host when it wires real behavior.
    private Action? _onRerenderSelected;   // R in Editor
    private Action? _onPlayActiveTake;     // Space in Editor
    private Action<int>? _onMoveRow;       // arrows in Editor (delta +/-1)
    private Action? _onSaveFlush;          // Ctrl+S anywhere

    public KeyboardShortcutService(CommandRegistry registry, PaletteStateMachine palette)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(palette);
        _registry = registry;
        _palette = palette;

        _bindings.Add(new ShortcutBinding(
            "palette.toggle", "Ctrl+K", "Open command palette", KeyboardContext.Global, "General"));
        _bindings.Add(new ShortcutBinding(
            "save.flush", "Ctrl+S", "Save / flush editor state", KeyboardContext.Global, "General"));
        _bindings.Add(new ShortcutBinding(
            "palette.close", "Esc", "Close palette", KeyboardContext.Global, "General"));
        _bindings.Add(new ShortcutBinding(
            "editor.rerender", "R", "Re-render selected row", KeyboardContext.Editor, "Editor"));
        _bindings.Add(new ShortcutBinding(
            "editor.play", "Space", "Play active take (opens file when no player)", KeyboardContext.Editor, "Editor"));
        _bindings.Add(new ShortcutBinding(
            "editor.move", "↑ / ↓", "Move row selection", KeyboardContext.Editor, "Editor"));
    }

    /// <summary>Display-ready binding table for the help panel.</summary>
    public IReadOnlyList<ShortcutBinding> Bindings => _bindings.ToList();

    public void SetSurfaceHandlers(
        Action? rerenderSelected = null,
        Action? playActiveTake = null,
        Action<int>? moveRow = null,
        Action? saveFlush = null)
    {
        _onRerenderSelected = rerenderSelected;
        _onPlayActiveTake = playActiveTake;
        _onMoveRow = moveRow;
        _onSaveFlush = saveFlush;
    }

    /// <summary>
    /// Routes a key press. <paramref name="key"/> is a raw key name normalized
    /// internally ("k", "K", "ctrl+k" all accepted for Ctrl+K; "space", "up",
    /// "down", "escape", "s", "r"). <paramref name="ctrl"/> marks the Ctrl
    /// modifier. Returns whether the event was consumed.
    /// </summary>
    public ShortcutOutcome Feed(string key, bool ctrl, KeyboardContext context)
    {
        if (string.IsNullOrWhiteSpace(key))
            return ShortcutOutcome.Unhandled;

        var normalized = key.Trim().ToLowerInvariant();

        // Palette owns the keyboard while open: Esc closes, arrows/space/enter
        // drive the palette, everything else falls through to the query box.
        if (_palette.State == PaletteState.Open)
        {
            if (ctrl && normalized == "k")
            {
                _palette.Close();
                return ShortcutOutcome.Handled;
            }

            switch (normalized)
            {
                case "escape":
                case "esc":
                    _palette.Close();
                    return ShortcutOutcome.Handled;
                case "up":
                    _palette.MoveSelectionUp();
                    return ShortcutOutcome.Handled;
                case "down":
                    _palette.MoveSelectionDown();
                    return ShortcutOutcome.Handled;
                case "enter":
                    _ = _palette.ExecuteSelectedAsync();
                    return ShortcutOutcome.Handled;
                default:
                    // Let the palette's own text box consume printable keys.
                    return ShortcutOutcome.Unhandled;
            }
        }

        if (ctrl && normalized == "k")
        {
            _palette.Open();
            return ShortcutOutcome.Handled;
        }

        if (ctrl && normalized == "s")
        {
            _onSaveFlush?.Invoke();
            return ShortcutOutcome.Handled;
        }

        if (context == KeyboardContext.Editor && !ctrl)
        {
            switch (normalized)
            {
                case "r":
                    _onRerenderSelected?.Invoke();
                    return ShortcutOutcome.Handled;
                case "space":
                    _onPlayActiveTake?.Invoke();
                    return ShortcutOutcome.Handled;
                case "up":
                    _onMoveRow?.Invoke(-1);
                    return ShortcutOutcome.Handled;
                case "down":
                    _onMoveRow?.Invoke(+1);
                    return ShortcutOutcome.Handled;
                default:
                    return ShortcutOutcome.Unhandled;
            }
        }

        return ShortcutOutcome.Unhandled;
    }

    /// <summary>Rows for the visible help panel, grouped by binding group.</summary>
    public IEnumerable<IGrouping<string?, ShortcutBinding>> GroupedBindings() =>
        _bindings.GroupBy(b => b.Group);
}