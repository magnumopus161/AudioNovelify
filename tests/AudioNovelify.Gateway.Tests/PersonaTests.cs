using AudioNovelify.Gateway;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class PersonaTests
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
    public async Task GenerateAsync_returns_description_and_sample()
    {
        var llmJson = """{"description":"A gruff older soldier","sample":"Hold the line!"}""";
        var svc = new PersonaService(new HttpClient(new StubHandler(llmJson)), "http://localhost:1234", "local", "qwen");
        var p = await svc.GenerateAsync("MARCUS", new[] { "Hold the line!", "Charge!" });
        Assert.Equal("MARCUS", p.Speaker);
        Assert.Equal("A gruff older soldier", p.Description);
        Assert.Equal("Hold the line!", p.SampleText);
    }

    [Fact]
    public async Task GenerateAsync_malformed_json_throws_with_raw_snippet()
    {
        var llmJson = "{\"description\":\"gruff\", oops";
        var svc = new PersonaService(new HttpClient(new StubHandler(llmJson)), "http://localhost:1234", "local", "qwen");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.GenerateAsync("MARCUS", new[] { "Hold!" }));
        Assert.Contains("not valid JSON", ex.Message);
        Assert.Contains("gruff", ex.Message);
    }
}
