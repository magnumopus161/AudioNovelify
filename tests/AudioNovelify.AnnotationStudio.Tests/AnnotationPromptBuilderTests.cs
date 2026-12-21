using Xunit;

namespace AudioNovelify.AnnotationStudio.Tests;

public class AnnotationPromptBuilderTests
{
    [Fact]
    public void BuildUserPrompt_Contains_Contract_And_Scene_Text()
    {
        var prompt = AnnotationPromptBuilder.BuildUserPrompt("Some scene text.");
        Assert.Contains("JSON CONTRACT", prompt);
        Assert.Contains("\"chunks\"", prompt);
        Assert.Contains("SCENE TEXT:", prompt);
        Assert.Contains("Some scene text.", prompt);
    }

    [Fact]
    public void BuildUserPrompt_Carries_Previous_Summary_Story_And_Characters()
    {
        var prompt = AnnotationPromptBuilder.BuildUserPrompt(
            "Scene text.",
            previousSceneSummary: "Minh left the rooftop.",
            storySoFar: "Scene 1: Minh climbed the roof.",
            knownCharacters: new HashSet<string>(["Minh", "Lan"]));

        Assert.Contains("PREVIOUS SCENE SUMMARY:", prompt);
        Assert.Contains("Minh left the rooftop.", prompt);
        Assert.Contains("STORY SO FAR:", prompt);
        Assert.Contains("KNOWN CHARACTERS", prompt);
        Assert.Contains("Lan, Minh", prompt); // sorted case-insensitively
    }

    [Fact]
    public void Parses_Well_Formed_Response()
    {
        var raw = """
            {
              "chunks": [
                { "speaker": "Minh", "text": "I'm fine.", "emotion": "tense", "intensity": 0.8, "instruct": "clipped", "pause_ms": 300 },
                { "speaker": "Lan", "text": "Sure you are.", "emotion": "mocking", "intensity": 0.6, "instruct": "dry" }
              ],
              "scene": {
                "mood": "tense",
                "ambience": "wind",
                "location": "rooftop",
                "characters": ["Minh", "Lan"],
                "image_prompt": "two students on a rooftop at dusk"
              },
              "summary": "Minh insists he is fine; Lan does not believe him."
            }
            """;

        var result = AnnotationPromptBuilder.TryParse(raw, sectionIndex: 0);

        Assert.Equal(2, result.Chunks.Count);
        Assert.Equal("Minh", result.Chunks[0].Speaker);
        Assert.Equal(300, result.Chunks[0].PauseMs);
        Assert.Null(result.Chunks[1].PauseMs);
        Assert.Equal("tense", result.Chunks[0].Emotion);
        Assert.NotNull(result.Scene);
        Assert.Equal(["Minh", "Lan"], result.Scene!.Characters);
        Assert.Equal("two students on a rooftop at dusk", result.Scene.ImagePromptHint);
        Assert.StartsWith("Minh insists", result.Summary);
    }

    [Fact]
    public void Parses_Response_With_Missing_Fields_Using_Defaults()
    {
        var raw = """
            { "chunks": [ { "text": "Just words, no other fields." } ] }
            """;

        var result = AnnotationPromptBuilder.TryParse(raw, sectionIndex: 3);

        var chunk = Assert.Single(result.Chunks);
        Assert.Equal("NARRATOR", chunk.Speaker);
        Assert.Equal("neutral", chunk.Emotion);
        Assert.Equal(0.5, chunk.Intensity);
        Assert.Equal("", chunk.Instruct);
        Assert.Null(result.Scene);
        Assert.Equal("", result.Summary);
        Assert.Equal(3, result.SectionIndex);
    }

    [Fact]
    public void Skips_Elements_Without_Text()
    {
        var raw = """
            { "chunks": [ { "speaker": "Ghost" }, { "text": "  " }, { "text": "Real line." } ] }
            """;

        var result = AnnotationPromptBuilder.TryParse(raw, 0);
        Assert.Single(result.Chunks);
        Assert.Equal("Real line.", result.Chunks[0].Text);
    }

    [Fact]
    public void Clamps_Intensity_Out_Of_Range()
    {
        var raw = """
            { "chunks": [ { "text": "Loud.", "intensity": 5.5 }, { "text": "Quiet.", "intensity": -2 } ] }
            """;

        var result = AnnotationPromptBuilder.TryParse(raw, 0);
        Assert.Equal(1.0, result.Chunks[0].Intensity);
        Assert.Equal(0.0, result.Chunks[1].Intensity);
    }

    [Fact]
    public void Handles_Bracketed_Commentary_Around_Json()
    {
        var raw = """
            Here is the annotated scene as requested:

            ```json
            { "chunks": [ { "text": "Wrapped in code fences." } ], "summary": "One line." }
            ```

            Let me know if you need changes!
            """;

        var result = AnnotationPromptBuilder.TryParse(raw, 0);
        Assert.Single(result.Chunks);
        Assert.Equal("One line.", result.Summary);
    }

    [Fact]
    public void Handles_Prose_Before_Json()
    {
        var raw = """
            Sure! I annotated the scene. Note: I used "quotes" inside strings carefully.
            { "chunks": [ { "text": "After prose." } ], "summary": "Parsed fine." }
            """;

        var result = AnnotationPromptBuilder.TryParse(raw, 0);
        Assert.Single(result.Chunks);
        Assert.Equal("Parsed fine.", result.Summary);
    }

    [Fact]
    public void Throws_With_Snippet_On_No_Json()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => AnnotationPromptBuilder.TryParse("I cannot annotate this scene.", 7));
        Assert.Contains("section 7", ex.Message);
        Assert.Contains("I cannot annotate", ex.Message);
    }

    [Fact]
    public void Throws_With_Snippet_On_Malformed_Json()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => AnnotationPromptBuilder.TryParse("{ \"chunks\": [ { \"text\": \"unclosed", 2));
        Assert.Contains("section 2", ex.Message);
        Assert.Contains("Raw snippet:", ex.Message);
    }

    [Fact]
    public void Throws_When_Response_Has_No_Usable_Content()
    {
        Assert.Throws<InvalidOperationException>(
            () => AnnotationPromptBuilder.TryParse("{ \"notes\": \"nothing useful\" }", 0));
    }

    [Fact]
    public void Handles_Wrong_Typed_Fields_Gracefully()
    {
        var raw = """
            { "chunks": [ { "text": "Ok.", "intensity": "loud", "pause_ms": "soon" } ],
              "scene": { "characters": "not-an-array" },
              "summary": 42 }
            """;

        var result = AnnotationPromptBuilder.TryParse(raw, 0);
        Assert.Single(result.Chunks);
        Assert.Equal(0.5, result.Chunks[0].Intensity); // wrong type -> default
        Assert.Null(result.Chunks[0].PauseMs);
        Assert.NotNull(result.Scene);
        Assert.Empty(result.Scene!.Characters);
        Assert.Equal("", result.Summary); // wrong type -> empty
    }

    [Fact]
    public void Handles_Top_Level_Array_Response()
    {
        // Some models ignore the contract and return a bare array of chunks.
        var raw = """
            [ { "speaker": "A", "text": "First." }, { "speaker": "B", "text": "Second." } ]
            """;

        var ex = Assert.Throws<InvalidOperationException>(
            () => AnnotationPromptBuilder.TryParse(raw, 0));
        Assert.Contains("section 0", ex.Message);
        Assert.Contains("Raw snippet:", ex.Message);
    }
}