using AudioNovelify.Uno.PowerUser;
using Xunit;

namespace AudioNovelify.Uno.PowerUser.Tests;

public class CommandRegistryTests
{
    [Fact]
    public void Register_AddsCommand_AndRaisesChanged()
    {
        var registry = new CommandRegistry();
        var fired = 0;
        registry.Changed += () => fired++;

        var cmd = registry.Register("export.srt", "Export SRT", () => { }, null);

        Assert.Equal(1, registry.Count);
        Assert.Same(cmd, registry.Commands[0]);
        Assert.Equal(1, fired);
    }

    [Fact]
    public void Register_DuplicateId_Throws()
    {
        var registry = new CommandRegistry();
        registry.Register("dupe", "First", () => { });

        Assert.Throws<InvalidOperationException>(() => registry.Register("dupe", "Second", () => { }));
        // Case-insensitive duplicate check.
        Assert.Throws<InvalidOperationException>(() => registry.Register("DUPE", "Third", () => { }));
        Assert.Equal(1, registry.Count);
    }

    [Fact]
    public void Register_EmptyId_Throws()
    {
        var registry = new CommandRegistry();
        Assert.Throws<ArgumentException>(() =>
            registry.Register(new PaletteCommand("", "No id", _ => Task.CompletedTask)));
    }

    [Fact]
    public void ExecuteAsync_RunsRegisteredCommand()
    {
        var registry = new CommandRegistry();
        var ran = false;
        registry.Register("run", "Run it", () => ran = true);

        var ok = registry.ExecuteAsync("run").GetAwaiter().GetResult();

        Assert.True(ok);
        Assert.True(ran);
    }

    [Fact]
    public void ExecuteAsync_UnknownId_ReturnsFalse()
    {
        var registry = new CommandRegistry();
        var ok = registry.ExecuteAsync("nope").GetAwaiter().GetResult();
        Assert.False(ok);
    }

    [Fact]
    public void ExecuteAsync_IsCaseInsensitive()
    {
        var registry = new CommandRegistry();
        var ran = false;
        registry.Register("Export.SRT", "Export SRT", () => ran = true);

        Assert.True(registry.ExecuteAsync("export.srt").GetAwaiter().GetResult());
        Assert.True(ran);
    }

    [Fact]
    public void Unregister_RemovesAndNotifies_UnknownIsNoop()
    {
        var registry = new CommandRegistry();
        registry.Register("temp", "Temp", () => { });
        var fired = 0;
        registry.Changed += () => fired++;

        Assert.True(registry.Unregister("temp"));
        Assert.False(registry.Unregister("temp"));
        Assert.Equal(0, registry.Count);
        Assert.Equal(1, fired);
    }

    [Fact]
    public void SearchText_CombinesTitleAndKeywords()
    {
        var cmd = new PaletteCommand("x", "Export SRT", ["subtitle", "captions"], "Export",
            _ => Task.CompletedTask);

        Assert.Contains("export srt", cmd.SearchText);
        Assert.Contains("subtitle", cmd.SearchText);
        Assert.Contains("captions", cmd.SearchText);
    }

    [Fact]
    public void DefaultCommands_AllRegister_WithExpectedIds()
    {
        var registry = new CommandRegistry();
        DefaultCommands.RegisterAll(registry);

        var ids = registry.Commands.Select(c => c.Id).ToList();
        Assert.Contains("nav.projects", ids);
        Assert.Contains("nav.dataset", ids);
        Assert.Contains("nav.training", ids);
        Assert.Contains("nav.setup", ids);
        Assert.Contains("render.run-pending", ids);
        Assert.Contains("export.srt", ids);
        Assert.Contains("export.video", ids);
        Assert.Contains("audio.mix-bgm", ids);
        Assert.Contains("images.generate", ids);
        Assert.Contains("player.open", ids);
        Assert.Contains("project.create-template", ids);
        Assert.Contains("file.save", ids);
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public void DefaultCommands_UnwiredHandlers_AreSafeNoops()
    {
        var registry = new CommandRegistry();
        DefaultCommands.RegisterAll(registry); // no handlers wired

        foreach (var cmd in registry.Commands)
        {
            var ok = registry.ExecuteAsync(cmd.Id).GetAwaiter().GetResult();
            Assert.True(ok);
        }
    }

    [Fact]
    public void DefaultCommands_WiredHandlers_InvokeExactlyOnce()
    {
        var registry = new CommandRegistry();
        var srt = 0;
        var nav = 0;
        DefaultCommands.RegisterAll(registry, new DefaultCommands.Handlers
        {
            ExportSrt = () => srt++,
            NavigateToProjects = () => nav++,
        });

        registry.Execute("export.srt");
        registry.Execute("nav.projects");
        registry.Execute("export.video"); // unwired: must not throw

        Assert.Equal(1, srt);
        Assert.Equal(1, nav);
    }
}