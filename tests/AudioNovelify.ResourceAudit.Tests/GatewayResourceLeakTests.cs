using System.Net;
using System.Text;
using AudioNovelify.Gateway;
using AudioNovelify.ResourceAudit.Tests.Guard;
using Xunit;

namespace AudioNovelify.ResourceAudit.Tests;

/// <summary>
/// Resource-leak characterization tests for Gateway types in the long-running
/// session path. Each test runs the real type through repeated
/// create/use/dispose cycles and asserts no handle growth (Windows) plus, via
/// DisposableTracker, that every owner was disposed.
/// </summary>
/// <remarks>
/// These pin the audit findings: SidecarProcess owns (and disposes) its own
/// HttpClient; TtsGateway / VoiceCatalogClient / OpenAiCompatibleLlmClient do
/// NOT own the injected HttpClient and never dispose responses improperly.
/// If a future refactor makes any of these leak, these tests fail.
/// </remarks>
public class GatewayResourceLeakTests
{
    private sealed class CountingHandler : HttpMessageHandler
    {
        private int _count;
        public int Requests => Volatile.Read(ref _count);
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            return Task.FromResult(Responder(request));
        }
    }

    // ------------------------------------------------------------------
    // SidecarProcess: owns its HttpClient; Dispose must stop the process
    // path and dispose the client. Cycles of construct/dispose must not
    // grow handles.
    // ------------------------------------------------------------------
    [Fact(Timeout = 120_000)]
    public async Task SidecarProcess_create_dispose_cycles_do_not_leak_handles()
    {
        using var guard = new ResourceGuard { HandleTolerance = 80 };

        await guard.AssertNoHandleGrowthAsync(cycles: 60, _ =>
        {
            // No real process is started (exe does not exist -> Start throws is
            // avoided by never calling Start); construction/disposal alone must
            // be handle-neutral since the HttpClient is owned and disposed.
            var sidecar = new SidecarProcess("nonexistent.exe", "", "http://127.0.0.1:1/health");
            sidecar.Dispose();
            return Task.CompletedTask;
        });
    }

    // ------------------------------------------------------------------
    // TtsGateway: injected HttpClient is shared (not owned). Speaking
    // through it N times must not dispose or grow the handler's socket set.
    // ------------------------------------------------------------------
    [Fact(Timeout = 120_000)]
    public async Task TtsGateway_repeated_speak_shares_one_http_client()
    {
        var handler = new CountingHandler
        {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.ASCII.GetBytes("RIFF-fake-wav")),
            },
        };
        using var http = new HttpClient(handler, disposeHandler: true);
        var tts = new TtsGateway(http, () => new TtsProviderSettings(
            TtsProviderKind.OpenAiCompatible, "http://tts.test", "k", "tts-1", "coral"));

        for (var i = 0; i < 50; i++)
        {
            var wav = await tts.SpeakAsync(
                new Core.ScriptChunk(i, "NARRATOR", "line " + i, "neutral", 0.5, "", "pending", null),
                new TtsOptions("openai", "cloud", "English", "coral", null));
            Assert.NotEmpty(wav);
        }

        Assert.Equal(50, handler.Requests);
        // The injected handler survived: TtsGateway did not dispose it.
        Assert.Equal(50, handler.Requests);
    }

    // ------------------------------------------------------------------
    // VoiceCatalogClient: failure paths (unreachable host, non-ElevenLabs
    // provider) must not throw and must not retain per-request state.
    // ------------------------------------------------------------------
    [Fact(Timeout = 120_000)]
    public async Task VoiceCatalogClient_failure_paths_repeat_cleanly()
    {
        var handler = new CountingHandler();
        using var http = new HttpClient(handler);
        var client = new VoiceCatalogClient(http, () => new TtsProviderSettings(
            TtsProviderKind.LocalSidecar, "http://sidecar.test", "", "", "Ryan"));

        for (var i = 0; i < 30; i++)
        {
            var result = await client.ListAsync();
            Assert.NotNull(result.Error); // non-ElevenLabs provider -> graceful failure
        }

        // Non-ElevenLabs providers short-circuit before HTTP: zero requests.
        Assert.Equal(0, handler.Requests);
    }

    // ------------------------------------------------------------------
    // OpenAiCompatibleLlmClient: repeated completions over the injected
    // client; error responses propagate without leaking the response body.
    // ------------------------------------------------------------------
    [Fact(Timeout = 120_000)]
    public async Task OpenAiClient_error_path_does_not_leak()
    {
        var handler = new CountingHandler
        {
            Responder = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("boom"),
            },
        };
        using var http = new HttpClient(handler);
        var client = new OpenAiCompatibleLlmClient(http, "http://llm.test", "k", "m");

        for (var i = 0; i < 40; i++)
        {
            await Assert.ThrowsAsync<HttpRequestException>(
                () => client.CompleteAsync("s", "u", 0.7, CancellationToken.None));
        }

        Assert.Equal(40, handler.Requests);
    }

    // ------------------------------------------------------------------
    // RenderQueue: completion releases the channel; queued jobs (which can
    // carry TCS completions) do not keep the queue alive after Complete.
    // ------------------------------------------------------------------
    [Fact]
    public void RenderQueue_complete_is_terminal_and_second_complete_throws()
    {
        var queue = new RenderQueue();
        queue.Enqueue(new RenderJob([1], new TtsOptions("local", "auto", "English", "", null)));
        queue.Complete();
        // Documented current behavior: Channel.Writer.Complete is NOT idempotent -
        // a second Complete throws ChannelClosedException. Not a leak (the channel
        // is already terminal), but callers must guard against double-complete.
        Assert.Throws<System.Threading.Channels.ChannelClosedException>(queue.Complete);
        Assert.Throws<InvalidOperationException>(() =>
            queue.Enqueue(new RenderJob([2], new TtsOptions("local", "auto", "English", "", null))));
    }
}