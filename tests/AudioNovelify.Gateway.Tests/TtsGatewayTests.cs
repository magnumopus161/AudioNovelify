using AudioNovelify.Core;
using AudioNovelify.Gateway;
using System.Net;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class TtsGatewayTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        public string? RequestUrl;
        public string? LastBody;
        private readonly byte[] _wav;
        public StubHandler(byte[] wav) => _wav = wav;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            RequestUrl = req.RequestUri?.AbsolutePath;
            LastBody = req.Content!.ReadAsStringAsync(ct).GetAwaiter().GetResult();
            var res = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_wav)
            };
            res.Content.Headers.ContentType = new("audio/wav");
            return Task.FromResult(res);
        }
    }

    [Fact]
    public async Task SpeakAsync_posts_locked_contract_and_returns_wav()
    {
        var handler = new StubHandler(new byte[] { 1, 2, 3 });
        var gw = new TtsGateway(new HttpClient(handler), "http://127.0.0.1:4200");
        var chunk = new ScriptChunk(0, "ELENA", "Ah!", "fear", 0.9, "Gasp.", "pending");
        var wav = await gw.SpeakAsync(chunk, new TtsOptions("local", "auto", "English", "Ryan", null));
        Assert.Equal(new byte[] { 1, 2, 3 }, wav);
        Assert.Equal("/tts/speak", handler.RequestUrl);
        Assert.Contains("\"voice\":\"Ryan\"", handler.LastBody);
        Assert.Contains("\"text\":\"Ah!\"", handler.LastBody);
    }
}
