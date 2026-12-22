# Resource Leak Audit - Gateway + Uno Services

Thread: leak-audit (T3 thread 3997939a-093f-49bf-b26b-11e9d4a5952c)
Date: 2026-12-22
Baseline: master @ 53343d6
Scope read: `src\AudioNovelify.Gateway\**` and `src\AudioNovelify.Uno\Services\**`
Constraints honored: no existing files edited (five sibling threads active); all
deliverables are new files under `tests\AudioNovelify.ResourceAudit.Tests\`.

## Constraint note (why nothing was fixed in place)

The task asked for minimal in-place fixes, but the shared rules forbid editing
any file the sibling threads could touch - which includes every file in
Gateway and Uno Services (AutoCast*, LlmScriptTranslator, CharacterBible are
in Gateway; VoicesComponent/ResultComponent/PlayerService owners are editing
adjacent surfaces). Editing in place would race their work. Therefore every
confirmed fix below is delivered as: (a) an exact patch spec in
`integration-notes.md` for the owning thread to apply, and (b) executable
characterization tests in this new project that pin the current clean
behavior and will fail if a regression is introduced.

## Findings table

| # | Location | Severity | Finding | Disposition |
|---|----------|----------|---------|-------------|
| 1 | `src\AudioNovelify.Uno\Services\AppServices.cs:228` | Medium | One `HttpClient` created in `Create()` and shared by TtsGateway, LlmGateway, LoraGateway. Disposed in `DisposeAsync()` (:416). Single client per app lifetime = correct pattern; no per-request churn. | CLEAN - no fix. Test: `TtsGateway_repeated_speak_shares_one_http_client` pins the shared-client contract. |
| 2 | `src\AudioNovelify.Uno\Services\EpisodeRunner.cs:455` | Low | Direct-execution TTS path (no queue, no injected render) creates `new HttpClient()` per stage execution, disposed in `finally` (:470). Per-run (not per-request) and disposed; socket exhaustion unlikely but the client is churny if episodes run back-to-back. | DEFERRED - one-line fix (reuse a static/singleton HttpClient or inject the app's `AppServices.Http`); spec in integration-notes.md. Not urgent: lifetime is per episode run, disposed deterministically. |
| 3 | `src\AudioNovelify.Gateway\SidecarProcess.cs:8` | Info | Owns a private `HttpClient` (2s timeout); `Dispose()` stops the process tree and disposes the client (:74-79). `Start()` kills a previously started process before restarting (:18-30) - no orphan on double-Start. | CLEAN. Test: `SidecarProcess_create_dispose_cycles_do_not_leak_handles` (ResourceGuard, 60 cycles). |
| 4 | `src\AudioNovelify.Gateway\TtsGateway.cs`, `VoiceCatalogClient.cs`, `LlmCompletionClient.cs` (OpenAiCompatibleLlmClient), `LoraGateway.cs`, `ProviderHealth.cs` | Info | All take an injected `HttpClient`; none owns it. Every `HttpResponseMessage` and `HttpRequestMessage` is `using`-disposed on all paths incl. error paths (`EnsureSuccessAsync` reads body inside the disposed-response scope). Linked CTSs (`CreateLinkedTokenSource`) all wrapped in `using` (TtsGateway:217, VoiceCatalogClient:76, LlmGateway:86/689, LlmScriptTranslator:140, ProviderHealth:287/323/350). | CLEAN - no fix. Tests pin behavior. |
| 5 | `src\AudioNovelify.Gateway\LlmGateway.cs:1283-1368` (RunProcessAsync / RunInteractiveProcessAsync) | Info | `Process` wrapped in `using`; `OperationCanceledException` path calls `TryKillProcessTree` before rethrow. stdout/stderr drained before stdin write (deadlock-safe). | CLEAN - no fix. |
| 6 | `src\AudioNovelify.VisualExport\FfmpegRunner.cs:37-116` | Info | `Process`, timeout CTS, linked CTS all `using`; cancel path kills tree and awaits drain tasks. Stderr buffer capped (rolling tail, clears at 4x cap). | CLEAN - no fix. |
| 7 | `src\AudioNovelify.Gateway\BatchRenderer.cs` | Info | DbContext: factory mode uses `await using` per operation (:232); shared-db mode is caller-owned and guarded by `_sharedDbLock` (not disposed by the renderer - correct, it does not own it). SemaphoreSlim gate disposed via `using` (:126) and released exactly once in `finally` (:214-217) even when progress reporting throws. Audio `byte[] wav` is a local per chunk, never a field; not retained after write (BlobCache stores an intended copy). | CLEAN - no fix. |
| 8 | `src\AudioNovelify.Gateway\PipelineRunner.cs`, `PipelineStageImpls.cs`, `ImageStudioImageStage.cs`, `EpisodeRunner.cs:422` | Info | Every `CreateDbContextAsync` site is `await using`. | CLEAN - no fix. |
| 9 | `src\AudioNovelify.Uno\Services\EditorTakeService.cs:73,219` | Info | Subscribes `_progress.Changed += OnProgress` in `StartAsync` (idempotent, lock-guarded) and unsubscribes in `DisposeAsync`. `AppServices.DisposeAsync` disposes it (:415). | CLEAN - no fix. |
| 10 | `src\AudioNovelify.Uno\Services\AppHost.cs:22,121` (TtsStatusChanged) | Medium | `AppHost.TtsStatusChanged` is invoked from `SetTtsStatus`; `DisposeAsync` (:124-137) cancels the render loop and disposes `_cts` but never clears the event. Subscribers found: `Components\AudioNovelifyApp.cs:36`, `Components\SetupComponent.cs:277`. AppHost lives for the app lifetime, so today this is bounded; but any test or hot-reload host that creates/disposes AppHost repeatedly would keep UI subscribers alive via the event. | DEFERRED - one-line fix (`TtsStatusChanged = null;` at the end of `DisposeAsync`); spec in integration-notes.md. Files owned by sibling threads (Uno Components) - not editable here. |
| 11 | `src\AudioNovelify.Uno\Services\EpisodeRunner.cs:235` (`StageEvent` / ForwardingProgress) | Low | `progress.StageObserved += evt => StageEvent?.Invoke(evt)` - `progress` is a per-run local (`ForwardingProgress`), so the subscription dies with the run. `EpisodeRunner` itself is constructed per episode run by callers. No accumulation observed. | CLEAN - no fix. |
| 12 | `src\AudioNovelify.Gateway\DatasetProjectStore.cs`, `ProviderHealth.cs` cache | Info | No unbounded collections: ProviderHealth cache is keyed by provider kind (max 4 entries); DatasetProjectStore holds only a lock object. | CLEAN - no fix. |
| 13 | `src\AudioNovelify.Gateway\RenderQueue.cs` | Low | Unbounded channel, but `Complete()` is terminal and `Enqueue` after completion throws instead of silently dropping. Jobs carrying `TaskCompletionSource` completions are GC-able once the queue completes. Note (found by test, not a leak): a second `Complete()` throws `ChannelClosedException` - not idempotent; callers must guard. | DEFERRED (hardening) - guard `Complete()` with a try/catch or `Interlocked` flag; spec in integration-notes.md if the owner wants it. Test: `RenderQueue_complete_is_terminal_and_second_complete_throws` pins current behavior. |
| 14 | `src\AudioNovelify.ImageStudio\GoogleImageProvider.cs:38`, `ComfyUiImageProvider.cs:70` | Medium (out of primary scope, found via Uno Services call path) | `ImageGenerationService.ResolveProvider()` (Uno Services :42-55) constructs a NEW `GoogleImageProvider`/`ComfyUiImageProvider` per call; each constructs its own `new HttpClient()` inside and neither provider implements `IDisposable`. `EpisodeRunner.BuildImageStage` calls the resolver per run. Per-image-run HttpClient churn + undisposed handler. | DEFERRED + REPORTED - ImageStudio is not in my edit scope and no sibling thread was named for it, but the wiring fix belongs to `ImageGenerationService` (cache the provider) and/or making providers IDisposable. Exact steps in integration-notes.md. Flagged for the integration owner. |

## Summary

- Confirmed leaks requiring fixes: 3 (findings #2, #10, #14) - all one-to-three-line
  changes in files owned by sibling threads or out of edit scope; exact specs
  in `integration-notes.md`.
- Everything else in the audited scope is clean: shared HttpClient per app,
  injected-client ownership discipline, uniform `using`/`await using` on
  responses, DbContexts, processes, and linked CTSs, event subscriptions
  paired with disposal, and no large byte[] retained in fields.
- New executable guard: `Guard\ResourceGuard.cs` (handle-growth assertion over
  N cycles + deterministic `DisposableTracker`), self-tested, and pointed at
  the real Gateway types in `GatewayResourceLeakTests.cs`.