using AudioNovelify.UI;
using Xunit;

namespace AudioNovelify.UI.Tests;

public sealed class UiServiceTests
{
    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audionovelify-ui-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task ConfigurationStore_roundtrips_all_properties()
    {
        var dir = CreateTempDir();
        try
        {
            var cfgPath = Path.Combine(dir, "config.json");
            var store = new ConfigurationStore(cfgPath)
            {
                LlmBaseUrl = "http://localhost:8080/v1",
                LlmApiKey = "secret-key",
                LlmModel = "qwen-2.5",
                Voice = "Aria",
                AnnotatePromptPath = "C:\\prompts\\annotate.txt",
                ReviewPromptPath = "C:\\prompts\\review.txt",
                SidecarScriptPath = "C:\\engine\\shim.py",
                Aliases = new Dictionary<string, string> { ["ELENA_WHISPER"] = "ELENA" },
                VoiceAssignments = new Dictionary<string, string> { ["ELENA"] = "C:\\voices\\elena.wav" },
            };
            await store.SaveAsync();

            var reloaded = new ConfigurationStore(cfgPath);
            Assert.Equal("http://localhost:8080/v1", reloaded.LlmBaseUrl);
            Assert.Equal("secret-key", reloaded.LlmApiKey);
            Assert.Equal("qwen-2.5", reloaded.LlmModel);
            Assert.Equal("Aria", reloaded.Voice);
            Assert.Equal("C:\\prompts\\annotate.txt", reloaded.AnnotatePromptPath);
            Assert.Equal("C:\\prompts\\review.txt", reloaded.ReviewPromptPath);
            Assert.Equal("C:\\engine\\shim.py", reloaded.SidecarScriptPath);
            Assert.Equal("ELENA", reloaded.Aliases["ELENA_WHISPER"]);
            Assert.Equal("C:\\voices\\elena.wav", reloaded.VoiceAssignments["ELENA"]);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void StoragePaths_SanitizeFileName_replaces_invalid_chars_and_handles_blank()
    {
        Assert.Equal("custom_voice", StoragePaths.SanitizeFileName("   ", "custom_voice"));
        Assert.Equal("custom_voice", StoragePaths.SanitizeFileName(null, "custom_voice"));
        var sanitized = StoragePaths.SanitizeFileName("elena:whisper/1", "fallback");
        Assert.DoesNotContain(':', sanitized);
        Assert.DoesNotContain('/', sanitized);
        Assert.Equal("elena_whisper_1", sanitized);
    }

    [Fact]
    public void UiProgress_Report_raises_Changed_with_exact_arguments()
    {
        var progress = new UiProgress();
        int? gotId = null;
        string? gotStatus = null;
        int gotDone = -1;
        int gotTotal = -1;

        progress.Changed += (id, status, done, total) =>
        {
            gotId = id;
            gotStatus = status;
            gotDone = done;
            gotTotal = total;
        };

        progress.Report(7, "done", 3, 10);

        Assert.Equal(7, gotId);
        Assert.Equal("done", gotStatus);
        Assert.Equal(3, gotDone);
        Assert.Equal(10, gotTotal);
    }
}
