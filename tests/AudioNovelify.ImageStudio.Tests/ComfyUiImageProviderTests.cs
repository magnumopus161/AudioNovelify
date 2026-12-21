using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace AudioNovelify.ImageStudio.Tests;

public class ComfyUiImageProviderTests
{
    private static readonly byte[] FakePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private const string HistoryDone = """
    {
      "abc-123": {
        "status": { "status_str": "success", "completed": true },
        "outputs": {
          "9": {
            "images": [
              { "filename": "audionovelify_00001.png", "subfolder": "", "type": "output" }
            ]
          }
        }
      }
    }
    """;

    private static ComfyUiImageProvider MakeProvider(FakeHttpHandler handler) =>
        new("http://127.0.0.1:8188",
            defaultCheckpoint: "myModel.safetensors",
            httpMessageHandler: handler,
            pollIntervalMs: 1);

    [Fact]
    public async Task FullFlow_PostPrompt_PollHistory_DownloadImage()
    {
        var handler = new FakeHttpHandler()
            .EnqueueJson("""{"prompt_id": "abc-123", "number": 1}""")   // POST /prompt
            .EnqueueJson("{}")                                          // first poll: still running
            .EnqueueJson(HistoryDone)                                   // second poll: done
            .EnqueueBytes(FakePng);                                     // GET /view

        var provider = MakeProvider(handler);
        var result = await provider.GenerateAsync(new ImageRequest
        {
            Prompt = "hero at sunset",
            Seed = 42,
            Width = 999,    // not a multiple of 8; provider must round down to 992
            Height = 1000,
        });

        Assert.Equal("comfyui", result.ProviderName);
        Assert.Equal(FakePng, result.ImageBytes);

        // 4 requests: prompt, 2 history polls, view
        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal("http://127.0.0.1:8188/prompt", handler.Requests[0].RequestUri!.ToString());
        Assert.Contains("/history/abc-123", handler.Requests[1].RequestUri!.ToString());
        Assert.Contains("/history/abc-123", handler.Requests[2].RequestUri!.ToString());
        var viewUrl = handler.Requests[3].RequestUri!.ToString();
        Assert.Contains("/view?", viewUrl);
        Assert.Contains("filename=audionovelify_00001.png", viewUrl);

        // Workflow substitution checks
        var workflowRaw = handler.RequestBodies[0];
        Assert.DoesNotContain("{{PROMPT}}", workflowRaw);
        Assert.DoesNotContain("{{SEED}}", workflowRaw);
        Assert.DoesNotContain("{{WIDTH}}", workflowRaw);
        var workflow = JsonDocument.Parse(workflowRaw).RootElement;
        var ksampler = workflow.GetProperty("7").GetProperty("inputs");
        Assert.Equal(42, ksampler.GetProperty("seed").GetInt64());
        var emptyLatent = workflow.GetProperty("6").GetProperty("inputs");
        Assert.Equal(992, emptyLatent.GetProperty("width").GetInt32()); // 1000 rounded down to multiple of 8
        var positive = workflow.GetProperty("4").GetProperty("inputs").GetProperty("text").GetString()!;
        Assert.Contains("hero at sunset", positive);
        Assert.Contains("anime light novel", positive); // style preset embedded
        var checkpoint = workflow.GetProperty("3").GetProperty("inputs").GetProperty("ckpt_name").GetString();
        Assert.Equal("myModel.safetensors", checkpoint);
    }

    [Fact]
    public async Task RandomSeed_WhenNotSpecified_IsWithinRange()
    {
        var handler = new FakeHttpHandler()
            .EnqueueJson("""{"prompt_id": "p1"}""")
            .EnqueueJson(HistoryDone.Replace("abc-123", "p1"))
            .EnqueueBytes(FakePng);

        var provider = MakeProvider(handler);
        await provider.GenerateAsync(new ImageRequest { Prompt = "x", Seed = null });

        var workflow = JsonDocument.Parse(handler.RequestBodies[0]).RootElement;
        var seed = workflow.GetProperty("7").GetProperty("inputs").GetProperty("seed").GetInt64();
        Assert.InRange(seed, 0, int.MaxValue);
    }

    [Fact]
    public async Task ValidationFailure_ThrowsWithNodeErrors()
    {
        var handler = new FakeHttpHandler().EnqueueJson(
            """{"error": "Checkpoint name not found", "node_errors": {"3": {"errors": [{"type": "value_not_in_list"}]}}}""",
            HttpStatusCode.BadRequest);

        var provider = MakeProvider(handler);
        var ex = await Assert.ThrowsAsync<ImageGenerationException>(
            () => provider.GenerateAsync(new ImageRequest { Prompt = "x" }));

        Assert.Equal(400, ex.StatusCode);
        Assert.Contains("Checkpoint name not found", ex.Message);
        Assert.Contains("node_errors", ex.Message);
    }

    [Fact]
    public async Task ExecutionErrorStatus_InHistory_Throws()
    {
        var handler = new FakeHttpHandler()
            .EnqueueJson("""{"prompt_id": "p1"}""")
            .EnqueueJson("""
            {"p1": {"status": {"status_str": "error"}, "outputs": {}}}
            """);

        var provider = MakeProvider(handler);
        var ex = await Assert.ThrowsAsync<ImageGenerationException>(
            () => provider.GenerateAsync(new ImageRequest { Prompt = "x" }));

        Assert.Contains("execution error", ex.Message);
    }

    [Fact]
    public async Task Timeout_WhenHistoryNeverCompletes_Throws()
    {
        // /prompt accepted once; every /history call returns {} forever -> provider must give up.
        var handler = new PollForeverHandler();
        var provider = new ComfyUiImageProvider(
            "http://127.0.0.1:8188",
            httpMessageHandler: handler,
            pollTimeoutMs: 150,
            pollIntervalMs: 10);

        var ex = await Assert.ThrowsAsync<ImageGenerationException>(
            () => provider.GenerateAsync(new ImageRequest { Prompt = "x" }));

        Assert.Contains("timed out", ex.Message);
        Assert.True(handler.HistoryPollCount >= 2, $"expected multiple polls, got {handler.HistoryPollCount}");
    }

    [Fact]
    public void Constructor_RejectsBadUrl()
    {
        Assert.Throws<ArgumentException>(() => new ComfyUiImageProvider(""));
        Assert.Throws<ArgumentException>(() => new ComfyUiImageProvider("not-a-url"));
    }

    [Fact]
    public void HistoryParser_EmptyObjectMeansNotDone()
    {
        Assert.Null(ComfyUiImageProvider.TryParseHistoryImage("{}"));
    }

    /// <summary>Accepts /prompt, then answers every /history with {} forever (timeout test).</summary>
    private sealed class PollForeverHandler : HttpMessageHandler
    {
        public int HistoryPollCount;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/history"))
            {
                HistoryPollCount++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"prompt_id": "p1"}""", Encoding.UTF8, "application/json"),
            });
        }
    }
}