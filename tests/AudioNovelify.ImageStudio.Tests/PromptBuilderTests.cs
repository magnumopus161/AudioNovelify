using Xunit;

namespace AudioNovelify.ImageStudio.Tests;

public class PromptBuilderTests
{
    private static readonly CharacterVisual Hero = new(
        "Aiko",
        "long silver hair, red ribbon, emerald eyes, school uniform with blazer, silver pendant");

    private static readonly CharacterVisual Rival = new(
        "Ren",
        "short black hair, glasses, tall, dark coat");

    [Fact]
    public void EmbedsStylePresetAndCharacterDescriptions_Verbatim()
    {
        var builder = new PromptBuilder();
        var prompt = builder.Build(
            new SceneChunkInfo("Aiko", "I won't lose again.", "defiant", 0.8),
            new[] { Hero, Rival });

        Assert.Contains("anime light novel", prompt);
        Assert.Contains(Hero.VisualDescription, prompt);          // verbatim
        Assert.DoesNotContain(Rival.VisualDescription, prompt);   // not in this scene
        Assert.Contains("Aiko:", prompt);
        Assert.Contains("defiant emotion", prompt);
        Assert.Contains("I won't lose again.", prompt);
    }

    [Fact]
    public void Intensity_High_ProducesDramaticDirection()
    {
        var builder = new PromptBuilder();
        var prompt = builder.Build(
            new SceneChunkInfo("Aiko", "Strike!", "furious", 0.95),
            new[] { Hero });

        Assert.Contains("dramatic", prompt);
        Assert.Contains("dynamic angles", prompt);
    }

    [Fact]
    public void Intensity_Low_ProducesCalmDirection()
    {
        var builder = new PromptBuilder();
        var prompt = builder.Build(
            new SceneChunkInfo("Aiko", "It's raining.", "calm", 0.1),
            new[] { Hero });

        Assert.Contains("calm, quiet composition", prompt);
    }

    [Fact]
    public void EmptyEmotion_StillProducesSceneDirection()
    {
        var builder = new PromptBuilder();
        var prompt = builder.Build(
            new SceneChunkInfo("Narrator", "The town slept.", "", 0.5),
            Array.Empty<CharacterVisual>());

        Assert.Contains("Scene:", prompt);
        Assert.DoesNotContain("Characters in this scene", prompt);
    }

    [Fact]
    public void SpeakerWithSuffix_MatchesCharacter()
    {
        var builder = new PromptBuilder();
        var prompt = builder.Build(
            new SceneChunkInfo("Aiko (worried)", "Is he okay?", "worried", 0.6),
            new[] { Hero });

        Assert.Contains(Hero.VisualDescription, prompt);
    }

    [Fact]
    public void LongText_IsTruncatedWithEllipsis()
    {
        var builder = new PromptBuilder();
        var longText = new string('x', 1000);
        var prompt = builder.Build(
            new SceneChunkInfo("Aiko", longText, "neutral", 0.5),
            new[] { Hero });

        Assert.Contains("...", prompt);
        Assert.DoesNotContain(new string('x', 301), prompt);
    }

    [Fact]
    public void CustomStylePreset_ReplacesDefault()
    {
        var builder = new PromptBuilder(StylePreset.Watercolor);
        var prompt = builder.Build(
            new SceneChunkInfo("Aiko", "hi", "happy", 0.5),
            new[] { Hero });

        Assert.Contains("watercolor", prompt);
        Assert.DoesNotContain("anime light novel", prompt);
    }

    [Fact]
    public void DefaultNegativePrompt_CoversCommonArtifacts()
    {
        var builder = new PromptBuilder();
        var negative = builder.BuildNegativePrompt();
        Assert.Contains("low quality", negative);
        Assert.Contains("watermark", negative);
    }

    [Fact]
    public void DuplicateCharacterEntries_AreNotRepeated()
    {
        var builder = new PromptBuilder();
        var prompt = builder.Build(
            new SceneChunkInfo("Aiko", "hi", "neutral", 0.5),
            new[] { Hero, Hero });

        var occurrences = CountOccurrences(prompt, Hero.VisualDescription);
        Assert.Equal(1, occurrences);
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0, index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }
}