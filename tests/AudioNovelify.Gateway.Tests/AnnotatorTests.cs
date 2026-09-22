using AudioNovelify.Gateway;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class AnnotatorTests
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
    public async Task AnnotateAsync_parses_chunks_and_fixes_bad_emotion()
    {
        var llmJson = """[{"speaker":"ELENA","text":"Ah!","emotion":"terrified","intensity":0.9,"instruct":"Gasp."}]""";
        var http = new HttpClient(new StubHandler(llmJson));
        var anno = new LlmScriptAnnotator(http, "http://localhost:1234", "local", "qwen", "SYS", "USR");
        var chunks = await anno.AnnotateAsync("Ah!");
        Assert.Single(chunks);
        Assert.Equal("ELENA", chunks[0].Speaker);
        Assert.Equal("neutral", chunks[0].Emotion);
    }
}
