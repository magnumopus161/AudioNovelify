# ProviderHealth / ModelPicker / fail-fast seam — integration notes

Thread: stop blind LLM calls. Base commit 53343d6, .NET 10, branch master.
Files created by this thread (NEW only, no existing files edited):

- `src\AudioNovelify.Gateway\ProviderHealth.cs` — `ProviderHealthResult`, `ProviderHealth`,
  `ModelPicker`, `ModelSelectionPreference`, `IProviderProbe`, `ProviderProbeVerdict`,
  `PassThroughProviderProbe`, `HealthGateProviderProbe`, `ProviderOfflineException`.
- `tests\AudioNovelify.Gateway.Tests\ProviderHealthTests.cs` (12 tests)
- `tests\AudioNovelify.Gateway.Tests\ModelPickerTests.cs` (11 tests)
- `tests\AudioNovelify.Gateway.Tests\ProviderProbeGateTests.cs` (5 tests)
- `src\AudioNovelify.Gateway\ProviderHealth\integration-notes.md` (this file)

Test status: 28/28 green for these three classes (filter run). Gateway project builds clean.
The full Gateway.Tests suite has 11 pre-existing failures, all inside the sibling threads'
in-flight files (AutoCasterTests, CharacterBibleTests, LlmScriptTranslatorTests) — untouched here.

## What each piece does

### 1. `ProviderHealth` — per-provider liveness probe with 60s cache

```csharp
var health = new ProviderHealth(gatewayHttp, modelsLister: LlmGateway.ListModelsAsync);
var result = await health.CheckAsync(settings, ct);
// result: { Online, LatencyMs, Error, ModelsAvailable, CheckedAt }
```

- HTTP providers (`OpenAiCompatible`): cheap `GET {BaseUrl}/models` with the configured
  bearer key, 10s timeout (`DefaultTimeout`). Success parses models via the existing
  `LlmJsonHelper.ParseOpenAiModelsJson`; non-2xx / timeout / invalid URL produce
  `Online=false` with a human-readable `Error`. Malformed JSON = reachable but model-empty.
- CLI providers (`CodexCli`, `OpenCodeCli`, `AntigravityCli`): pass a
  `modelsLister` delegate (usually `gateway.ListModelsAsync` — it already handles CLI
  discovery, cache fallbacks and its own timeout) or a `CliProcessRunner`; with neither,
  the probe reports offline with an explanatory error instead of spawning processes.
- Cache: keyed by `LlmProviderKind`, 60s TTL (`DefaultCacheTtl`), injectable clock for
  deterministic tests. Concurrent checks for the same provider coalesce. `InvalidateCache()`
  forces a re-probe (call it from the Setup screen's "Test connection" button, below).
- `ProviderHealth.BuildMinimalCompletionPayload(model)` is available if a caller wants the
  tiny-prompt completion fallback wired explicitly.

### 2. `ModelPicker` — pure ranking

```csharp
var ranked = ModelPicker.Rank(health.ModelsAvailable, health, settings.Model, preference);
```

- `Preferred`: configured model first, then case-insensitive alphabetical.
- `Fastest`: fast-family score (mini/flash/haiku/nano/turbo > plus/standard/air > rest).
- `Cheapest`: size tier (nano/mini/haiku/flash first), then fast-family, then alphabetical.
- Offline/null health: purely alphabetical with the unverified configured model demoted last.
- Deterministic tie-breaks everywhere: primary key → name (OrdinalIgnoreCase) → input order.

### 3. Fail-fast seam (`IProviderProbe`) — default OFF

`LlmGateway` was NOT modified. The seam is a constructor-injectable interface plus
ready-made implementations; activation is opt-in per call site, documented below.

- `IProviderProbe.ProbeAsync(settings, allowance, ct)` → `ProviderProbeVerdict { Allow, Reason }`.
- `PassThroughProviderProbe` — no-op, allows everything (this is the default posture; using
  it or having no probe keeps today's behavior exactly).
- `HealthGateProviderProbe(health)` — gates on the cached health result (nearly free after
  the first probe: one HTTP call per 60s regardless of LLM call volume).
- `ProviderOfflineException` — what a gated call site throws when blocked.

## Where Setup should wire this (follow-up wiring steps)

All of these touch files owned by other threads/threads' areas, so this thread did NOT
edit them. Exact steps for whoever lands next:

1. **Composition root (where `LlmGateway` is constructed — Setup/UI services, i.e. where
   `new LlmGateway(http, getSettings, ...)` is called in `AudioNovelify.UI` / Setup view
   models):** after construction, create the shared prober once and keep it for the app
   lifetime:
   ```csharp
   _providerHealth = new ProviderHealth(sharedHttpClient, modelsLister: gateway.ListModelsAsync);
   _providerProbe = new HealthGateProviderProbe(_providerHealth); // default OFF = use PassThroughProviderProbe
   ```
2. **Setup screen status refresh (where `LlmGateway.CheckStatusAsync` / `ListModelsAsync`
   are invoked for the provider status badge):** call `_providerHealth.CheckAsync(settings)`
   and surface `Online` / `LatencyMs` / `ModelsAvailable.Count`. After a settings change or
   the "Test connection" button, call `_providerHealth.InvalidateCache(settings.Provider)`
   before re-checking so the badge reflects the new endpoint, not the 60s-old probe.
3. **Model dropdown population (where models are listed for the Model field):** feed
   `health.ModelsAvailable` through `ModelPicker.Rank(..., preference)` when the user picks
   a Fastest/Cheapest preference; today's plain list stays as `Preferred`.
4. **Fail-fast gating (optional, per call site — e.g. `AutoCaster`, `LlmScriptTranslator`,
   `PipelineStages` batch loops):** before `CompleteAsync`, do:
   ```csharp
   var verdict = await _providerProbe.ProbeAsync(_getSettings(), null, ct);
   if (!verdict.Allow)
       throw new ProviderOfflineException(
           LlmProviderSettings.DisplayName(settings.Provider), verdict.Reason ?? "offline");
   ```
   or equivalently inject `IProviderProbe` into the component and gate there. Construct with
   `PassThroughProviderProbe` where gating should remain off. Because the health cache is
   60s, gating adds no perceptible latency to normal flows.
5. **Tests:** mirror `ProviderProbeGateTests.GatedCompleteAsync` for any new gated call site.

## Known limitations (deliberate)

- CLI probes rely on the injected `modelsLister`/`CliProcessRunner`; `ProviderHealth` never
  resolves CLI executable paths itself (that logic lives in `LlmGateway.ResolveExecutable`
  and is reachable via the `modelsLister` hook without duplicating it).
- The HTTP probe prefers `/models`; if an endpoint lacks `/models` but serves
  `/chat/completions`, wire the completion fallback via `BuildMinimalCompletionPayload`
  at the call site.
- Cache is per-`ProviderHealth`-instance, in-memory only. One shared instance per app is
  the intended usage (see step 1).