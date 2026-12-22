using AudioNovelify.Uno.PowerUser;
using Xunit;

namespace AudioNovelify.Uno.PowerUser.Tests;

public class PaletteStateMachineTests
{
    private static (CommandRegistry Registry, PaletteStateMachine Palette, List<string> Executed) Build()
    {
        var executed = new List<string>();
        var registry = new CommandRegistry();
        registry.Register("export.srt", "Export SRT", () => executed.Add("export.srt"));
        registry.Register("export.video", "Export video", () => executed.Add("export.video"));
        registry.Register("mix.bgm", "Mix BGM", () => executed.Add("mix.bgm"));
        var palette = new PaletteStateMachine(registry);
        return (registry, palette, executed);
    }

    [Fact]
    public void StartsClosed_EmptyQuery_NoResults()
    {
        var (_, palette, _) = Build();
        Assert.Equal(PaletteState.Closed, palette.State);
        Assert.Equal(string.Empty, palette.Query);
        Assert.Empty(palette.Results);
        Assert.Null(palette.SelectedCommand);
    }

    [Fact]
    public void Open_SetsOpenState_AndLoadsAllCommands()
    {
        var (_, palette, _) = Build();
        palette.Open();

        Assert.Equal(PaletteState.Open, palette.State);
        Assert.Equal(3, palette.Results.Count);
        Assert.Equal(0, palette.SelectedIndex);
    }

    [Fact]
    public void Close_ResetsQueryAndSelection()
    {
        var (_, palette, _) = Build();
        palette.Open();
        palette.SetQuery("export");
        palette.Close();

        Assert.Equal(PaletteState.Closed, palette.State);
        Assert.Equal(string.Empty, palette.Query);
        Assert.Empty(palette.Results);
        Assert.Equal(-1, palette.SelectedIndex);
    }

    [Fact]
    public void Toggle_OpensThenCloses()
    {
        var (_, palette, _) = Build();
        palette.Toggle();
        Assert.Equal(PaletteState.Open, palette.State);
        palette.Toggle();
        Assert.Equal(PaletteState.Closed, palette.State);
    }

    [Fact]
    public void Open_ResetsStaleQuery()
    {
        var (_, palette, _) = Build();
        palette.Open();
        palette.SetQuery("mix");
        palette.Close();
        palette.Open();

        Assert.Equal(string.Empty, palette.Query);
        Assert.Equal(3, palette.Results.Count);
    }

    [Fact]
    public void SetQuery_ReRanksResults()
    {
        var (_, palette, _) = Build();
        palette.Open();
        palette.SetQuery("video");

        Assert.Single(palette.Results);
        Assert.Equal("export.video", palette.SelectedCommand!.Id);
    }

    [Fact]
    public void SetQuery_NoMatch_EmptyResults_SelectionMinusOne()
    {
        var (_, palette, _) = Build();
        palette.Open();
        palette.SetQuery("zzzz");

        Assert.Empty(palette.Results);
        Assert.Equal(-1, palette.SelectedIndex);
        Assert.Null(palette.SelectedCommand);
    }

    [Fact]
    public void SetQuery_WhileClosed_IsIgnored()
    {
        var (_, palette, _) = Build();
        palette.SetQuery("export");

        Assert.Equal(string.Empty, palette.Query);
        Assert.Empty(palette.Results);
    }

    [Fact]
    public void ArrowKeys_MoveSelection_WithWraparound()
    {
        var (_, palette, _) = Build();
        palette.Open();

        palette.MoveSelectionDown();
        Assert.Equal(1, palette.SelectedIndex);
        palette.MoveSelectionDown();
        Assert.Equal(2, palette.SelectedIndex);
        palette.MoveSelectionDown(); // wraps to top
        Assert.Equal(0, palette.SelectedIndex);
        palette.MoveSelectionUp(); // wraps to bottom
        Assert.Equal(2, palette.SelectedIndex);
    }

    [Fact]
    public void MoveSelection_WhileClosed_IsNoop()
    {
        var (_, palette, _) = Build();
        palette.MoveSelectionDown();
        Assert.Equal(0, palette.SelectedIndex);
    }

    [Fact]
    public async Task ExecuteSelected_RunsCommand_AndCloses()
    {
        var (_, palette, executed) = Build();
        palette.Open();
        palette.SetQuery("srt");

        var ok = await palette.ExecuteSelectedAsync();

        Assert.True(ok);
        Assert.Equal(["export.srt"], executed);
        Assert.Equal(PaletteState.Closed, palette.State);
    }

    [Fact]
    public async Task ExecuteSelected_NoResults_ReturnsFalse_KeepsOpen()
    {
        var (_, palette, executed) = Build();
        palette.Open();
        palette.SetQuery("zzzz");

        var ok = await palette.ExecuteSelectedAsync();

        Assert.False(ok);
        Assert.Empty(executed);
        Assert.Equal(PaletteState.Open, palette.State);
    }

    [Fact]
    public void Results_ReflectRegistryAdditionsAfterReopen()
    {
        var (registry, palette, _) = Build();
        registry.Register("player.open", "Open player", () => { });

        palette.Open();
        Assert.Equal(4, palette.Results.Count);
    }
}
