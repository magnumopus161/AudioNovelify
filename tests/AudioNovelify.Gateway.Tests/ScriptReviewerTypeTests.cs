using AudioNovelify.Core;
using AudioNovelify.Gateway;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public class ScriptReviewerTypeTests
{
    private sealed class Reply(string json) : ILlmCompletionClient
    {
        public Task<string> CompleteAsync(string systemPrompt, string userPrompt, double temperature = 0.7, CancellationToken ct = default) =>
            Task.FromResult(json);
    }

    [Fact]
    public async Task Review_tolerates_models_that_quote_numbers_or_use_other_types()
    {
        var chunks = new[]
        {
            new ScriptChunk(1, "Lan", "Go!", "neutral", 0.5, "", "pending"),
            new ScriptChunk(2, "Minh", "Why?", "neutral", 0.5, "keep", "pending"),
        };
        var reviewer = new LlmScriptReviewer(new Reply(
            """[{"id":"1","emotion":"angry","intensity":"0.9","instruct":"sharp"},{"id":2,"emotion":3,"intensity":"high","instruct":null}]"""));

        var result = await reviewer.ReviewAsync(chunks);

        Assert.Equal(("angry", 0.9, "sharp"), (result[0].Emotion, result[0].Intensity, result[0].Instruct));
        Assert.Equal(("neutral", 0.5, "keep"), (result[1].Emotion, result[1].Intensity, result[1].Instruct));
    }
}
