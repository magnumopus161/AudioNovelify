using AudioNovelify.Core;
using AudioNovelify.Gateway;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class ReviewerTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly string _json;
        public string? LastBody;
        public StubHandler(string json) => _json = json;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            LastBody = req.Content!.ReadAsStringAsync(ct).GetAwaiter().GetResult();
            var body = JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = _json } } }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public async Task ReviewAsync_sends_the_configured_system_prompt()
    {
        var handler = new StubHandler("[]");
        var reviewer = new LlmScriptReviewer(new HttpClient(handler),
            "http://localhost:1234", "local", "qwen", "CUSTOM REVIEW PROMPT");
        await reviewer.ReviewAsync(
            new[] { new ScriptChunk(0, "ELENA", "Leave!", "neutral", 0.2, "Calm.", "pending") });
        Assert.Contains("CUSTOM REVIEW PROMPT", handler.LastBody);
    }

    [Fact]
    public async Task ReviewAsync_applies_corrected_emotion_and_keeps_ids()
    {
        var llmJson = """[{"id":0,"emotion":"angry","intensity":0.7,"instruct":"Snapping."}]""";
        var http = new HttpClient(new StubHandler(llmJson));
        var reviewer = new LlmScriptReviewer(http, "http://localhost:1234", "local", "qwen",
            AppConfig.DefaultReviewSystem);
        var input = new[] { new ScriptChunk(0, "ELENA", "Leave!", "neutral", 0.2, "Calm.", "pending") };
        var fixed_ = await reviewer.ReviewAsync(input);
        Assert.Single(fixed_);
        Assert.Equal(0, fixed_[0].Id);
        Assert.Equal("angry", fixed_[0].Emotion);
        Assert.Equal("Snapping.", fixed_[0].Instruct);
    }
}
