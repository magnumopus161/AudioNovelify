using System.Net;
using System.Text;
using AudioNovelify.Gateway;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class ProviderHealthTests
{
    private const string BaseUrl = "http://fake-llm.local/v1";

    private static LlmProviderSettings HttpSettings(
        string baseUrl = BaseUrl,
        string apiKey = "test-key") =>
        new(LlmProviderKind.OpenAiCompatible, baseUrl, apiKey, "qwen");

    private sealed class StubHttpHandler(Func<CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        public string? LastPathAndQuery { get; private set; }
        public string? LastAuthorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            CallCount++;
            LastPathAndQuery = request.RequestUri?.PathAndQuery;
            LastAuthorization = request.Headers.Authorization?.ToString();
            return responder(ct);
        }
    }

    private static Task<HttpResponseMessage> JsonTask(string body, HttpStatusCode? status = null) =>
        Task.FromResult(new HttpResponseMessage(status ?? HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });

    private static ProviderHealth BuildHttpHealth(
        StubHttpHandler handler,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? cacheTtl = null,
        TimeSpan? timeout = null) =>
        new(new HttpClient(handler), clock: clock, cacheTtl: cacheTtl, timeout: timeout);

    private static ProviderHealth BuildHttpHealth(
        StubHttpHandler handler,
        ClockHolder clock,
        TimeSpan? cacheTtl = null) =>
        new(new HttpClient(handler), clock: () => clock.Now, cacheTtl: cacheTtl);

    private sealed class ClockHolder
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    }

    [Fact]
    public async Task Http_probe_online_returns_models_and_latency()
    {
        var handler = new StubHttpHandler(_ => JsonTask("""{"data":[{"id":"qwen3"},{"id":"qwen3-mini"}]}"""));
        var health = BuildHttpHealth(handler);

        var result = await health.CheckAsync(HttpSettings());

        Assert.True(result.Online);
        Assert.Null(result.Error);
        Assert.Equal(["qwen3", "qwen3-mini"], result.ModelsAvailable);
        Assert.InRange(result.LatencyMs, 0L, 60_000L);
        Assert.Equal("/v1/models", handler.LastPathAndQuery);
        Assert.Equal("Bearer test-key", handler.LastAuthorization);
    }

    [Fact]
    public async Task Http_probe_slow_response_times_out_and_reports_offline()
    {
        var handler = new StubHttpHandler(async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return await JsonTask("""{"data":[]}""");
        });
        var health = BuildHttpHealth(handler, timeout: TimeSpan.FromMilliseconds(150));

        var result = await health.CheckAsync(HttpSettings());

        Assert.False(result.Online);
        Assert.NotNull(result.Error);
        Assert.Empty(result.ModelsAvailable);
    }

    [Fact]
    public async Task Http_probe_401_reports_offline_with_status_detail()
    {
        var handler = new StubHttpHandler(_ => JsonTask("""{"error":"bad key"}""", HttpStatusCode.Unauthorized));
        var health = BuildHttpHealth(handler);

        var result = await health.CheckAsync(HttpSettings());

        Assert.False(result.Online);
        Assert.Contains("401", result.Error);
        Assert.Empty(result.ModelsAvailable);
    }

    [Fact]
    public async Task Http_probe_malformed_json_is_reachable_but_model_empty()
    {
        var handler = new StubHttpHandler(_ => JsonTask("<not-json>"));
        var health = BuildHttpHealth(handler);

        var result = await health.CheckAsync(HttpSettings());

        // Reachable endpoint, unparseable payload: models unknown, flagged via Error.
        Assert.True(result.Online);
        Assert.Empty(result.ModelsAvailable);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task Http_probe_invalid_base_url_fails_fast_without_http_call()
    {
        var handler = new StubHttpHandler(_ => JsonTask("""{"data":[]}"""));
        var health = BuildHttpHealth(handler);

        var result = await health.CheckAsync(HttpSettings(baseUrl: "not-a-url"));

        Assert.False(result.Online);
        Assert.Contains("Base URL", result.Error);
        Assert.Equal(0, handler.CallCount);
    }

    [Fact]
    public async Task Cache_serves_second_check_without_new_http_call_and_expires_after_ttl()
    {
        var handler = new StubHttpHandler(_ => JsonTask("""{"data":[{"id":"qwen3"}]}"""));
        var clock = new ClockHolder();
        var health = BuildHttpHealth(handler, clock, cacheTtl: TimeSpan.FromSeconds(60));

        var first = await health.CheckAsync(HttpSettings());
        var second = await health.CheckAsync(HttpSettings());

        Assert.Same(first, second);
        Assert.Equal(1, handler.CallCount);

        // Advance past the TTL: next check must re-probe.
        clock.Now = clock.Now.AddSeconds(61);
        var third = await health.CheckAsync(HttpSettings());

        Assert.Equal(2, handler.CallCount);
        Assert.True(third.Online);
    }

    [Fact]
    public async Task Cache_is_per_provider_kind()
    {
        var handler = new StubHttpHandler(_ => JsonTask("""{"data":[{"id":"qwen3"}]}"""));
        var health = BuildHttpHealth(handler);

        await health.CheckAsync(HttpSettings());
        // A CLI provider shares no cache entry with the HTTP probe; without a wired
        // CLI runner it reports offline without touching the HTTP handler.
        var cliResult = await health.CheckAsync(
            new LlmProviderSettings(LlmProviderKind.CodexCli, BaseUrl, "", "", "codex.exe"));

        Assert.False(cliResult.Online);
        Assert.Contains("not wired", cliResult.Error);
        Assert.Equal(1, handler.CallCount);
    }

    [Fact]
    public async Task Invalidate_cache_forces_reprobe()
    {
        var handler = new StubHttpHandler(_ => JsonTask("""{"data":[{"id":"qwen3"}]}"""));
        var health = BuildHttpHealth(handler, new ClockHolder());

        await health.CheckAsync(HttpSettings());
        health.InvalidateCache();
        await health.CheckAsync(HttpSettings());

        Assert.Equal(2, handler.CallCount);
    }

    [Fact]
    public async Task Cli_probe_uses_injected_models_lister_and_caches_result()
    {
        var calls = 0;
        var handler = new StubHttpHandler(_ => throw new InvalidOperationException("HTTP must not be used for CLI probes"));
        var health = new ProviderHealth(
            new HttpClient(handler),
            modelsLister: (_, settings, _) =>
            {
                calls++;
                return Task.FromResult(new ModelDiscoveryResult(["gpt-5.3-codex"]));
            });

        var settings = new LlmProviderSettings(LlmProviderKind.OpenCodeCli, BaseUrl, "", "");
        var first = await health.CheckAsync(settings);
        var second = await health.CheckAsync(settings);

        Assert.True(first.Online);
        Assert.Equal(["gpt-5.3-codex"], first.ModelsAvailable);
        Assert.Same(first, second);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Cli_probe_reports_offline_when_models_lister_finds_nothing()
    {
        var handler = new StubHttpHandler(_ => throw new InvalidOperationException());
        var health = new ProviderHealth(
            new HttpClient(handler),
            modelsLister: (_, _, _) => Task.FromResult(new ModelDiscoveryResult([], "opencode auth missing")));

        var result = await health.CheckAsync(
            new LlmProviderSettings(LlmProviderKind.OpenCodeCli, BaseUrl, "", ""));

        Assert.False(result.Online);
        Assert.Contains("auth missing", result.Error);
    }

    [Fact]
    public void Freshness_helper_respects_max_age_boundary()
    {
        var checkedAt = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var result = new ProviderHealthResult(true, 10, null, []) { CheckedAt = checkedAt };

        Assert.True(result.IsFresh(TimeSpan.FromSeconds(60), checkedAt.AddSeconds(60)));
        Assert.False(result.IsFresh(TimeSpan.FromSeconds(60), checkedAt.AddSeconds(61)));
    }

    [Fact]
    public void Minimal_completion_payload_is_tiny_and_single_message()
    {
        var payload = ProviderHealth.BuildMinimalCompletionPayload("qwen");
        Assert.NotNull(payload);
        var json = System.Text.Json.JsonSerializer.Serialize(payload);
        Assert.Contains("qwen", json);
        Assert.DoesNotContain("choices", json);
    }
}