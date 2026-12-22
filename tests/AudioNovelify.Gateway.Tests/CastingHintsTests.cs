using AudioNovelify.Gateway;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class CastingHintsTests
{
    [Fact]
    public void Parse_hints_from_plain_json()
    {
        var hints = PersonaService.ParseCastingHints(
            """{"genderHint":"female","ageHint":"young adult","voiceTraits":["warm","deep"]}""");

        Assert.NotNull(hints);
        Assert.Equal("female", hints!.GenderHint);
        Assert.Equal("young adult", hints.AgeHint);
        Assert.Equal(["warm", "deep"], hints.VoiceTraits);
    }

    [Fact]
    public void Parse_hints_from_markdown_fenced_json_with_prose()
    {
        var raw = """
        Here are the hints:
        ```json
        {"genderHint": "male", "ageHint": "senior", "voiceTraits": ["gruff"]}
        ```
        Hope that helps!
        """;

        var hints = PersonaService.ParseCastingHints(raw);

        Assert.NotNull(hints);
        Assert.Equal("male", hints!.GenderHint);
        Assert.Equal(["gruff"], hints.VoiceTraits);
    }

    [Fact]
    public void Parse_missing_fields_yield_partial_hints()
    {
        var hints = PersonaService.ParseCastingHints("""{"genderHint":"male"}""");

        Assert.NotNull(hints);
        Assert.Equal("male", hints!.GenderHint);
        Assert.Null(hints.AgeHint);
        Assert.Empty(hints.VoiceTraits);
    }

    [Fact]
    public void Parse_empty_strings_become_null_and_all_empty_yields_null()
    {
        Assert.Null(PersonaService.ParseCastingHints("""{"genderHint":"","ageHint":"","voiceTraits":[]}"""));
        Assert.Null(PersonaService.ParseCastingHints("""{"genderHint":"  "}"""));
    }

    [Fact]
    public void Parse_wrong_types_are_ignored_not_thrown()
    {
        var hints = PersonaService.ParseCastingHints(
            """{"genderHint":42,"ageHint":true,"voiceTraits":"warm","extra":null}""");

        Assert.Null(hints);
    }

    [Fact]
    public void Parse_voice_traits_skips_non_string_entries()
    {
        var hints = PersonaService.ParseCastingHints(
            """{"voiceTraits":["warm",42,null,"deep",""]}""");

        Assert.NotNull(hints);
        Assert.Equal(["warm", "deep"], hints!.VoiceTraits);
    }

    [Fact]
    public void Parse_invalid_json_returns_null()
    {
        Assert.Null(PersonaService.ParseCastingHints("not json at all {{{"));
        Assert.Null(PersonaService.ParseCastingHints(""));
        Assert.Null(PersonaService.ParseCastingHints(null));
    }

    [Fact]
    public async Task GetCastingHintsAsync_llm_failure_degrades_to_null()
    {
        var svc = new PersonaService(new ThrowingLlm());
        var hints = await svc.GetCastingHintsAsync("ELENA", "young scholar");
        Assert.Null(hints);
    }

    private sealed class ThrowingLlm : ILlmCompletionClient
    {
        public Task<string> CompleteAsync(string systemPrompt, string userPrompt, double temperature = 0.7, CancellationToken ct = default) =>
            throw new HttpRequestException("llm down");
    }
}