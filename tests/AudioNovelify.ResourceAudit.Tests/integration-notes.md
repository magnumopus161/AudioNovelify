# Integration Notes - Resource Leak Audit Fixes

Thread: leak-audit. No existing files were edited (sibling-thread constraint).
Apply these in the owning threads' sessions; each is a minimal diff.

## Wiring steps (exact)

### 1. EpisodeRunner direct-TTS HttpClient churn (finding #2)

File: `src\AudioNovelify.Uno\Services\EpisodeRunner.cs`, inside
`EpisodeTtsStage.ExecuteAsync` (currently line ~455).

Current:
```csharp
// No queue and no injected render: direct in-process BatchRenderer path.
var http = new HttpClient();
try
{
    ...
}
finally
{
    http.Dispose();
}
```

Minimal fix - hoist one shared client to the stage instance or a static:
```csharp
// Option A (static, app-lifetime; safe because TtsGateway never disposes it):
private static readonly HttpClient SharedHttp = new();
// then delete the try/finally and the http.Dispose().
```
Option B (preferred if the caller can pass it): thread `AppServices.Http`
through `EpisodeRunOptions` and use it here, so the whole app keeps exactly
one HttpClient. Either way: do NOT dispose a shared client per run.

### 2. AppHost.TtsStatusChanged not cleared on dispose (finding #10)

File: `src\AudioNovelify.Uno\Services\AppHost.cs`, `DisposeAsync` (line ~124).

Add as the last statement of `DisposeAsync`, after `_cts.Dispose()`:
```csharp
TtsStatusChanged = null; // drop UI subscribers; AppHost is terminal after dispose
```
Bounded today (AppHost is app-lifetime) but required for any test/host that
constructs AppHost repeatedly.

### 3. Image providers leak HttpClients (finding #14)

Files (out of this thread's edit scope; hand to ImageStudio/Infrastructure owner):
- `src\AudioNovelify.ImageStudio\GoogleImageProvider.cs:38`
- `src\AudioNovelify.ImageStudio\ComfyUiImageProvider.cs:70`
- Caller: `src\AudioNovelify.Uno\Services\ImageGenerationService.cs:42-55`
  (`ResolveProvider`), used by `EpisodeRunner.BuildImageStage` per run.

Each provider does `new HttpClient(...)` in its constructor and neither
implements `IDisposable`. Minimal fix, smallest blast radius:
1. Make both providers `sealed class X : IImageProvider, IDisposable` with
   `_http.Dispose()` in `Dispose()` (dispose only the handler when it was
   auto-created, i.e. keep the existing `disposeHandler` semantics).
2. In `ImageGenerationService`, cache the resolved provider per
   configuration snapshot (e.g. a field invalidated when config changes) and
   dispose the previous instance when replacing it; or construct with a
   shared `HttpMessageHandler` owned by `AppServices`.

### 4. ResourceGuard usage (new, no wiring required)

`tests\AudioNovelify.ResourceAudit.Tests\Guard\ResourceGuard.cs` is
dependency-free (xunit + BCL). Any test project can copy the `Guard` folder
or reference this project. Pattern:

```csharp
using var guard = new ResourceGuard { HandleTolerance = 80 };
await guard.AssertNoHandleGrowthAsync(cycles: 60, ct =>
{
    var owner = CreateOwnerUnderTest();
    owner.Dispose();
    return Task.CompletedTask;
});
```
Deterministic complement for owners without an observable disposed flag:
`DisposableTracker.Track(label, instance, probe)` then `VerifyAllDisposed()`.

## Test project

- `tests\AudioNovelify.ResourceAudit.Tests\` (new, not in the solution file -
  add it to `AudioNovelify.sln` if the owning thread wants it in CI; it
  references only Gateway + Infrastructure, both stable). 9/9 tests green.
- `ResourceGuardTests.cs` - self-tests for the guard (catches a deliberate
  leak, passes a clean loop).
- `GatewayResourceLeakTests.cs` - characterization tests pinning current clean
  behavior of SidecarProcess, TtsGateway, VoiceCatalogClient,
  OpenAiCompatibleLlmClient, RenderQueue. These fail on regression.

## Build note

Builds were contended during this audit (five sibling threads); the project
built and tested green in this thread's session - see build.log / test.log
alongside this file.