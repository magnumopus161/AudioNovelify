using AudioNovelify.Gateway;
using System.Net;
using System.Text;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class VoiceCatalogClientTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastPathAndQuery { get; private set; }
        public Dictionary<string, string> LastHeaders { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            LastRequest = req;
            LastPathAndQuery = req.RequestUri?.PathAndQuery;
            LastHeaders.Clear();
            foreach (var h in req.Headers)
                LastHeaders[h.Key] = string.Join(",", h.Value);
            CallCount++;
            return Task.FromResult(respond(req));
        }
    }

    private static TtsProviderSettings Eleven(string apiKey = "test-key") =>
        new(TtsProviderKind.ElevenLabs, "https://api.elevenlabs.io/v1", apiKey, "eleven_multilingual_v2", "voice");

    private const string CatalogJson = """
    {
      "voices": [
        {
          "voice_id": "v1",
          "name": "Priya",
          "gender": "female",
          "age": "young",
          "description": "A warm young narrator voice",
          "tags": ["warm", "narration", "female"],
          "use_count": 42
        },
        {
          "voice_id": "v2",
          "name": "Marcus",
          "gender": "male",
          "age": "middle_aged",
          "description": "Gruff authoritative narrator",
          "tags": ["deep", "gruff"],
          "use_count": 7
        }
      ]
    }
    """;

    [Fact]
    public async Task ListAsync_200_parses_catalog_and_sends_api_key_header()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(CatalogJson, Encoding.UTF8, "application/json"),
        });
        var client = new VoiceCatalogClient(new HttpClient(handler), () => Eleven());

        var result = await client.ListAsync();

        Assert.Null(result.Error);
        Assert.Equal(2, result.Voices.Count);
        Assert.Equal("v1", result.Voices[0].VoiceId);
        Assert.Equal("Priya", result.Voices[0].Name);
        Assert.Equal(new[] { "warm", "narration", "female" }, result.Voices[0].Tags);
        Assert.Equal(42, result.Voices[0].UseCount);
        Assert.Equal("test-key", handler.LastHeaders["xi-api-key"]);
        Assert.Contains("/voices", handler.LastPathAndQuery);
        Assert.Equal("https", handler.LastRequest!.RequestUri!.Scheme);
        Assert.Equal("api.elevenlabs.io", handler.LastRequest.RequestUri.Host);
    }

    [Fact]
    public async Task ListAsync_401_returns_failure_without_throwing()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var client = new VoiceCatalogClient(new HttpClient(handler), () => Eleven("bad-key"));

        var result = await client.ListAsync();

        Assert.Empty(result.Voices);
        Assert.NotNull(result.Error);
        Assert.Contains("401", result.Error);
    }

    [Fact]
    public async Task ListAsync_no_api_key_returns_friendly_message_without_calling_http()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("must not be called"));
        var client = new VoiceCatalogClient(new HttpClient(handler), () => Eleven(""));

        var result = await client.ListAsync();

        Assert.Empty(result.Voices);
        Assert.NotNull(result.Error);
        Assert.Contains("API key", result.Error);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task ListAsync_non_elevenlabs_provider_is_graceful_noop()
    {
        var handler = new StubHandler(_ => throw new InvalidOperationException("must not be called"));
        var client = new VoiceCatalogClient(new HttpClient(handler),
            () => new TtsProviderSettings(TtsProviderKind.OpenAiCompatible, "https://api.openai.com/v1", "k", "m", "v"));

        var result = await client.ListAsync();

        Assert.Empty(result.Voices);
        Assert.NotNull(result.Error);
        Assert.Contains("ElevenLabs", result.Error);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task ListAsync_malformed_body_returns_empty_catalog_not_throw()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{not json", Encoding.UTF8, "application/json"),
        });
        var client = new VoiceCatalogClient(new HttpClient(handler), () => Eleven());

        var result = await client.ListAsync();

        Assert.Empty(result.Voices);
        Assert.NotNull(result.Error);
    }

    [Theory]
    [InlineData("""{"voices":[{"voice_id":"v1","name":"A"},{"voice_id":"v1","name":"dup"}]}""", 1)]
    [InlineData("""{"voices":[{"name":"no id"},{"voice_id":"v2"}]}""", 1)]
    [InlineData("""[]""", 0)]
    [InlineData("""{"data":[{"voice_id":"v3"}]}""", 1)]
    [InlineData("garbage", 0)]
    [InlineData("", 0)]
    public void ParseCatalogJson_tolerates_shapes_and_duplicates(string json, int expected)
    {
        Assert.Equal(expected, VoiceCatalogClient.ParseCatalogJson(json).Count);
    }
}