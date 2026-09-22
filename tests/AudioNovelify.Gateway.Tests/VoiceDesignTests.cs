using AudioNovelify.Gateway;
using System.Net;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class VoiceDesignTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        public string? RequestUrl;
        private readonly byte[] _wav;
        public StubHandler(byte[] wav) => _wav = wav;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            RequestUrl = req.RequestUri?.AbsolutePath;
            var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_wav) };
            res.Content.Headers.ContentType = new("audio/wav");
            return Task.FromResult(res);
        }
    }

    [Fact]
    public async Task VoiceDesignAsync_posts_description_and_returns_wav()
    {
        var handler = new StubHandler(new byte[] { 9, 9 });
        var gw = new TtsGateway(new HttpClient(handler), "http://127.0.0.1:4200");
        var wav = await gw.VoiceDesignAsync("A warm male voice", "Hello.");
        Assert.Equal(new byte[] { 9, 9 }, wav);
        Assert.Equal("/tts/voice-design", handler.RequestUrl);
    }
}
