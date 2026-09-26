using AudioNovelify.Gateway;
using AudioNovelify.UI;
using Xunit;

namespace AudioNovelify.Hosting.Tests;

public sealed class AppConfigTests : IDisposable
{
    private readonly string _temp =
        Path.Combine(Path.GetTempPath(), "an-cfg-" + Guid.NewGuid().ToString("N")[..8]);

    public AppConfigTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        try { Directory.Delete(_temp, true); } catch { }
    }

    private ConfigurationStore NewStore() => new() { Path = Path.Combine(_temp, "config.json") };

    [Fact]
    public void Load_leaves_defaults_when_file_absent()
    {
        var store = NewStore();
        store.Load();
        Assert.Equal("http://localhost:1234/v1", store.LlmBaseUrl);
        Assert.Equal("qwen", store.LlmModel);
        Assert.Equal("Ryan", store.Voice);
    }

    [Fact]
    public void Load_keeps_defaults_when_file_is_corrupt()
    {
        var store = NewStore();
        File.WriteAllText(store.Path, "{ not json");
        store.Load();
        Assert.Equal("qwen", store.LlmModel);
    }

    [Fact]
    public async Task Save_then_load_round_trips_every_setting()
    {
        var store = NewStore();
        store.LlmBaseUrl = "http://host:9/v1";
        store.LlmApiKey = "secret";
        store.LlmModel = "m2";
        store.Voice = "Aria";
        store.Aliases["BOB"] = "ROBERT";
        store.VoiceAssignments["ELENA"] = "elena.wav";
        store.AdapterAssignments["ELENA"] = "adapter_1";
        store.AnnotatePromptPath = "a.txt";
        store.ReviewPromptPath = "r.txt";
        await store.SaveAsync();

        var reloaded = NewStore();
        reloaded.Load();

        Assert.Equal("http://host:9/v1", reloaded.LlmBaseUrl);
        Assert.Equal("secret", reloaded.LlmApiKey);
        Assert.Equal("m2", reloaded.LlmModel);
        Assert.Equal("Aria", reloaded.Voice);
        Assert.Equal("ROBERT", reloaded.Aliases["BOB"]);
        Assert.Equal("elena.wav", reloaded.VoiceAssignments["ELENA"]);
        Assert.Equal("adapter_1", reloaded.AdapterAssignments["ELENA"]);
        Assert.Equal("a.txt", reloaded.AnnotatePromptPath);
        Assert.Equal("r.txt", reloaded.ReviewPromptPath);
    }

    [Fact]
    public void ToAppConfig_uses_defaults_when_prompt_files_missing()
    {
        var store = NewStore();
        store.AnnotatePromptPath = Path.Combine(_temp, "nope.txt");
        store.ReviewPromptPath = Path.Combine(_temp, "nope2.txt");
        var cfg = store.ToAppConfig("http://127.0.0.1:4200", "python");

        Assert.Equal(AppConfig.DefaultAnnotateSystem, cfg.AnnotateSystemPrompt);
        Assert.Equal(AppConfig.DefaultAnnotateUser, cfg.AnnotateUserPrompt);
        Assert.Equal(AppConfig.DefaultReviewSystem, cfg.ReviewSystemPrompt);
        Assert.Equal("http://127.0.0.1:4200", cfg.SidecarBaseUrl);
        Assert.Equal("python", cfg.SidecarPythonExe);
    }

    [Fact]
    public void ToAppConfig_reads_prompt_files_when_present()
    {
        var annotate = Path.Combine(_temp, "annotate.txt");
        var review = Path.Combine(_temp, "review.txt");
        File.WriteAllText(annotate, "ANNOTATE SYSTEM\n---SEPARATOR---\nANNOTATE USER");
        File.WriteAllText(review, "REVIEW SYSTEM\n---SEPARATOR---\nREVIEW USER");

        var store = NewStore();
        store.AnnotatePromptPath = annotate;
        store.ReviewPromptPath = review;
        var cfg = store.ToAppConfig("http://127.0.0.1:4200", "python");

        Assert.Equal("ANNOTATE SYSTEM", cfg.AnnotateSystemPrompt);
        Assert.Equal("ANNOTATE USER", cfg.AnnotateUserPrompt);
        Assert.Equal("REVIEW SYSTEM", cfg.ReviewSystemPrompt);
    }

    [Fact]
    public void ToAppConfig_carries_assignments_through()
    {
        var store = NewStore();
        store.Aliases["BOB"] = "ROBERT";
        store.VoiceAssignments["ELENA"] = "elena.wav";
        store.AdapterAssignments["ELENA"] = "adapter_1";
        var cfg = store.ToAppConfig("http://127.0.0.1:4200", "python");

        Assert.Equal("ROBERT", cfg.Aliases["BOB"]);
        Assert.Equal("elena.wav", cfg.VoiceAssignments["ELENA"]);
        Assert.Equal("adapter_1", cfg.AdapterAssignments["ELENA"]);
    }

    [Fact]
    public void ResolveScriptPath_prefers_existing_configured_file()
    {
        var shim = Path.Combine(_temp, "shim.py");
        File.WriteAllText(shim, "#");
        Assert.Equal(shim, AppConfig.ResolveScriptPath(shim));
    }

    [Fact]
    public void ResolveScriptPath_falls_back_when_configured_file_missing()
    {
        var resolved = AppConfig.ResolveScriptPath(Path.Combine(_temp, "absent.py"));
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "engine", "shim.py"), resolved);
    }
}
