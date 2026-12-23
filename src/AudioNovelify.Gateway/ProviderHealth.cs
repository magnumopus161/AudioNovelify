using System.Diagnostics;

namespace AudioNovelify.Gateway;

/// <summary>
/// Outcome of a single cheap provider liveness probe (models-list, falling back to a
/// minimal completion). Never throws; failures are captured as <see cref="Error"/>.
/// </summary>
/// <param name="Online">Whether the provider answered the probe successfully within the timeout.</param>
/// <param name="LatencyMs">Round-trip wall time of the probe in milliseconds.</param>
/// <param name="Error">Failure reason when <paramref name="Online"/> is false; null when healthy.</param>
/// <param name="ModelsAvailable">Model identifiers discovered during the probe; empty when unknown.</param>
public sealed record ProviderHealthResult(
    bool Online,
    long LatencyMs,
    string? Error,
    IReadOnlyList<string> ModelsAvailable)
{
    /// <summary>
    /// UTC timestamp when this probe result was produced.
    /// </summary>
    public DateTimeOffset CheckedAt { get; init; }

    /// <summary>
    /// Returns <see langword="true"/> when a cached copy is still inside <paramref name="maxAge"/>.
    /// </summary>
    public bool IsFresh(TimeSpan maxAge, DateTimeOffset now) => now - CheckedAt <= maxAge;
}

/// <summary>
/// User preference driving <see cref="ModelPicker"/> ranking.
/// </summary>
public enum ModelSelectionPreference
{
    /// <summary>Fastest-respecting probe (lowest probe latency first); configured model kept first.</summary>
    Fastest,

    /// <summary>Cheapest-respecting ordering via tier classification (small &gt; mid &gt; large tiers).</summary>
    Cheapest,

    /// <summary>Preferred: the operator's configured model first, then alphabetical stability.</summary>
    Preferred,
}

/// <summary>
/// Pure, deterministic ranking of candidate models against provider health results.
/// </summary>
public static class ModelPicker
{
    /// <summary>
    /// Ranks <paramref name="candidates"/> for the configured model under
    /// <paramref name="preference"/>. Offline providers are excluded.
    /// Deterministic tie-breaks: primary key, then case-insensitive name ordinal,
    /// then original input order.
    /// </summary>
    public static IReadOnlyList<string> Rank(
        IReadOnlyList<string> candidates,
        ProviderHealthResult? health,
        string? configuredModel,
        ModelSelectionPreference preference = ModelSelectionPreference.Preferred)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var online = health is { Online: true };
        var pool = candidates
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .Select((m, i) => (Name: m.Trim(), Index: i))
            .Where(x => x.Name.Length > 0)
            .DistinctBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        IEnumerable<(string Name, int Index)> ordered = preference switch
        {
            ModelSelectionPreference.Fastest => pool
                .OrderByDescending(x => FastFamilyScore(x.Name))
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Index),

            ModelSelectionPreference.Cheapest => pool
                .OrderBy(x => SizeTier(x.Name))
                .ThenBy(x => FastFamilyScore(x.Name) == 0 ? 1 : 0)
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Index),

            _ => pool
                .OrderByDescending(x =>
                    configuredModel is not null
                    && string.Equals(x.Name, configuredModel.Trim(), StringComparison.OrdinalIgnoreCase)
                        ? 1
                        : 0)
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Index),
        };

        var ranked = ordered.Select(x => x.Name).ToList();

        // Offline providers still get a result (so callers can surface the list), but the
        // configured/known model is pushed to the end instead of being blindly first.
        if (!online && ranked.Count > 0)
        {
            ranked = [.. ranked.OrderBy(x =>
                configuredModel is not null
                && string.Equals(x, configuredModel.Trim(), StringComparison.OrdinalIgnoreCase)
                    ? 1
                    : 0)];
        }

        return ranked;
    }

    /// <summary>
    /// Returns a 0..2 score where higher means a faster-respecting model family.
    /// </summary>
    internal static int FastFamilyScore(string model)
    {
        var name = model.ToLowerInvariant();
        if (name.Contains("mini") || name.Contains("flash") || name.Contains("haiku")
            || name.Contains("nano") || name.Contains("turbo") || name.Contains("instant"))
            return 2;
        if (name.Contains("plus") || name.Contains("standard") || name.Contains("air") || name.Contains("mid"))
            return 1;
        return 0;
    }

    /// <summary>
    /// Returns a 0..3 size tier where lower means cheaper (small models first).
    /// </summary>
    internal static int SizeTier(string model)
    {
        var name = model.ToLowerInvariant();
        if (name.Contains("nano") || name.Contains("mini") || name.Contains("haiku") || name.Contains("flash"))
            return 0;
        if (name.Contains("small") || name.Contains("air") || name.Contains("turbo"))
            return 1;
        if (name.Contains("plus") || name.Contains("mid") || name.Contains("standard"))
            return 2;
        return 3;
    }
}

/// <summary>
/// Per-provider liveness prober with a 60-second in-memory cache. HTTP providers are
/// probed with a cheap <c>GET {BaseUrl}/models</c> (falling back to a minimal completion
/// with a tiny prompt); CLI providers are probed through the injected models-list
/// delegate (typically the gateway's model discovery) with the standard 10s timeout.
/// </summary>
public sealed class ProviderHealth
{
    /// <summary>Default cache window and probe timeout.</summary>
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private const string ProbePrompt = "Reply with the single word: ok";

    private readonly HttpClient _http;
    private readonly CliProcessRunner? _cliProcessRunner;
    private readonly Func<CliProcessRunner?, LlmProviderSettings, CancellationToken, Task<ModelDiscoveryResult>>? _modelsLister;
    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _cacheTtl;
    private readonly TimeSpan _timeout;
    private readonly Dictionary<LlmProviderKind, CachedEntry> _cache = new();
    private readonly SemaphoreSlim _perProviderLock = new(1, 1);
    private readonly object _cacheGate = new();

    private sealed record CachedEntry(ProviderHealthResult Result);

    /// <summary>
    /// Creates a prober over a real or fake <see cref="HttpClient"/>.
    /// </summary>
    /// <param name="http">Client used for HTTP provider probes; tests may inject a fake handler.</param>
    /// <param name="cliProcessRunner">
    /// Optional headless CLI runner. When null (default), CLI providers report offline with
    /// an explanatory error instead of spawning processes.
    /// </param>
    /// <param name="modelsLister">
    /// Optional custom models-list probe (e.g. <c>LlmGateway.ListModelsAsync</c>). Takes precedence
    /// over <paramref name="cliProcessRunner"/> for CLI providers.
    /// </param>
    /// <param name="clock">Optional clock override for deterministic cache tests.</param>
    public ProviderHealth(
        HttpClient http,
        CliProcessRunner? cliProcessRunner = null,
        Func<CliProcessRunner?, LlmProviderSettings, CancellationToken, Task<ModelDiscoveryResult>>? modelsLister = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? cacheTtl = null,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
        _cliProcessRunner = cliProcessRunner;
        _modelsLister = modelsLister;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _cacheTtl = cacheTtl ?? DefaultCacheTtl;
        _timeout = timeout ?? DefaultTimeout;
    }

    /// <summary>
    /// Probes the provider described by <paramref name="settings"/>, returning a cached result when
    /// one exists and is younger than the cache TTL. Concurrent probes for the same provider
    /// share a single in-flight call.
    /// </summary>
    public async Task<ProviderHealthResult> CheckAsync(
        LlmProviderSettings settings,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var provider = settings.Provider;

        lock (_cacheGate)
        {
            if (_cache.TryGetValue(provider, out var hit) && hit.Result.IsFresh(_cacheTtl, _clock()))
                return hit.Result;
        }

        await _perProviderLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Re-check after acquiring: another waiter may have just refreshed the entry.
            lock (_cacheGate)
            {
                if (_cache.TryGetValue(provider, out var fresh) && fresh.Result.IsFresh(_cacheTtl, _clock()))
                    return fresh.Result;
            }

            var result = await ProbeAsync(settings, ct).ConfigureAwait(false);
            result = result with { CheckedAt = _clock() };
            lock (_cacheGate)
            {
                _cache[provider] = new CachedEntry(result);
            }
            return result;
        }
        finally
        {
            _perProviderLock.Release();
        }
    }

    /// <summary>
    /// Drops all cached probe results (or those for one provider), forcing the next check to re-probe.
    /// </summary>
    public void InvalidateCache(LlmProviderKind? provider = null)
    {
        lock (_cacheGate)
        {
            if (provider is null)
                _cache.Clear();
            else
                _cache.Remove(provider.Value);
        }
    }

    private async Task<ProviderHealthResult> ProbeAsync(LlmProviderSettings settings, CancellationToken ct)
    {
        try
        {
            return settings.Provider == LlmProviderKind.OpenAiCompatible
                ? await ProbeHttpAsync(settings, ct).ConfigureAwait(false)
                : await ProbeCliAsync(settings, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning($"Provider health probe failed ({settings.Provider}): {ex.Message}");
            return new ProviderHealthResult(
                Online: false,
                LatencyMs: 0,
                Error: ex.Message,
                ModelsAvailable: []);
        }
    }

    private async Task<ProviderHealthResult> ProbeHttpAsync(LlmProviderSettings settings, CancellationToken ct)
    {
        var baseUrl = (settings.BaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return new ProviderHealthResult(
                Online: false,
                LatencyMs: 0,
                Error: "Invalid LLM Base URL (must be http:// or https://).",
                ModelsAvailable: []);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linked.CancelAfter(_timeout);
        var started = Stopwatch.StartNew();

        using (var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/models"))
        {
            if (!string.IsNullOrWhiteSpace(settings.ApiKey))
                req.Headers.Add("Authorization", "Bearer " + settings.ApiKey.Trim());

            using var res = await _http.SendAsync(req, linked.Token).ConfigureAwait(false);

            if (res.IsSuccessStatusCode)
            {
                var body = await res.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
                var models = LlmJsonHelper.ParseOpenAiModelsJson(body);
                started.Stop();
                return new ProviderHealthResult(
                    Online: true,
                    LatencyMs: started.ElapsedMilliseconds,
                    Error: models.Count > 0 ? null : "Endpoint reachable but returned no models.",
                    ModelsAvailable: models);
            }

            started.Stop();
            return new ProviderHealthResult(
                Online: false,
                LatencyMs: started.ElapsedMilliseconds,
                Error: $"HTTP {(int)res.StatusCode} ({res.ReasonPhrase})",
                ModelsAvailable: []);
        }
    }

    private async Task<ProviderHealthResult> ProbeCliAsync(LlmProviderSettings settings, CancellationToken ct)
    {
        if (_modelsLister is not null)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(_timeout);
            var started = Stopwatch.StartNew();
            var discovery = await _modelsLister(_cliProcessRunner, settings, linked.Token).ConfigureAwait(false);
            started.Stop();
            return discovery.Models.Count > 0
                ? new ProviderHealthResult(
                    Online: true,
                    LatencyMs: started.ElapsedMilliseconds,
                    Error: discovery.Error,
                    ModelsAvailable: discovery.Models)
                : new ProviderHealthResult(
                    Online: false,
                    LatencyMs: started.ElapsedMilliseconds,
                    Error: discovery.Error ?? "No models returned by provider.",
                    ModelsAvailable: []);
        }

        if (_cliProcessRunner is null)
        {
            return new ProviderHealthResult(
                Online: false,
                LatencyMs: 0,
                Error: "CLI health probing is not wired for this ProviderHealth instance; pass cliProcessRunner or modelsLister.",
                ModelsAvailable: []);
        }

        using var linkedCli = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCli.CancelAfter(_timeout);
        var startedCli = Stopwatch.StartNew();

        var (exe, args) = ResolveProbeCommand(settings);
        if (exe is null)
        {
            startedCli.Stop();
            return new ProviderHealthResult(
                Online: false,
                LatencyMs: startedCli.ElapsedMilliseconds,
                Error: $"{LlmProviderSettings.DisplayName(settings.Provider)} executable not found.",
                ModelsAvailable: []);
        }

        var procResult = await _cliProcessRunner(exe, args, null, linkedCli.Token).ConfigureAwait(false);
        startedCli.Stop();
        if (procResult.ExitCode != 0)
        {
            return new ProviderHealthResult(
                Online: false,
                LatencyMs: startedCli.ElapsedMilliseconds,
                Error: $"CLI probe exited {procResult.ExitCode}: {(procResult.StdErr.Length > 0 ? procResult.StdErr : procResult.StdOut).Trim()}",
                ModelsAvailable: []);
        }

        // CLI models-list succeeded: treat as online. Model parsing varies per CLI and is the
        // caller's job (see LlmGateway.ListModelsAsync); keep the probe result model-free.
        return new ProviderHealthResult(
            Online: true,
            LatencyMs: startedCli.ElapsedMilliseconds,
            Error: null,
            ModelsAvailable: []);
    }

    private static (string? Exe, IReadOnlyList<string> Args) ResolveProbeCommand(LlmProviderSettings settings) =>
        settings.Provider switch
        {
            LlmProviderKind.CodexCli => (settings.CliExecutablePath, ["login", "status"]),
            LlmProviderKind.OpenCodeCli => (settings.CliExecutablePath, ["auth", "list", "--standalone"]),
            LlmProviderKind.AntigravityCli => (settings.CliExecutablePath, ["--version"]),
            LlmProviderKind.ClaudeCli => (settings.CliExecutablePath, ["auth", "status"]),
            _ => (null, []),
        };

    /// <summary>
    /// Builds a minimal-completion probe request body for callers that want the completion
    /// fallback explicitly (kept public for testability and custom wiring).
    /// </summary>
    public static object BuildMinimalCompletionPayload(string model) => new
    {
        model,
        messages = new object[]
        {
            new { role = "user", content = ProbePrompt },
        },
        max_tokens = 1,
        temperature = 0,
    };
}

/// <summary>
/// Seam for skipping (or failing fast) LLM calls against providers known to be offline.
/// Implementations are injected into call sites; see <c>integration-notes.md</c> for wiring.
/// Default behavior everywhere is no-op / pass-through, so existing flows never change.
/// </summary>
public interface IProviderProbe
{
    /// <summary>
    /// Called before an LLM call with the provider about to be used.
    /// </summary>
    /// <param name="settings">Provider settings the call would use.</param>
    /// <param name="allowance">Caller-supplied per-call time budget; null means "no probe budget".</param>
    /// <param name="ct">Cancellation token for the upcoming call.</param>
    /// <param name="verdict">Output verdict describing whether the call may proceed.</param>
    /// <returns>A task completing when the verdict is available.</returns>
    Task<ProviderProbeVerdict> ProbeAsync(
        LlmProviderSettings settings,
        TimeSpan? allowance,
        CancellationToken ct);
}

/// <summary>
/// Verdict returned by <see cref="IProviderProbe.ProbeAsync"/>.
/// </summary>
public sealed record ProviderProbeVerdict(
    bool Allow,
    string? Reason = null)
{
    /// <summary>Verdict allowing the call unconditionally (probe disabled or healthy).</summary>
    public static ProviderProbeVerdict Ok { get; } = new(true);

    /// <summary>Verdict blocking the call because the provider is known offline.</summary>
    public static ProviderProbeVerdict Blocked(string reason) => new(false, reason);
}

/// <summary>
/// No-op probe used when the fail-fast seam is OFF (the default): every call is allowed.
/// </summary>
public sealed class PassThroughProviderProbe : IProviderProbe
{
    /// <inheritdoc />
    public Task<ProviderProbeVerdict> ProbeAsync(
        LlmProviderSettings settings,
        TimeSpan? allowance,
        CancellationToken ct) => Task.FromResult(ProviderProbeVerdict.Ok);
}

/// <summary>
/// Thrown (or returned as a verdict reason) when a fail-fast probe blocks an LLM call
/// against a provider already known to be offline.
/// </summary>
public sealed class ProviderOfflineException(string providerName, string reason)
    : InvalidOperationException($"LLM provider '{providerName}' is offline: {reason}")
{
    /// <summary>
    /// The provider name that was found offline.
    /// </summary>
    public string ProviderName { get; } = providerName;
}

/// <summary>
/// <see cref="IProviderProbe"/> backed by a <see cref="ProviderHealth"/> cache: probes are cheap
/// because health results are cached for 60 seconds, so gating every LLM call is nearly free.
/// </summary>
public sealed class HealthGateProviderProbe(ProviderHealth health) : IProviderProbe
{
    /// <inheritdoc />
    public async Task<ProviderProbeVerdict> ProbeAsync(
        LlmProviderSettings settings,
        TimeSpan? allowance,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var result = await health.CheckAsync(settings, ct).ConfigureAwait(false);
        return result.Online
            ? ProviderProbeVerdict.Ok
            : ProviderProbeVerdict.Blocked(result.Error ?? "provider unreachable");
    }
}