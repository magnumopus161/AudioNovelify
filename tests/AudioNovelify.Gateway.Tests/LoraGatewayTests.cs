using AudioNovelify.Gateway;
using System.Net;
using System.Text;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class LoraGatewayTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        public List<string> Paths = new();
        public List<string> RawPaths = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Paths.Add(req.RequestUri?.AbsolutePath ?? "");
            RawPaths.Add(req.RequestUri?.ToString() ?? "");
            var last = Paths[^1];
            string body = last.StartsWith("/lora/status") ? """{"status":"done","progress":1.0,"adapterId":"narrator_warm_1"}"""
                : last == "/lora/models" ? """[{"adapterId":"narrator_warm_1","name":"narrator_warm"}]"""
                : """{"jobId":"job-1"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }

    [Fact]
    public async Task Train_lifecycle_posts_and_polls()
    {
        var gw = new LoraGateway(new HttpClient(new StubHandler()), "http://127.0.0.1:4200");
        var jobId = await gw.StartTrainAsync(new LoraTrainRequest("narrator_warm", "my_voice", 25, "5e-6", 32, 64));
        Assert.Equal("job-1", jobId);
        var st = await gw.GetStatusAsync(jobId);
        Assert.Equal("done", st.Status);
        var models = await gw.ListModelsAsync();
        Assert.Single(models);
    }

    [Fact]
    public async Task GetStatusAsync_escapes_job_id_in_url()
    {
        var handler = new StubHandler();
        var gw = new LoraGateway(new HttpClient(handler), "http://127.0.0.1:4200");
        await gw.GetStatusAsync("../../admin?x=1");

        // The id must arrive percent-encoded, not as a live path traversal.
        var raw = handler.RawPaths[^1];
        Assert.Contains(Uri.EscapeDataString("../../admin?x=1"), raw);
        var path = handler.Paths[^1];
        Assert.Equal("/lora/status/" + Uri.EscapeDataString("../../admin?x=1"), path);
        Assert.DoesNotContain("/admin", path);
    }
}
