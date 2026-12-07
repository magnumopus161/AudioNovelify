using AudioNovelify.Core;
using AudioNovelify.Gateway;
using NAudio.Wave;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class TtsGatewayTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastPathAndQuery { get; private set; }
        public string? LastBody { get; private set; }
        public Dictionary<string, string> LastHeaders { get; } = new(StringComparer.OrdinalIgnoreCase);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            LastRequest = req;
            LastPathAndQuery = req.RequestUri?.PathAndQuery;
            LastHeaders.Clear();
            foreach (var h in req.Headers)
                LastHeaders[h.Key] = string.Join(",", h.Value);
            LastBody = req.Content is not null
                ? req.Content.ReadAsStringAsync(ct).GetAwaiter().GetResult()
                : null;
            return Task.FromResult(respond(req));
        }
    }

    private static HttpResponseMessage OkBytes(byte[] bytes, string contentType = "audio/wav")
    {
        var res = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(bytes),
        };
        res.Content.Headers.ContentType = new(contentType);
        return res;
    }

    [Fact]
    public async Task SpeakAsync_posts_locked_contract_and_returns_wav()
    {
        var handler = new StubHandler(_ => OkBytes(new byte[] { 1, 2, 3 }));
        var gw = new TtsGateway(new HttpClient(handler), "http://127.0.0.1:4200");
        var chunk = new ScriptChunk(0, "ELENA", "Ah!", "fear", 0.9, "Gasp.", "pending");
        var wav = await gw.SpeakAsync(chunk, new TtsOptions("local", "auto", "English", "Ryan", null));
        Assert.Equal(new byte[] { 1, 2, 3 }, wav);
        Assert.Equal("/tts/speak", handler.LastPathAndQuery);
        Assert.Contains("\"voice\":\"Ryan\"", handler.LastBody);
        Assert.Contains("\"text\":\"Ah!\"", handler.LastBody);
    }

    [Fact]
    public async Task SpeakAsync_openai_posts_audio_speech_with_bearer_and_instructions()
    {
        var handler = new StubHandler(_ => OkBytes(new byte[] { 82, 73, 70, 70 }));
        var gw = new TtsGateway(
            new HttpClient(handler),
            () => new TtsProviderSettings(
                TtsProviderKind.OpenAiCompatible,
                "https://api.openai.com/v1",
                "sk-test-123",
                "gpt-4o-mini-tts",
                "coral"));

        var chunk = new ScriptChunk(1, "ELENA", "Run!", "fear", 0.9, "Urgent whisper.", "pending");
        var wav = await gw.SpeakAsync(chunk, new TtsOptions("openai", "cloud", "English", "nova", null));

        Assert.Equal(new byte[] { 82, 73, 70, 70 }, wav);
        Assert.Equal("/v1/audio/speech", handler.LastPathAndQuery);
        Assert.Equal("Bearer sk-test-123", handler.LastHeaders["Authorization"]);

        using var doc = JsonDocument.Parse(handler.LastBody!);
        var root = doc.RootElement;
        Assert.Equal("gpt-4o-mini-tts", root.GetProperty("model").GetString());
        Assert.Equal("Run!", root.GetProperty("input").GetString());
        Assert.Equal("nova", root.GetProperty("voice").GetString());
        Assert.Equal("wav", root.GetProperty("response_format").GetString());
        Assert.Equal("Urgent whisper.", root.GetProperty("instructions").GetString());
    }

    [Fact]
    public async Task SpeakAsync_openai_omits_instructions_for_tts1_model()
    {
        var handler = new StubHandler(_ => OkBytes(new byte[] { 82, 73, 70, 70 }));
        var gw = new TtsGateway(
            new HttpClient(handler),
            () => new TtsProviderSettings(
                TtsProviderKind.OpenAiCompatible,
                "https://api.openai.com/v1",
                "sk-test-123",
                "tts-1",
                "alloy"));

        var chunk = new ScriptChunk(2, "MARCUS", "Stay calm.", "calm", 0.4, "Slow steady tone.", "pending");
        await gw.SpeakAsync(chunk, new TtsOptions("openai", "cloud", "English", "alloy", null));

        using var doc = JsonDocument.Parse(handler.LastBody!);
        Assert.False(doc.RootElement.TryGetProperty("instructions", out _));
    }

    [Fact]
    public async Task SpeakAsync_elevenlabs_posts_pcm24000_with_xi_api_key_and_wraps_valid_wav()
    {
        var rawPcm = new byte[] { 10, 0, 20, 0, 30, 0, 40, 0 };
        var handler = new StubHandler(_ => OkBytes(rawPcm, "application/octet-stream"));
        var gw = new TtsGateway(
            new HttpClient(handler),
            () => new TtsProviderSettings(
                TtsProviderKind.ElevenLabs,
                "https://api.elevenlabs.io/v1",
                "xi-secret",
                "eleven_multilingual_v2",
                "21m00Tcm4TlvDq8ikWAM"));

        var chunk = new ScriptChunk(3, "ELENA", "Hello!", "neutral", 0.5, "", "pending");
        var wav = await gw.SpeakAsync(chunk, new TtsOptions("elevenlabs", "cloud", "English", "voice_abc", null));

        Assert.Equal("/v1/text-to-speech/voice_abc?output_format=pcm_24000", handler.LastPathAndQuery);
        Assert.Equal("xi-secret", handler.LastHeaders["xi-api-key"]);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(wav, 8, 4));
        Assert.Equal(44 + rawPcm.Length, wav.Length);

        using var ms = new MemoryStream(wav);
        using var reader = new WaveFileReader(ms);
        Assert.Equal(24000, reader.WaveFormat.SampleRate);
        Assert.Equal(16, reader.WaveFormat.BitsPerSample);
        Assert.Equal(1, reader.WaveFormat.Channels);
    }

    [Fact]
    public async Task VoiceDesignAsync_openai_sends_description_as_instructions()
    {
        var handler = new StubHandler(_ => OkBytes(new byte[] { 82, 73, 70, 70 }));
        var gw = new TtsGateway(
            new HttpClient(handler),
            () => new TtsProviderSettings(
                TtsProviderKind.OpenAiCompatible,
                "https://api.openai.com/v1",
                "sk-test",
                "gpt-4o-mini-tts",
                "coral"));

        var wav = await gw.VoiceDesignAsync("Warm baritone narrator", "Hello world.");

        Assert.Equal("/v1/audio/speech", handler.LastPathAndQuery);
        Assert.Equal(new byte[] { 82, 73, 70, 70 }, wav);
        using var doc = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("Warm baritone narrator", doc.RootElement.GetProperty("instructions").GetString());
        Assert.Equal("Hello world.", doc.RootElement.GetProperty("input").GetString());
    }

    [Fact]
    public async Task VoiceDesignAsync_elevenlabs_decodes_base64_preview_to_wav()
    {
        var rawPcm = new byte[] { 1, 2, 3, 4, 5, 6 };
        var b64 = Convert.ToBase64String(rawPcm);
        var json = JsonSerializer.Serialize(new
        {
            previews = new[] { new { audio_base_64 = b64, generated_voice_id = "gen_1" } },
        });
        var handler = new StubHandler(_ => OkBytes(Encoding.UTF8.GetBytes(json), "application/json"));
        var gw = new TtsGateway(
            new HttpClient(handler),
            () => new TtsProviderSettings(
                TtsProviderKind.ElevenLabs,
                "https://api.elevenlabs.io/v1",
                "xi-key",
                "eleven_multilingual_v2",
                "voice_default"));

        var wav = await gw.VoiceDesignAsync("Crisp female voice", "Short text.");

        Assert.Equal("/v1/text-to-voice/design?output_format=pcm_24000", handler.LastPathAndQuery);
        Assert.Equal("xi-key", handler.LastHeaders["xi-api-key"]);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(44 + rawPcm.Length, wav.Length);

        using var doc = JsonDocument.Parse(handler.LastBody!);
        Assert.Equal("Crisp female voice", doc.RootElement.GetProperty("voice_description").GetString());
        Assert.True(doc.RootElement.GetProperty("auto_generate_text").GetBoolean());
    }

    [Fact]
    public async Task TestConnectionAsync_uses_models_for_openai_and_voices_for_elevenlabs()
    {
        var openAiHandler = new StubHandler(_ => OkBytes("{\"data\":[]}"u8.ToArray(), "application/json"));
        var openAiGw = new TtsGateway(
            new HttpClient(openAiHandler),
            () => new TtsProviderSettings(
                TtsProviderKind.OpenAiCompatible,
                "https://api.openai.com/v1",
                "sk-ok",
                "gpt-4o-mini-tts",
                "coral"));

        var (ok1, msg1) = await openAiGw.TestConnectionAsync();
        Assert.True(ok1);
        Assert.Contains("OpenAI", msg1);
        Assert.Equal("/v1/models", openAiHandler.LastPathAndQuery);
        Assert.Equal("Bearer sk-ok", openAiHandler.LastHeaders["Authorization"]);

        var elevenHandler = new StubHandler(_ => OkBytes("{\"voices\":[]}"u8.ToArray(), "application/json"));
        var elevenGw = new TtsGateway(
            new HttpClient(elevenHandler),
            () => new TtsProviderSettings(
                TtsProviderKind.ElevenLabs,
                "https://api.elevenlabs.io/v1",
                "xi-ok",
                "eleven_multilingual_v2",
                "21m00Tcm4TlvDq8ikWAM"));

        var (ok2, msg2) = await elevenGw.TestConnectionAsync();
        Assert.True(ok2);
        Assert.Contains("ElevenLabs", msg2);
        Assert.Equal("/v1/voices", elevenHandler.LastPathAndQuery);
        Assert.Equal("xi-ok", elevenHandler.LastHeaders["xi-api-key"]);
    }

    [Fact]
    public async Task ListModelsAsync_openai_prioritizes_tts_models_and_falls_back_for_custom_proxies()
    {
        var openAiPayload = """
            {
              "data": [
                { "id": "gpt-4o" },
                { "id": "tts-1-hd" },
                { "id": "whisper-1" },
                { "id": "gpt-4o-mini-tts" },
                { "id": "tts-1" },
                { "id": "text-embedding-3-small" }
              ]
            }
            """;
        var openAiHandler = new StubHandler(_ => OkBytes(Encoding.UTF8.GetBytes(openAiPayload), "application/json"));
        var openAiGw = new TtsGateway(
            new HttpClient(openAiHandler),
            () => new TtsProviderSettings(
                TtsProviderKind.OpenAiCompatible,
                "https://api.openai.com/v1",
                "sk-models",
                "gpt-4o-mini-tts",
                "coral"));

        var openAiResult = await openAiGw.ListModelsAsync();
        Assert.Null(openAiResult.Error);
        Assert.Equal("/v1/models", openAiHandler.LastPathAndQuery);
        Assert.Equal("Bearer sk-models", openAiHandler.LastHeaders["Authorization"]);
        Assert.Equal(["gpt-4o-mini-tts", "tts-1", "tts-1-hd"], openAiResult.Models);

        var proxyPayload = """{"data":[{"id":"my-custom-voice-v2"},{"id":"alt-narrator-v1"}]}""";
        var proxyHandler = new StubHandler(_ => OkBytes(Encoding.UTF8.GetBytes(proxyPayload), "application/json"));
        var proxyGw = new TtsGateway(
            new HttpClient(proxyHandler),
            () => new TtsProviderSettings(
                TtsProviderKind.OpenAiCompatible,
                "http://localhost:8880/v1",
                "",
                "",
                "coral"));

        var proxyResult = await proxyGw.ListModelsAsync();
        Assert.Null(proxyResult.Error);
        Assert.Equal(["alt-narrator-v1", "my-custom-voice-v2"], proxyResult.Models);
    }

    [Fact]
    public async Task ListModelsAsync_elevenlabs_filters_tts_capable_models()
    {
        var payload = """
            [
              { "model_id": "eleven_v3", "can_do_text_to_speech": true },
              { "model_id": "scribe_v1", "can_do_text_to_speech": false },
              { "model_id": "eleven_multilingual_v2", "can_do_text_to_speech": true },
              { "model_id": "eleven_multilingual_v2", "can_do_text_to_speech": true }
            ]
            """;
        var handler = new StubHandler(_ => OkBytes(Encoding.UTF8.GetBytes(payload), "application/json"));
        var gw = new TtsGateway(
            new HttpClient(handler),
            () => new TtsProviderSettings(
                TtsProviderKind.ElevenLabs,
                "https://api.elevenlabs.io/v1",
                "xi-list-key",
                "eleven_multilingual_v2",
                "21m00Tcm4TlvDq8ikWAM"));

        var result = await gw.ListModelsAsync();
        Assert.Null(result.Error);
        Assert.Equal("/v1/models", handler.LastPathAndQuery);
        Assert.Equal("xi-list-key", handler.LastHeaders["xi-api-key"]);
        Assert.Equal(["eleven_v3", "eleven_multilingual_v2"], result.Models);
    }
}
