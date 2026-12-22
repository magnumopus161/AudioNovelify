using AudioNovelify.AnnotationStudio;
using AudioNovelify.Gateway;
using Xunit;
using Xunit.Abstractions;

namespace AudioNovelify.E2E.Tests;

/// <summary>
/// KEY-GATED (real LLM API): annotates one tiny scene section through the real
/// LlmGateway and parses the response with AnnotationPromptBuilder. Only runs
/// when LlmApiKey + LlmBaseUrl are present in .perch\test-secrets.json;
/// otherwise the test reports as skipped. Key material is never printed.
/// </summary>
public sealed class LiveLlmE2E(ITestOutputHelper output)
{
    private const string TinySection =
        "Minh stepped onto the rooftop. Rain hammered the railing.\n" +
        "\"You came,\" Lan said.\n" +
        "\"I promised,\" Minh answered.";

    [SkippableFact]
    public async Task Llm_AnnotatesOneTinySection()
    {
        KeyGate.RequireLlm(output);
        var secrets = TestSecrets.Current;

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        var gateway = new LlmGateway(
            http,
            () => new LlmProviderSettings(
                LlmProviderKind.OpenAiCompatible,
                secrets.LlmBaseUrl,
                secrets.LlmApiKey,
                string.IsNullOrWhiteSpace(secrets.LlmModel) ? "gpt-4o-mini" : secrets.LlmModel));

        var systemPrompt = AnnotationPromptBuilder.DefaultSystemPrompt;
        var userPrompt = AnnotationPromptBuilder.BuildUserPrompt(TinySection);

        var raw = await gateway.CompleteAsync(systemPrompt, userPrompt, temperature: 0.2);
        Assert.False(string.IsNullOrWhiteSpace(raw));
        output.WriteLine($"LLM responded with {raw.Length} chars.");

        var annotation = AnnotationPromptBuilder.TryParse(raw, sectionIndex: 0);
        Assert.NotNull(annotation);
        Assert.NotEmpty(annotation!.Chunks);
        Assert.All(annotation.Chunks, c => Assert.False(string.IsNullOrWhiteSpace(c.Text)));
        Assert.False(string.IsNullOrWhiteSpace(annotation.Summary));
        output.WriteLine(
            $"Parsed {annotation.Chunks.Count} annotated chunks; summary: " +
            annotation.Summary[..Math.Min(80, annotation.Summary.Length)] + "...");
        output.WriteLine("LiveLlmE2E complete (real LLM API).");
    }
}