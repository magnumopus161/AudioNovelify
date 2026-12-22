using System.Net;
using System.Text;
using AudioNovelify.Gateway;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class ProviderProbeGateTests
{
    private const string BaseUrl = "http://fake-llm.local/v1";

    private static LlmProviderSettings HttpSettings() =>
        new(LlmProviderKind.OpenAiCompatible, BaseUrl, "test-key", "qwen");

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            CallCount++;
            return Task.FromResult(responder(request));
        }
    }

    private sealed class CountingCompletionClient(string response) : ILlmCompletionClient
    {
        public int CallCount { get; private set; }

        public Task<string> CompleteAsync(
            string systemPrompt,
            string userPrompt,
            double temperature = 0.7,
            CancellationToken ct = default)
        {
            CallCount++;
            return Task.FromResult(response);
        }
    }

    /// <summary>
    /// Mirrors how call sites should wire the seam: consult the probe, throw when blocked.
    /// </summary>
    private static async Task<string> GatedCompleteAsync(
        ILlmCompletionClient client,
        IProviderProbe probe,
        LlmProviderSettings settings,
        CancellationToken ct = default)
    {
        var verdict = await probe.ProbeAsync(settings, allowance: null, ct);
        if (!verdict.Allow)
            throw new ProviderOfflineException(
                LlmProviderSettings.DisplayName(settings.Provider),
                verdict.Reason ?? "provider offline");
        return await client.CompleteAsync("sys", "usr", 0.7, ct);
    }

    [Fact]
    public async Task Pass_through_probe_allows_every_call()
    {
        var client = new CountingCompletionClient("hello");
        var settings = HttpSettings();

        var verdict = await new PassThroughProviderProbe().ProbeAsync(settings, null, CancellationToken.None);

        Assert.True(verdict.Allow);
        Assert.Null(verdict.Reason);

        // Full call path with the pass-through probe never touches health.
        var text = await GatedCompleteAsync(client, new PassThroughProviderProbe(), settings);
        Assert.Equal("hello", text);
        Assert.Equal(1, client.CallCount);
    }

    [Fact]
    public async Task Health_gate_fails_fast_when_provider_is_offline()
    {
        var handler = new StubHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            });
        var health = new ProviderHealth(new HttpClient(handler));
        var client = new CountingCompletionClient("should-not-run");
        var gate = new HealthGateProviderProbe(health);

        var ex = await Assert.ThrowsAsync<ProviderOfflineException>(
            () => GatedCompleteAsync(client, gate, HttpSettings()));

        Assert.Contains("offline", ex.Message);
        Assert.Contains("OpenAI-compatible", ex.Message);
        Assert.Equal(0, client.CallCount);
        // The gate itself made exactly one probe HTTP call.
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task Health_gate_lets_call_through_when_provider_is_online_and_caches()
    {
        var handler = new StubHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[{"id":"qwen"}]}""", Encoding.UTF8, "application/json"),
            });
        var health = new ProviderHealth(new HttpClient(handler));
        var client = new CountingCompletionClient("ok");
        var gate = new HealthGateProviderProbe(health);

        var text1 = await GatedCompleteAsync(client, gate, HttpSettings());
        var text2 = await GatedCompleteAsync(client, gate, HttpSettings());
        var text3 = await GatedCompleteAsync(client, gate, HttpSettings());

        Assert.Equal("ok", text1);
        Assert.Equal("ok", text2);
        Assert.Equal("ok", text3);
        Assert.Equal(3, client.CallCount);

        // Three gated calls, one probe: the 60s health cache absorbed the rest.
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public void Provider_offline_exception_carries_provider_name()
    {
        var ex = new ProviderOfflineException("Codex CLI (ChatGPT Login)", "not found");

        Assert.Equal("Codex CLI (ChatGPT Login)", ex.ProviderName);
        Assert.Contains("offline", ex.Message);
        Assert.IsAssignableFrom<InvalidOperationException>(ex);
    }

    [Fact]
    public async Task Blocked_gate_is_retriable_after_cache_invalidation()
    {
        var healthy = false;
        var handler = new StubHttpHandler(_ =>
            new HttpResponseMessage(healthy ? HttpStatusCode.OK : HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"data":[{"id":"qwen"}]}""", Encoding.UTF8, "application/json"),
            });
        var health = new ProviderHealth(new HttpClient(handler));
        var client = new CountingCompletionClient("recovered");
        var gate = new HealthGateProviderProbe(health);

        // First call fails: provider down.
        await Assert.ThrowsAsync<ProviderOfflineException>(
            () => GatedCompleteAsync(client, gate, HttpSettings()));

        // Provider recovers; operator invalidates the health cache (e.g. Setup "Test" button).
        healthy = true;
        health.InvalidateCache();

        var text = await GatedCompleteAsync(client, gate, HttpSettings());

        Assert.Equal("recovered", text);
        Assert.Equal(1, client.CallCount);
    }
}