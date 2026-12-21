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
        public StubHandler(string json) => _json = json;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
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
    public async Task ReviewAsync_applies_corrected_emotion_and_keeps_ids()
    {
        var llmJson = """[{"id":0,"emotion":"angry","intensity":0.7,"instruct":"Snapping."}]""";
        var http = new HttpClient(new StubHandler(llmJson));
        var reviewer = new LlmScriptReviewer(http, "http://localhost:1234", "local", "qwen");
        var input = new[] { new ScriptChunk(0, "ELENA", "Leave!", "neutral", 0.2, "Calm.", "pending") };
        var fixed_ = await reviewer.ReviewAsync(input);
        Assert.Single(fixed_);
        Assert.Equal(0, fixed_[0].Id);
        Assert.Equal("angry", fixed_[0].Emotion);
        Assert.Equal("Snapping.", fixed_[0].Instruct);
    }

    [Fact]
    public async Task ReviewAsync_skips_elements_without_numeric_id()
    {
        var llmJson = """[{"emotion":"angry","instruct":"no id here"},{"id":0,"emotion":"happy","intensity":0.9}]""";
        var http = new HttpClient(new StubHandler(llmJson));
        var reviewer = new LlmScriptReviewer(http, "http://localhost:1234", "local", "qwen");
        var input = new[] { new ScriptChunk(0, "ELENA", "Leave!", "neutral", 0.2, "Calm.", "pending") };
        var fixed_ = await reviewer.ReviewAsync(input);
        Assert.Single(fixed_);
        Assert.Equal("happy", fixed_[0].Emotion);
    }

    [Fact]
    public async Task ReviewAsync_malformed_json_throws_with_raw_snippet()
    {
        var llmJson = "[{\"id\":0,\"emotion\":\"angry\"}, {oops";
        var http = new HttpClient(new StubHandler(llmJson));
        var reviewer = new LlmScriptReviewer(http, "http://localhost:1234", "local", "qwen");
        var input = new[] { new ScriptChunk(0, "ELENA", "Leave!", "neutral", 0.2, "Calm.", "pending") };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => reviewer.ReviewAsync(input));
        Assert.Contains("not valid JSON", ex.Message);
    }
}
