using AudioNovelify.AnnotationStudio;
using Xunit;

namespace AudioNovelify.AnnotationStudio.Tests;

public sealed class SeriesMemoryTests
{
    private static SceneAnnotation Scene(string summary, params string[] characters) =>
        new(0, [], new SceneMeta("neutral", "", "", characters, null), summary);

    [Fact]
    public void Capture_then_Restore_round_trips_accumulator_state()
    {
        var original = new SceneSummaryAccumulator();
        original.Absorb(Scene("First scene happened.", "Minh", "Lan"));
        original.Absorb(Scene("Second scene happened.", "Lan", "Bao"));

        var json = SeriesMemorySerializer.ToJson(SeriesMemorySerializer.Capture(original));
        var restored = new SceneSummaryAccumulator();
        SeriesMemorySerializer.Restore(restored, SeriesMemorySerializer.FromJson(json));

        Assert.Equal(original.SceneCount, restored.SceneCount);
        Assert.Equal(original.StoryScenes, restored.StoryScenes);
        Assert.Equal(original.PreviousSceneSummary, restored.PreviousSceneSummary);
        Assert.Equal(
            original.KnownCharacters.OrderBy(n => n, StringComparer.Ordinal),
            restored.KnownCharacters.OrderBy(n => n, StringComparer.Ordinal));
        Assert.Equal(original.StorySoFar, restored.StorySoFar);
    }

    [Fact]
    public void FromJson_null_or_blank_returns_empty_state()
    {
        var empty = SeriesMemorySerializer.FromJson(null);
        Assert.Empty(empty.Scenes);
        Assert.Empty(empty.KnownCharacters);
        Assert.Equal(0, empty.SceneCount);

        Assert.Empty(SeriesMemorySerializer.FromJson("").Scenes);
        Assert.Empty(SeriesMemorySerializer.FromJson("   ").Scenes);
    }

    [Fact]
    public void Restore_resets_existing_state_before_replaying()
    {
        var accumulator = new SceneSummaryAccumulator();
        accumulator.Absorb(Scene("Old scene.", "Ghost"));

        SeriesMemorySerializer.Restore(accumulator, new SeriesMemoryState(
            1, ["Scene 1: Fresh scene."], ["Minh"]));

        Assert.Equal(1, accumulator.SceneCount);
        Assert.Equal(["Scene 1: Fresh scene."], accumulator.StoryScenes);
        Assert.Equal("Fresh scene.", accumulator.PreviousSceneSummary);
        Assert.Contains("Minh", accumulator.KnownCharacters);
        Assert.DoesNotContain("Ghost", accumulator.KnownCharacters);
    }

    [Fact]
    public void Capture_captures_story_scenes_in_order()
    {
        var accumulator = new SceneSummaryAccumulator();
        accumulator.Absorb(Scene("One."));
        accumulator.Absorb(Scene("Two."));

        var state = SeriesMemorySerializer.Capture(accumulator);
        Assert.Equal(2, state.SceneCount);
        Assert.Equal(["Scene 1: One.", "Scene 2: Two."], state.Scenes);
    }

    [Fact]
    public void Copy_constructor_clones_state()
    {
        var original = new SceneSummaryAccumulator();
        original.Absorb(Scene("Scena.", "A", "B"));

        var copy = new SceneSummaryAccumulator(original);
        Assert.Equal(original.SceneCount, copy.SceneCount);
        Assert.Equal(original.StoryScenes, copy.StoryScenes);
        Assert.Equal(original.KnownCharacters.OrderBy(n => n), copy.KnownCharacters.OrderBy(n => n));

        // The copy is independent: absorbing into it must not touch the original.
        copy.Absorb(Scene("Druga."));
        Assert.Equal(1, original.SceneCount);
        Assert.Equal(2, copy.SceneCount);
    }

    [Fact]
    public void Json_round_trip_is_stable()
    {
        var state = new SeriesMemoryState(1, ["Scene 1: Hola."], ["Minh"]);
        var json = SeriesMemorySerializer.ToJson(state);
        var again = SeriesMemorySerializer.ToJson(SeriesMemorySerializer.FromJson(json));
        Assert.Equal(json, again);
    }
}

public sealed class SeriesContextPromptTests
{
    private static SeriesContext Ctx(
        string? story = null,
        IReadOnlySet<string>? characters = null,
        IReadOnlyDictionary<string, string>? pron = null) =>
        new(story, characters, pron);

    [Fact]
    public void Null_context_produces_identical_prompt_to_before()
    {
        var withNull = AnnotationPromptBuilder.BuildUserPrompt("text", null, null, null, null);
        var without = AnnotationPromptBuilder.BuildUserPrompt("text");
        Assert.Equal(without, withNull);
    }

    [Fact]
    public void Context_story_fills_story_slot()
    {
        var prompt = AnnotationPromptBuilder.BuildUserPrompt(
            "scene text",
            seriesContext: Ctx(story: "Scene 1: The tower fell."));

        Assert.Contains("STORY SO FAR:", prompt);
        Assert.Contains("Scene 1: The tower fell.", prompt);
    }

    [Fact]
    public void Explicit_story_wins_over_context()
    {
        var prompt = AnnotationPromptBuilder.BuildUserPrompt(
            "scene text",
            storySoFar: "Explicit story.",
            seriesContext: Ctx(story: "Series story."));

        Assert.Contains("Explicit story.", prompt);
        Assert.DoesNotContain("Series story.", prompt);
    }

    [Fact]
    public void Context_characters_fill_known_characters_slot()
    {
        var prompt = AnnotationPromptBuilder.BuildUserPrompt(
            "scene text",
            seriesContext: Ctx(characters: new HashSet<string>(["Minh", "Lan"])));

        Assert.Contains("KNOWN CHARACTERS", prompt);
        Assert.Contains("Minh", prompt);
        Assert.Contains("Lan", prompt);
    }

    [Fact]
    public void Pronunciation_dictionary_is_folded_into_prompt()
    {
        var prompt = AnnotationPromptBuilder.BuildUserPrompt(
            "scene text",
            seriesContext: Ctx(pron: new Dictionary<string, string>
            {
                ["Séphira"] = "SEH-fih-rah",
            }));

        Assert.Contains("PRONUNCIATION DICTIONARY", prompt);
        Assert.Contains("Séphira: SEH-fih-rah", prompt);
    }

    [Fact]
    public void Empty_context_sections_are_omitted()
    {
        var prompt = AnnotationPromptBuilder.BuildUserPrompt(
            "scene text",
            seriesContext: Ctx());

        Assert.DoesNotContain("STORY SO FAR", prompt);
        Assert.DoesNotContain("KNOWN CHARACTERS", prompt);
        Assert.DoesNotContain("PRONUNCIATION DICTIONARY", prompt);
        Assert.Contains("SCENE TEXT:", prompt);
    }
}