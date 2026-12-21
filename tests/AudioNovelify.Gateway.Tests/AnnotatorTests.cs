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

    [Fact]
    public async Task AnnotateAsync_malformed_json_throws_with_raw_snippet()
    {
        var llmJson = "[{\"speaker\":\"ELENA\",\"text\":\"Ah!\"}, {broken";
        var http = new HttpClient(new StubHandler(llmJson));
        var anno = new LlmScriptAnnotator(http, "http://localhost:1234", "local", "qwen", "SYS", "USR");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => anno.AnnotateAsync("Ah!"));
        Assert.Contains("not valid JSON", ex.Message);
        Assert.Contains("ELENA", ex.Message);
    }

    [Fact]
    public async Task AnnotateAsync_missing_properties_fall_back_instead_of_throwing()
    {
        var llmJson = """
            [{"speaker":"ELENA","text":"Line one.","emotion":"neutral"},
             {"text":"Line two."},
             {"speaker":"ELENA"}]
            """;
        var http = new HttpClient(new StubHandler(llmJson));
        var anno = new LlmScriptAnnotator(http, "http://localhost:1234", "local", "qwen", "SYS", "USR");
        var chunks = await anno.AnnotateAsync("Ah!");

        // The element with no text is skipped; the one with no speaker gets NARRATOR.
        Assert.Equal(2, chunks.Count);
        Assert.Equal("ELENA", chunks[0].Speaker);
        Assert.Equal("NARRATOR", chunks[1].Speaker);
        Assert.Equal("Line two.", chunks[1].Text);
    }
}
