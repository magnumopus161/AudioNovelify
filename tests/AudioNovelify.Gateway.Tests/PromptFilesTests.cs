using AudioNovelify.Gateway;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class PromptFilesTests
{
    [Fact]
    public void Load_splits_system_and_user_on_separator()
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, "SYS\n---SEPARATOR---\nUSR");
        try
        {
            var (system, user) = PromptFiles.Load(path);
            Assert.Equal("SYS", system);
            Assert.Equal("USR", user);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Load_without_separator_treats_all_as_system()
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, "ONLY");
        try
        {
            var (system, user) = PromptFiles.Load(path);
            Assert.Equal("ONLY", system);
            Assert.Equal("", user);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
