using Xunit;
using static AudioNovelify.UiTests.FakeProviderServer;

namespace AudioNovelify.UiTests;

public sealed class UiTests : IDisposable
{
    private const string ProjectName = "Lighthouse";
    private const string BookText = FirstLine + "\n\n" + SecondLine;
    private const string ScriptPage = "Annotate source prose into dialogue chunks and refine emotional delivery.";
    private const string EditorPage = "Render pending script chunks and inspect per-chunk synthesis status.";
    private const string ResultPage = "Merge rendered chunks into WAV, mix BGM, package M4B chapters, export subtitles, a video slideshow, or an Audacity bundle.";

    private AppSession? _app;

    private AppSession StartApp()
    {
        Desktop.SkipIfNotInteractive();
        _app = new AppSession();
        _app.Start();
        return _app;
    }

    public void Dispose() => _app?.Dispose();

    private static void CreateProject(AppSession app)
    {
        app.Click("+ New Project");
        app.WaitForText("New Audiobook Project");
        app.SetText(ProjectName);
        app.Click("Create Project");
        app.WaitForText($"Created project '{ProjectName}'.");
    }

    private static void OpenScriptPage(AppSession app)
    {
        app.Click("Script");
        app.WaitForText(ScriptPage);
    }

    /// <summary>Stores source text behind the app's back, so later steps do not depend on text entry.</summary>
    private static void SeedSourceText(AppSession app, string text)
    {
        app.Close();
        app.Execute("UPDATE projects SET SourceText = $value", text);
        app.Start();
        OpenScriptPage(app);
    }

    // A WinUI TextBox reports line breaks as \r.
    private static string Normalize(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    [SkippableFact]
    public void CreatedProject_IsStillThereAfterRestart()
    {
        var app = StartApp();
        CreateProject(app);

        app.Restart();

        app.WaitForText("1 projects");
        app.WaitForText(ProjectName);
        Assert.Equal([ProjectName], app.Query("SELECT Name FROM projects"));
    }

    [SkippableFact]
    public void TypedSourceText_SurvivesRerender_AndSaveStoresIt()
    {
        var app = StartApp();
        CreateProject(app);
        OpenScriptPage(app);
        app.SetText(BookText);

        // Anything that changes the page's state re-renders it. With no rows yet,
        // Review Script does nothing but set the status line.
        app.Click("Review Script");
        app.WaitForText("No script rows to review.");
        var shown = Normalize(app.ReadText());
        app.Click("Save Text");
        app.WaitForText("Saved source text.");
        var stored = Normalize(app.Query("SELECT SourceText FROM projects").Single());

        Assert.Equal((BookText, BookText), (shown, stored));
    }

    [SkippableFact]
    public void TypedSourceText_CanBeGenerated()
    {
        var app = StartApp();
        CreateProject(app);
        OpenScriptPage(app);
        app.SetText(BookText);

        app.Click("Generate Annotated Script");

        app.WaitForTextContaining($"Generated 2 chunks for '{ProjectName}'");
        Assert.Equal(BookText, Normalize(app.Query("SELECT SourceText FROM projects").Single()));
    }

    [SkippableTheory]
    [InlineData(FirstLine)]
    [InlineData(BookText)] // two paragraphs
    public void SavedSourceText_IsShownInFull_AndKeptBySave(string text)
    {
        var app = StartApp();
        CreateProject(app);
        SeedSourceText(app, text);

        var shown = Normalize(app.ReadText());
        app.Click("Save Text");
        app.WaitForText("Saved source text.");
        app.Restart();
        OpenScriptPage(app);
        var stored = Normalize(app.Query("SELECT SourceText FROM projects").Single());

        Assert.Equal((text, text), (shown, stored));
    }

    [SkippableFact]
    public void GenerateRenderAndMerge_ProducesAudio_AndPersists()
    {
        var app = StartApp();
        CreateProject(app);
        SeedSourceText(app, BookText);

        app.Click("Generate Annotated Script");
        app.WaitForTextContaining($"Generated 2 chunks for '{ProjectName}'");

        app.Click("Editor");
        app.WaitForText(EditorPage);
        app.WaitForText("Pending: 2");
        app.Click("Render Pending");
        app.WaitForText("Done: 2");

        app.Click("Result");
        app.WaitForText(ResultPage);
        app.WaitForText("2 chunks ready");
        app.Click("Merge All");
        app.WaitForTextContaining("Merged to ");

        var merged = Assert.Single(Directory.GetFiles(app.DataDir, $"{ProjectName}.wav", SearchOption.AllDirectories));
        Assert.True(new FileInfo(merged).Length > 2 * 9600, "Merged file should hold both rendered chunks.");
        Assert.Contains("/v1/chat/completions", app.Providers.Requests);
        Assert.Equal(2, app.Providers.Requests.Count(p => p == "/v1/audio/speech"));

        app.Restart();
        OpenScriptPage(app);
        app.WaitForText(SecondLine);
        Assert.Equal(["done", "done"], app.Query("SELECT Status FROM scripts"));
    }

    [SkippableFact]
    public void EverySidebarPage_Opens()
    {
        var app = StartApp();
        CreateProject(app);

        // Each page is identified by its subtitle, which appears nowhere else.
        (string Button, string Subtitle)[] pages =
        [
            ("Script", ScriptPage),
            ("Characters & Voices", "Assign voices, aliases, and reference WAV clones per character."),
            ("Voice Designer", "Synthesize custom reference voice clips and optionally bind them to a character."),
            ("Editor", EditorPage),
            ("Result", ResultPage),
            ("Episode", "One button: annotate, render, mix, illustrate, and export the episode — resumable from any failure."),
            ("Player", "Play the merged/mixed narration with transport controls, scene seek, speed and a sleep timer."),
            ("Dataset", "Curate multi-emotion speech datasets and preview audio samples."),
            ("Training", "Fine-tune custom LoRA voice adapters from curated datasets."),
            ("Setup", "Configure Cloud TTS provider, one-click CLI or HTTP LLM backend, and prompt templates."),
            ("Projects", "Create, switch, and organize independent audiobook projects."),
        ];

        foreach (var (button, subtitle) in pages)
        {
            app.Click(button);
            app.WaitForText(subtitle);
        }
    }
}
