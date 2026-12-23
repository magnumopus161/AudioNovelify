using System.Net;
using AudioNovelify.Core;
using AudioNovelify.Gateway;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public class Qwen3TtsTests
{
    private sealed class Capture : HttpMessageHandler
    {
        public List<(string Path, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.RequestUri!.AbsolutePath, await request.Content!.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[64]) };
        }
    }

    private static (TtsGateway Gateway, Capture Sent) Build(string model)
    {
        var sent = new Capture();
        var gateway = new TtsGateway(
            new HttpClient(sent),
            () => new TtsProviderSettings(TtsProviderKind.OpenAiCompatible, "http://tts/v1", "k", model, "Ryan"));
        return (gateway, sent);
    }

    [Theory]
    [InlineData("qwen3-tts", true)]
    [InlineData("kokoro", false)]
    public async Task Reference_wav_and_transcript_are_sent_only_to_a_backend_that_uses_them(string model, bool sends)
    {
        var dir = Directory.CreateTempSubdirectory("an-ref-").FullName;
        try
        {
            var wav = Path.Combine(dir, "lan.wav");
            await File.WriteAllBytesAsync(wav, [1, 2, 3]);
            await File.WriteAllTextAsync(Path.Combine(dir, "lan.txt"), "Hello, I am Lan.");
            var (gateway, sent) = Build(model);

            await gateway.SpeakAsync(
                new ScriptChunk(1, "Lan", "Hi.", "neutral", 0.5, "", "pending"),
                new TtsOptions("", "", "", "Ryan", null, ReferenceWavPath: wav));

            var body = sent.Requests.Single().Body;
            Assert.Equal(sends, body.Contains("\"ref_audio\":\"AQID\""));
            Assert.Equal(sends, body.Contains("\"ref_text\":\"Hello, I am Lan.\""));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Voice_design_uses_the_design_endpoint()
    {
        var (gateway, sent) = Build("qwen3-tts");

        await gateway.VoiceDesignAsync("A calm old man", "Good evening.");

        var request = sent.Requests.Single();
        Assert.Equal("/v1/audio/design", request.Path);
        Assert.Contains("\"instructions\":\"A calm old man\"", request.Body);
    }
}
