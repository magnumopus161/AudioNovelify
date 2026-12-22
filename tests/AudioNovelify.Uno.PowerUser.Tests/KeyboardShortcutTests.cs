using AudioNovelify.Uno.PowerUser;
using Xunit;

namespace AudioNovelify.Uno.PowerUser.Tests;

public class KeyboardShortcutTests
{
    private static (PowerUserController Controller, FakeSurface Surface) Build()
    {
        var surface = new FakeSurface();
        var controller = new PowerUserController();
        DefaultCommands.RegisterAll(controller.Registry);
        controller.Shortcuts.SetSurfaceHandlers(
            surface.Rerender, surface.PlayTake, surface.MoveRow, surface.Save);
        return (controller, surface);
    }

    private sealed class FakeSurface
    {
        public int RerenderCount;
        public int PlayCount;
        public readonly List<int> RowMoves = [];
        public int SaveCount;

        public void Rerender() => RerenderCount++;
        public void PlayTake() => PlayCount++;
        public void MoveRow(int delta) => RowMoves.Add(delta);
        public void Save() => SaveCount++;
    }

    [Fact]
    public void CtrlK_Globally_OpensPalette()
    {
        var (controller, _) = Build();

        var consumed = controller.HandleKey("k", ctrl: true, KeyboardContext.Global);

        Assert.True(consumed);
        Assert.Equal(PaletteState.Open, controller.Palette.State);
    }

    [Fact]
    public void CtrlS_Globally_FiresSaveFlush()
    {
        var (controller, surface) = Build();

        var consumed = controller.HandleKey("s", ctrl: true, KeyboardContext.Global);

        Assert.True(consumed);
        Assert.Equal(1, surface.SaveCount);
    }

    [Fact]
    public void EditorKeys_OnlyWorkInEditorContext()
    {
        var (controller, surface) = Build();

        // In Global context the editor keys fall through.
        Assert.False(controller.HandleKey("r", ctrl: false, KeyboardContext.Global));
        Assert.False(controller.HandleKey("space", ctrl: false, KeyboardContext.Global));
        Assert.Equal(0, surface.RerenderCount);
        Assert.Equal(0, surface.PlayCount);

        // In Editor context they fire.
        Assert.True(controller.HandleKey("r", ctrl: false, KeyboardContext.Editor));
        Assert.True(controller.HandleKey("space", ctrl: false, KeyboardContext.Editor));
        Assert.Equal(1, surface.RerenderCount);
        Assert.Equal(1, surface.PlayCount);
    }

    [Fact]
    public void EditorArrows_MoveRowSelection()
    {
        var (controller, surface) = Build();

        Assert.True(controller.HandleKey("up", ctrl: false, KeyboardContext.Editor));
        Assert.True(controller.HandleKey("down", ctrl: false, KeyboardContext.Editor));
        Assert.Equal(new[] { -1, +1 }, surface.RowMoves);
    }

    [Fact]
    public void UnknownKey_IsUnhandled()
    {
        var (controller, _) = Build();
        Assert.False(controller.HandleKey("q", ctrl: false, KeyboardContext.Global));
        Assert.False(controller.HandleKey("", ctrl: false, KeyboardContext.Editor));
        Assert.Equal(PaletteState.Closed, controller.Palette.State);
    }

    [Fact]
    public void WhilePaletteOpen_EscCloses_ArrowsMoveSelection()
    {
        var (controller, surface) = Build();
        controller.HandleKey("k", ctrl: true, KeyboardContext.Global);

        Assert.True(controller.HandleKey("down", ctrl: false, KeyboardContext.Global));
        Assert.Equal(1, controller.Palette.SelectedIndex);

        // Editor handlers must NOT fire while the palette owns the keyboard.
        Assert.True(controller.HandleKey("escape", ctrl: false, KeyboardContext.Global));
        Assert.Equal(PaletteState.Closed, controller.Palette.State);
        Assert.Equal(0, surface.RerenderCount);
    }

    [Fact]
    public void WhilePaletteOpen_Enter_ExecutesSelected_AndCloses()
    {
        var (controller, _) = Build();
        var ran = false;
        controller.Registry.Register("test.cmd", "Test Command", () => ran = true);

        controller.HandleKey("k", ctrl: true, KeyboardContext.Global);
        controller.Palette.SetQuery("test command");
        var consumed = controller.HandleKey("enter", ctrl: false, KeyboardContext.Global);

        Assert.True(consumed);
        Assert.True(ran);
        Assert.Equal(PaletteState.Closed, controller.Palette.State);
    }

    [Fact]
    public void WhilePaletteOpen_PrintableKeysFallThroughToQueryBox()
    {
        var (controller, _) = Build();
        controller.HandleKey("k", ctrl: true, KeyboardContext.Global);

        var consumed = controller.HandleKey("m", ctrl: false, KeyboardContext.Global);
        Assert.False(consumed); // host forwards to the palette text box
        Assert.Equal(PaletteState.Open, controller.Palette.State);
    }

    [Fact]
    public void VirtualKeyMapping_RoutesRealWinUiKeys()
    {
        var (controller, surface) = Build();

        // 0x4B = K, 0x11 = Ctrl modifier handled by caller.
        Assert.True(controller.HandleVirtualKey(0x4B, ctrl: true, KeyboardContext.Global));
        Assert.Equal(PaletteState.Open, controller.Palette.State);
        // Close the palette before testing editor keys: while open, Escape/
        // arrows/Enter belong to the palette, not the editor surface.
        Assert.True(controller.HandleVirtualKey(0x1B, ctrl: false, KeyboardContext.Global));
        Assert.Equal(PaletteState.Closed, controller.Palette.State);

        Assert.True(controller.HandleVirtualKey(0x52, ctrl: false, KeyboardContext.Editor)); // R
        Assert.Equal(1, surface.RerenderCount);

        Assert.True(controller.HandleVirtualKey(0x20, ctrl: false, KeyboardContext.Editor)); // Space
        Assert.Equal(1, surface.PlayCount);

        Assert.True(controller.HandleVirtualKey(0x28, ctrl: false, KeyboardContext.Editor)); // Down
        Assert.Equal([+1], surface.RowMoves);

        // Unmapped key: unhandled, no crash.
        Assert.False(controller.HandleVirtualKey(0xFF, ctrl: false, KeyboardContext.Editor));

        // VirtualKey names line up with the WinUI values the host forwards.
        Assert.Equal("k", PowerUserController.VirtualKeyName(0x4B));
        Assert.Equal("space", PowerUserController.VirtualKeyName(0x20));
        Assert.Null(PowerUserController.VirtualKeyName(0xFF));
    }

    [Fact]
    public void BindingsTable_ForHelpPanel_CoversAllShortcuts()
    {
        var (controller, _) = Build();
        var ids = controller.Shortcuts.Bindings.Select(b => b.Id).ToList();

        Assert.Contains("palette.toggle", ids);
        Assert.Contains("save.flush", ids);
        Assert.Contains("palette.close", ids);
        Assert.Contains("editor.rerender", ids);
        Assert.Contains("editor.play", ids);
        Assert.Contains("editor.move", ids);

        var grouped = controller.Shortcuts.GroupedBindings().ToList();
        Assert.Contains(grouped, g => g.Key == "General");
        Assert.Contains(grouped, g => g.Key == "Editor");
    }

    [Fact]
    public void StateChanged_FiresOnConsumedKeysOnly()
    {
        var (controller, _) = Build();
        var fired = 0;
        controller.StateChanged += () => fired++;

        controller.HandleKey("q", ctrl: false, KeyboardContext.Global); // unhandled
        Assert.Equal(0, fired);

        controller.HandleKey("k", ctrl: true, KeyboardContext.Global); // handled
        Assert.Equal(1, fired);
    }
}