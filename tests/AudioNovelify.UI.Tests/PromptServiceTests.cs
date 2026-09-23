using AudioNovelify.UI;
using Xunit;

namespace AudioNovelify.UI.Tests;

public sealed class PromptServiceTests
{
    [Fact]
    public void Resolve_returns_file_content_when_present()
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, "A\n---SEPARATOR---\nB");
        try
        {
            var (s, u) = PromptService.Resolve(path, "DEF_SYS", "DEF_USR");
            Assert.Equal("A", s);
            Assert.Equal("B", u);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Resolve_returns_defaults_when_missing()
    {
        var (s, u) = PromptService.Resolve("C:\\nope\\missing.txt", "DEF_SYS", "DEF_USR");
        Assert.Equal("DEF_SYS", s);
        Assert.Equal("DEF_USR", u);
    }
}
