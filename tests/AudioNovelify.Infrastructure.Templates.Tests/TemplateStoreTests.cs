using System.Text.Json;
using AudioNovelify.Infrastructure.Templates;
using Xunit;

namespace AudioNovelify.Infrastructure.Templates.Tests;

public sealed class TemplateStoreTests : IDisposable
{
    private readonly string _tempDir;

    public TemplateStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "an-templates-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    [Fact]
    public void BuiltInTemplates_load_and_validate()
    {
        var builtIns = TemplateStore.BuiltInTemplates;

        Assert.Equal(3, builtIns.Count);

        var vi = Assert.Single(builtIns, t => t.Id == "built-in-vi-short-story");
        Assert.Contains("Lan", vi.SampleText, StringComparison.Ordinal);
        Assert.Contains("Minh", vi.SampleText, StringComparison.Ordinal);
        Assert.True(vi.SampleText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length >= 400,
            "VI short story should be ~600 words");
        Assert.Equal(2, vi.Cast.Count(c => c.Name != "NARRATOR"));
        Assert.NotEmpty(vi.SceneCues);

        var en = Assert.Single(builtIns, t => t.Id == "built-in-en-flash-fiction");
        Assert.Contains("Mara", en.SampleText, StringComparison.Ordinal);
        Assert.NotEmpty(en.SceneCues);

        var demo = Assert.Single(builtIns, t => t.Id == "built-in-demo-anime-scene");
        Assert.Contains("KAE", demo.SampleText, StringComparison.Ordinal);
        Assert.Contains("mood:", demo.SampleText, StringComparison.Ordinal);
        Assert.NotEmpty(demo.SceneCues);
        Assert.All(demo.SceneCues, c => Assert.False(string.IsNullOrWhiteSpace(c.Mood)));
    }

    [Fact]
    public void ListAll_includes_built_ins()
    {
        var store = new TemplateStore(_tempDir);
        var all = store.ListAll();

        Assert.Equal(3, all.Count);
        Assert.Contains(all, t => t.Id == "built-in-vi-short-story");
    }

    [Fact]
    public void ListAll_user_template_with_same_id_replaces_built_in()
    {
        File.WriteAllText(Path.Combine(_tempDir, "override.json"), """
            { "id": "built-in-en-flash-fiction", "name": "Custom EN", "sampleText": "Custom text here." }
            """);

        var store = new TemplateStore(_tempDir);
        var all = store.ListAll();

        Assert.Equal(3, all.Count);
        var en = Assert.Single(all, t => t.Id == "built-in-en-flash-fiction");
        Assert.Equal("Custom EN", en.Name);
        Assert.Equal("Custom text here.", en.SampleText);
    }

    [Fact]
    public void ListAll_skips_invalid_user_files_without_failing()
    {
        File.WriteAllText(Path.Combine(_tempDir, "bad.json"), """
            { "id": "", "name": "No id", "sampleText": "text" }
            """);
        File.WriteAllText(Path.Combine(_tempDir, "corrupt.json"), "{ not json");
        File.WriteAllText(Path.Combine(_tempDir, "good.json"), """
            { "id": "user-good", "name": "Good", "sampleText": "Valid sample." }
            """);

        var store = new TemplateStore(_tempDir);
        var all = store.ListAll();

        Assert.Contains(all, t => t.Id == "user-good");
        Assert.DoesNotContain(all, t => t.Name == "No id");
    }

    [Fact]
    public void Find_returns_built_in_and_user_template_by_id()
    {
        var store = new TemplateStore(_tempDir);

        Assert.NotNull(store.Find("built-in-vi-short-story"));
        Assert.Null(store.Find("does-not-exist"));
        Assert.Null(store.Find(""));

        File.WriteAllText(Path.Combine(_tempDir, "user-one.json"), """
            { "id": "user-one", "name": "User One", "sampleText": "Sample." }
            """);
        var found = store.Find("user-one");
        Assert.NotNull(found);
        Assert.Equal("User One", found!.Name);
    }

    [Fact]
    public void Validate_rejects_duplicate_cast_names_and_cue_sections()
    {
        var dupCast = new ProjectTemplate
        {
            Id = "t",
            Name = "T",
            SampleText = "text",
            Cast = [new TemplateCastMember("A", "", ""), new TemplateCastMember("a", "", "")],
        };
        var ex = Assert.Throws<TemplateValidationException>(() => dupCast.Validate());
        Assert.Contains("duplicate cast member", ex.Message, StringComparison.Ordinal);

        var dupCue = new ProjectTemplate
        {
            Id = "t",
            Name = "T",
            SampleText = "text",
            SceneCues = [new TemplateSceneCue(0, "m", "a"), new TemplateSceneCue(0, "m", "a")],
        };
        ex = Assert.Throws<TemplateValidationException>(() => dupCue.Validate());
        Assert.Contains("duplicate scene cues", ex.Message, StringComparison.Ordinal);

        var negative = new ProjectTemplate
        {
            Id = "t",
            Name = "T",
            SampleText = "text",
            SceneCues = [new TemplateSceneCue(-1, "m", "a")],
        };
        Assert.Throws<TemplateValidationException>(() => negative.Validate());
    }

    [Fact]
    public void Validate_rejects_missing_fields()
    {
        Assert.Throws<TemplateValidationException>(() => new ProjectTemplate
        {
            Id = "t", Name = "T", SampleText = "   ",
        }.Validate());

        Assert.Throws<TemplateValidationException>(() => new ProjectTemplate
        {
            Id = "", Name = "T", SampleText = "text",
        }.Validate());

        Assert.Throws<TemplateValidationException>(() => new ProjectTemplate
        {
            Id = "t", Name = " ", SampleText = "text",
        }.Validate());
    }

    [Fact]
    public void LoadFile_reads_and_validates_json_from_disk()
    {
        var path = Path.Combine(_tempDir, "file.json");
        File.WriteAllText(path, """
            {
              "id": "file-template",
              "name": "File",
              "description": "desc",
              "sampleText": "Line one.\nChapter 2: New\nLine two.",
              "cast": [ { "name": "HERO", "voiceHint": "v", "emotionHint": "brave" } ],
              "sceneCues": [ { "sectionIndex": 0, "mood": "calm", "ambience": "park" } ]
            }
            """);

        var template = TemplateStore.LoadFile(path);

        Assert.Equal("file-template", template.Id);
        Assert.Single(template.Cast);
        Assert.Equal("brave", template.Cast[0].EmotionHint);
        Assert.Single(template.SceneCues);
    }

    [Fact]
    public void LoadFile_throws_for_missing_file()
    {
        Assert.Throws<FileNotFoundException>(() => TemplateStore.LoadFile(Path.Combine(_tempDir, "nope.json")));
    }

    [Fact]
    public void DefaultEmotion_defaults_to_neutral()
    {
        var path = Path.Combine(_tempDir, "plain.json");
        File.WriteAllText(path, """
            { "id": "p", "name": "P", "sampleText": "x" }
            """);
        Assert.Equal("neutral", TemplateStore.LoadFile(path).DefaultEmotion);
    }
}