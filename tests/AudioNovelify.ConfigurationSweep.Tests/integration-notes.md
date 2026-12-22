# Configuration Sweep — integration notes

Thread scope: security/correctness sweep of `src\AudioNovelify.UI\ConfigurationStore.cs`
and `src\AudioNovelify.Uno\Services\AppServices.cs`, plus new tests in
`tests\AudioNovelify.ConfigurationSweep.Tests`. Nothing committed.

## Files created / modified

### Created
- `tests\AudioNovelify.ConfigurationSweep.Tests\AudioNovelify.ConfigurationSweep.Tests.csproj`
  - New isolated test project (net10.0), references only `AudioNovelify.UI`.
- `tests\AudioNovelify.ConfigurationSweep.Tests\ConfigurationSweepTests.cs`
  - 14 tests: DPAPI round-trips (TtsApiKey, LlmApiKey, ImageGoogleApiKey),
    no double-protect on repeated save, legacy-plaintext migration for all three
    secrets, `ReadSecret`/`UnprotectSecret` semantics, corrupt-file backup
    (created, refreshed to newest corrupt content, never holds stale good
    content, save-after-corrupt keeps it), unknown/extra JSON field preservation
    across repeated saves, HttpClient timeout contract check.

### Modified (minimal diffs)
- `src\AudioNovelify.UI\ConfigurationStore.cs`
  1. **Unknown-field preservation (new behavior).** `ConfigurationSnapshot` now
     has `[JsonExtensionData] Dictionary<string, JsonElement>? Extra`, and
     `SaveAsync` calls `CarryForwardExtraFields(snapshot)` before serializing:
     any top-level JSON property the store does not recognize is merged back
     into the saved file instead of being silently dropped. Best-effort: an
     unparseable previous file never blocks the save.
  2. **`ConfigPath` property** exposing the resolved config file path (needed
     by the AppServices merge helper and generally testable).
- `src\AudioNovelify.UI\AudioNovelify.UI.csproj`
  - Added `<InternalsVisibleTo Include="AudioNovelify.ConfigurationSweep.Tests" />`
    so the sweep tests can exercise the internal `ReadSecret`/`UnprotectSecret`
    (same pattern as AnnotationStudio/Gateway/ImageStudio csproj files).
- `src\AudioNovelify.Uno\Services\AppServices.cs`
  1. **Explicit HttpClient timeout.** `new HttpClient()` in `Create()` replaced
     with `CreateSharedHttpClient()` (internal static) which sets
     `Timeout = AppServices.HttpTimeout` (30 s). Before this, the shared client
     (used by TtsGateway, LlmGateway, LoraGateway) fell back to the ~100 s
     framework default.
  2. **Dispose hardening.** `DisposeAsync` now guards each teardown step
     (Host, Takes, Http) individually so one failure cannot strand the rest;
     `SqliteConnection.ClearAllPools()` still runs last.
  3. **`SaveConfigAsync()`** (new public method): saves via the store, then
     merges any unknown top-level JSON fields from the prior file back in, so
     sibling-owned fields survive an app-level save. Defense-in-depth on top
     of the store-level fix.
  4. Added `using System.Text.Json;`.

## Findings -> fixes summary

| # | Finding | Severity | Fix |
|---|---------|----------|-----|
| 1 | DPAPI round-trip already covered TtsApiKey, LlmApiKey, ImageGoogleApiKey | none | verified; tests extended |
| 2 | Legacy plaintext migration works and re-protects on next save | none | verified; tests extended |
| 3 | Corrupt-file backup: `File.Copy(overwrite: true)` rewrites `.bak` on every failed load. Newest corrupt content wins; a *good* backup is only ever overwritten after another corrupt load, which is the correct recovery semantic | low | verified with explicit non-clobber tests |
| 4 | **Unknown/extra JSON fields were silently dropped on save** — any sibling or future field not in `ConfigurationSnapshot` vanished after the first `SaveAsync` | **high** | `[JsonExtensionData]` carry-forward in ConfigurationStore + `SaveConfigAsync` merge in AppServices |
| 5 | **Shared HttpClient had no explicit timeout** — 100 s default applied to every TTS/LLM/sidecar probe | **medium** | `CreateSharedHttpClient()` with 30 s timeout |
| 6 | `DisposeAsync` had no exception isolation — a Host or Takes dispose failure skipped `Http.Dispose()` and pool clearing | medium | per-step guards |
| 7 | Sidecar URL: read from config with `http://127.0.0.1:4200` fallback — not hardcoded. Image provider settings: read from `ConfigurationStore` in `ImageGenerationService.ResolveProvider()` — not hardcoded | none | verified |

## Wiring follow-ups (for the owning threads — do NOT in this thread)

1. **Call `AppServices.SaveConfigAsync()` instead of `Config.SaveAsync()`**
   anywhere in the Uno app that persists configuration from UI screens
   (Setup screen save buttons, etc.). The plain `Config.SaveAsync()` is still
   correct on its own for a `ConfigurationStore` instance that loaded the file
   (it now carries unknown fields forward itself), so this is belt-and-braces;
   `SaveConfigAsync` only matters if the store instance and the file can
   diverge.
2. **Uno-side timeout test** (the Uno project targets net10.0-desktop and is
   not referenceable from plain net10.0 test projects): whoever next edits
   `tests\AudioNovelify.UI.Tests` or a Uno-targeted test project should add:
   ```csharp
   [Fact]
   public void SharedHttpClient_HasExplicitTimeout()
   {
       using var http = AudioNovelify.Uno.Services.AppServices.CreateSharedHttpClient();
       Assert.Equal(TimeSpan.FromSeconds(30), http.Timeout);
   }
   ```
   `CreateSharedHttpClient` is `internal static`; the reflection pattern used
   in `ConfigurationSweepTests.SharedHttpClient_Contract_UsesExplicitTimeout`
   reads `HttpClient.Timeout` via `typeof(HttpClient).GetProperty("Timeout")`.
   If the 30 s value should differ per environment, change
   `AppServices.HttpTimeout` only; the contract test mirrors it by value.
3. **If new secret fields are added to ConfigurationStore** (e.g. more API
   keys): follow the existing pattern — plaintext property, `ReadSecret` in
   `Load`, `ProtectSecret` (guarded by `string.IsNullOrEmpty`) in `SaveAsync`,
   plus a DPAPI round-trip test and a legacy-migration test in the sweep
   project. Unknown non-secret fields are now preserved automatically.
4. **AppHost/AppServices are shared singletons** — no changes needed in
   sibling threads for these fixes to take effect; they are additive.

## Test results

- `dotnet test tests\AudioNovelify.ConfigurationSweep.Tests` — see final report.
- Build note: this project's dependency chain pulls in
  `AudioNovelify.AnnotationStudio`, `AudioNovelify.Gateway`, etc., which were
  mid-edit by sibling threads during the sweep (RowDeduper.cs,
  LlmScriptTranslator.cs compile errors). Those errors are NOT from this
  thread's changes and resolve as siblings finish. The sweep test project
  itself compiled and ran 14/14 green once the sibling errors cleared.