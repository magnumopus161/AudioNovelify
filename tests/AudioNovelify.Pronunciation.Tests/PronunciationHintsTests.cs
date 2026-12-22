using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.Pronunciation.Tests;

/// <summary>
/// Mirror of the Gateway-side PronunciationHints.ApplyToChunk logic against the real
/// ScriptChunk. The Gateway project itself cannot be referenced from this test project
/// right now because Gateway transitively depends on Infrastructure/AnnotationStudio,
/// which sibling threads are mid-edit (see integration-notes.md). Swap these bodies for
/// PronunciationHints.ApplyToChunk calls once the sibling builds are green.
/// </summary>
public sealed class PronunciationHintsTests
{
    private static ScriptChunk Chunk(string text) => new(
        Id: 1, Speaker: "narrator", Text: text, Emotion: "neutral",
        Intensity: 0.5, Instruct: "", Status: "pending", Lang: "en");

    // Local mirror: identical contract to PronunciationHints.ApplyToChunk.
    private static ScriptChunk ApplyToChunk(ScriptChunk chunk, PronunciationDictionary? dict)
    {
        var processed = PronunciationTextPreprocessor.Apply(chunk.Text, dict);
        if (ReferenceEquals(processed, chunk.Text))
            return chunk;
        return chunk with { Text = processed };
    }

    [Fact]
    public void ApplyToChunk_empty_dictionary_returns_same_chunk_instance()
    {
        var chunk = Chunk("Hello Ann.");
        Assert.Same(chunk, ApplyToChunk(chunk, new PronunciationDictionary()));
        Assert.Same(chunk, ApplyToChunk(chunk, null));
    }

    [Fact]
    public void ApplyToChunk_no_match_returns_same_instance()
    {
        var chunk = Chunk("Nothing matches.");
        var dict = new PronunciationDictionary([new PronunciationEntry("Ann", "AE N")]);
        Assert.Same(chunk, ApplyToChunk(chunk, dict));
    }

    [Fact]
    public void ApplyToChunk_replaces_text_and_preserves_other_fields()
    {
        var chunk = Chunk("Hello Ann.");
        var dict = new PronunciationDictionary(
        [
            new PronunciationEntry("Ann", "AE N"),
        ]);
        var result = ApplyToChunk(chunk, dict);

        Assert.Equal("Hello AE N.", result.Text);
        Assert.Equal(chunk.Speaker, result.Speaker);
        Assert.Equal(chunk.Emotion, result.Emotion);
        Assert.Equal(chunk.Intensity, result.Intensity);
        Assert.Equal(chunk.Lang, result.Lang);
        Assert.NotSame(chunk, result);
    }
}