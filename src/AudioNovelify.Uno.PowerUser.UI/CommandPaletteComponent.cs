using AudioNovelify.Uno.PowerUser;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.PowerUser.UI;

/// <summary>
/// Self-contained command palette overlay for the AudioNovelify app.
///
/// Wiring constraint honored: this component renders the palette from a
/// PowerUserController and nothing else. The host (AudioNovelifyApp or
/// Program.cs host callback) supplies the controller and composes
/// WithModal(page, overlay.Build()) when the palette state is Open.
///
/// Key capture: global Ctrl+K / Ctrl+S are attached to the window root via
/// AttachWindowKeyHandler (PreviewKeyDown on the window content). While the
/// palette is open, Escape / arrows / Enter are consumed by the shared
/// KeyboardShortcutService router; printable keys fall through to the search
/// TextBox, whose TextChanged drives PaletteStateMachine.SetQuery.
/// </summary>
public sealed class CommandPaletteComponent
{
    private readonly PowerUserController _controller;

    private readonly Action? _onChanged;

    /// <param name="controller">Palette state and command registry.</param>
    /// <param name="onChanged">
    /// Called after the overlay mutates palette state itself (typing, clicking),
    /// which the state machine does not announce.
    /// </param>
    public CommandPaletteComponent(PowerUserController controller, Action? onChanged = null)
    {
        ArgumentNullException.ThrowIfNull(controller);
        _controller = controller;
        _onChanged = onChanged;
    }

    public PowerUserController Controller => _controller;

    /// <summary>True when the palette should render (host gates on this).</summary>
    public bool IsOpen => _controller.Palette.State == PaletteState.Open;

    /// <summary>
    /// Renders the full-screen palette overlay (backdrop + centered card).
    /// Call only when <see cref="IsOpen"/>; the host shows nothing otherwise.
    /// </summary>
    public Element Build()
    {
        var state = _controller.Palette;
        var results = state.Results;
        var selected = state.SelectedIndex;

        Element QueryBox() =>
            TextBox(state.Query, q =>
                {
                    if (q == state.Query)
                        return;
                    state.SetQuery(q);
                    _onChanged?.Invoke();
                },
                placeholderText: "Type a command...",
                header: null)
            .AutomationName("Search commands")
            .AutomationId("palette-query")
            .OnMount(element => element.Loaded += (_, _) =>
                (element as Microsoft.UI.Xaml.Controls.Control)?.Focus(FocusState.Programmatic));

        Element ResultRow(PaletteCommand cmd, int index)
        {
            var isSelected = index == selected;
            var label = TextBlock(isSelected ? $"› {cmd.Title}" : cmd.Title)
                .FontSize(13.5)
                .Foreground(isSelected ? PaletteUI.AccentText : PaletteUI.TextPrimary);
            var group = string.IsNullOrWhiteSpace(cmd.Group)
                ? (Element)Empty()
                : TextBlock(cmd.Group!)
                    .FontSize(11.5)
                    .Foreground(PaletteUI.TextMuted);

            var row = HStack(10,
                label.VAlign(VerticalAlignment.Center),
                group.VAlign(VerticalAlignment.Center));

            // Background accepts ThemeRef directly (resolved via {ThemeResource});
            // the ternary must therefore stay within ThemeRef-typed overloads.
            var bordered = Border(row)
                .Padding(12, 9)
                .CornerRadius(8);
            bordered = isSelected
                ? bordered.Background(PaletteUI.AccentSoft)
                : bordered.Background(PaletteUI.TransparentTheme());

            return Button(bordered, () =>
            {
                // Re-point selection at this row, then execute + close.
                var current = state.Results;
                for (var i = 0; i < current.Count; i++)
                {
                    if (current[i].Id == cmd.Id)
                    {
                        state.MoveSelection(i - state.SelectedIndex);
                        break;
                    }
                }
                _ = state.ExecuteSelectedAsync();
                _onChanged?.Invoke();
            })
            .AutomationName(isSelected ? $"{cmd.Title}, selected" : cmd.Title)
            .AutomationId($"palette-{cmd.Id}")
            .Padding(0)
            .Background(PaletteUI.Transparent())
            .HAlign(HorizontalAlignment.Stretch);
        }

        Element ResultList()
        {
            if (results.Count == 0)
                return PaletteUI.MutedText("No matching commands.");

            // Window the list around the selection so arrow keys never move it off screen.
            const int Visible = 9;
            var first = Math.Clamp(selected - Visible / 2, 0, Math.Max(0, results.Count - Visible));
            var last = Math.Min(results.Count, first + Visible);
            var rows = new List<Element>(Visible + 1);
            for (var i = first; i < last; i++)
                rows.Add(ResultRow(results[i], i));
            if (results.Count > Visible)
                rows.Add(PaletteUI.MicroText($"{first + 1}-{last} of {results.Count} commands"));

            return VStack(2, rows.ToArray());
        }

        Element Header() => HStack(8,
            PaletteUI.SectionTitle("Command Palette"),
            PaletteUI.MicroText("Ctrl+K toggle - Esc close - Enter run"));

        var card = Border(VStack(14,
                Header(),
                PaletteUI.Divider(),
                QueryBox(),
                PaletteUI.Divider(),
                ResultList()))
            .Background(PaletteUI.Surface)
            .WithBorder(PaletteUI.BorderStrong, 1)
            .CornerRadius(14)
            .Padding(20)
            .MaxWidth(560)
            .HAlign(HorizontalAlignment.Stretch)
            .VAlign(VerticalAlignment.Center);

        var backdrop = Border(Empty())
            .Background(PaletteUI.ModalBackdrop)
            .HAlign(HorizontalAlignment.Stretch)
            .VAlign(VerticalAlignment.Stretch);

        var cardWrapper = Border(card)
            .Padding(24)
            .HAlign(HorizontalAlignment.Stretch)
            .VAlign(VerticalAlignment.Stretch);

        return Grid(
            columns: [GridSize.Star(1)],
            rows: [GridSize.Star(1)],
            children: [backdrop, cardWrapper]);
        // NOTE: Element is a Reactor descriptor, not a live control - per-element
        // key hooks would need Reactor's raw routed-handler escape hatch. The
        // supported capture path for this palette is AttachWindowKeyHandler
        // (window-level PreviewKeyDown), which also covers Ctrl+K / Ctrl+S.
    }

    /// <summary>
    /// Attaches the window-level PreviewKeyDown router so Ctrl+K / Ctrl+S work
    /// even when focus is inside a TextBox or the editor grid. Call once from
    /// the host configure callback after the window exists. Consumed keys set
    /// e.Handled; everything else falls through untouched.
    /// </summary>
    public void AttachWindowKeyHandler(Microsoft.UI.Xaml.Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (window.Content is FrameworkElement root)
            AttachKeyHandler(root);
    }

    /// <summary>Same as <see cref="AttachWindowKeyHandler"/> for a host that holds the root element.</summary>
    public void AttachKeyHandler(FrameworkElement root)
    {
        ArgumentNullException.ThrowIfNull(root);

        KeyEventHandler handler = (_, e) =>
        {
            var ctrl = Microsoft.UI.Input.InputKeyboardSource
                .GetKeyStateForCurrentThread(VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

            var consumed = _controller.HandleVirtualKey((int)e.Key, ctrl, ResolveContext(root));
            if (consumed)
                e.Handled = true;
        };

        root.PreviewKeyDown += handler;
    }

    /// <summary>
    /// Resolves the current keyboard context from the focused element: the
    /// nearest ancestor with AutomationProperties.Name = "editor" reports
    /// Editor. Hosts tag the script-grid root accordingly (see
    /// integration-notes.md).
    /// </summary>
    private static KeyboardContext ResolveContext(FrameworkElement root)
    {
        if (root.XamlRoot is null)
            return KeyboardContext.Global;

        var focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(root.XamlRoot)
            as DependencyObject;
        while (focused is not null)
        {
            // Buttons are skipped: the "Editor" nav button must keep its own Space key.
            if (focused is not Microsoft.UI.Xaml.Controls.Primitives.ButtonBase &&
                Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(focused)
                    .Equals("editor", StringComparison.OrdinalIgnoreCase))
                return KeyboardContext.Editor;
            focused = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(focused);
        }
        return KeyboardContext.Global;
    }
}

/// <summary>
/// Visible keyboard-shortcuts help panel (the documented fallback while global
/// key capture is not yet wired everywhere). Render inside any modal, or
/// register as a palette command. Pure display over
/// KeyboardShortcutService.Bindings, so it is exercised by unit tests through
/// the binding table even though Reactor rendering is not unit-testable here.
/// </summary>
public static class ShortcutHelpPanel
{
    public static Element Build(KeyboardShortcutService shortcuts)
    {
        ArgumentNullException.ThrowIfNull(shortcuts);

        var rows = new List<Element>();
        foreach (var group in shortcuts.GroupedBindings())
        {
            rows.Add(PaletteUI.NavGroupLabel(group.Key ?? "General"));
            foreach (var binding in group)
            {
                rows.Add(HStack(12,
                    Border(TextBlock(binding.Display).FontSize(12).SemiBold())
                        .Background(PaletteUI.SurfaceElevated)
                        .WithBorder(PaletteUI.Border, 1)
                        .CornerRadius(5)
                        .Padding(8, 3)
                        .MinWidth(70),
                    TextBlock(binding.Description)
                        .FontSize(12.5)
                        .Foreground(PaletteUI.TextSecondary)
                        .VAlign(VerticalAlignment.Center)));
            }
        }

        return VStack(8, rows.Cast<Element>().ToArray());
    }
}