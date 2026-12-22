# Dashboard Service — Integration Notes

BatchDashboardService + BulkQaRunner: a read-only per-project operations view over
the existing stores. Nothing here is wired into the UI yet; this file lists the exact
wiring steps for the follow-up that adds a "Dashboard" nav page.

## What exists (files created by this thread)

| File | What it is |
|---|---|
| `src\AudioNovelify.Uno\Services\BatchDashboardService.cs` | `BatchDashboardService` (snapshot aggregator), `DashboardSnapshot` + `ChunkStatusCounts` / `QaSummary` / `PipelineRunEntry` records, `DashboardMath` (pure math: counts, worst offenders, totals, headline), `BulkQaRunner` (bounded-parallel bulk QA, max 4 concurrent) + `BulkQaReport` / `BulkQaChunkResult` / `QaFlaggedChunk`, `IChunkInspector` seam. |
| `tests\AudioNovelify.Dashboard.Tests\` | New test project (19 tests, all green): pure math tests, bulk-QA tests with real tiny wavs (NAudio `WaveFileWriter` fixtures, same pattern as `Infrastructure.Tests\Qa\QaFixtures.cs`), concurrency-cap probe test, and snapshot tests against a real temp SQLite DB with real `ProjectStore` / `TakeStore` / `QaReportStore` / `CostLedger`. |

The service deliberately takes only **interfaces/constructors of existing types** —
`IDbContextFactory<NovelDbContext>`, `ProjectStore`, `TakeStore`, `CostLedger?` — and
never writes to any store. No existing file was edited.

## Data sources aggregated

- **Chunk status counts**: `ProjectStore.GetScriptRowsAsync(projectId)` → status buckets
  `done` / `error` / `pending` / `generating` / other (exact `ScriptRow.Status` strings
  written by `BatchRenderer`).
- **QA verdicts**: `QaReportStore` (`Infrastructure\Qa`) reading
  `<dataDir>\projects\project_<id>\qa\qa-report.json`. The service takes a
  `ProjectDataDir` setter (`Func<int, string?>`); when unset, the QA section is empty.
- **Takes**: `TakeStore.ListRecentAsync(limit)`. NOTE: `TakeRow` has no project column,
  so the snapshot reports the newest N takes app-wide (default cap 10,000, constructor
  arg `takeScanLimit`). If per-project take counts matter later, the clean fix is a
  project column on `takes` or filtering by chunk-hash set from script rows.
- **Cost**: `CostLedger.ReadAllAsync()` → `CostLedger.AggregateForProject(entries,
  projectId.ToString())`. Ledger `ProjectId` is a string; the app writes it as the
  project id string (`EpisodeCostPreflight` / `EpisodeComponent` call sites). Ledger is
  optional (null → zeroed section).
- **Pipeline runs**: direct read-only EF query on `NovelDbContext.PipelineRuns`
  (newest first), same table `Gateway\PipelineRunner` writes.

## Wiring steps (follow-up PR)

1. **Construct the service** where the app has all dependencies, e.g. in
   `AppServices.Create()` (`src\AudioNovelify.Uno\Services\AppServices.cs`, near the
   `EditorTakeService` construction):

   ```csharp
   var ledger = new CostLedger(Path.Combine(storage.DataDir, "cost-ledger.jsonl"));
   var dashboard = new BatchDashboardService(storage.DbFactory, projects, takes, ledger)
   {
       // Same convention QaReportStore callers use; QA report lives under the
       // per-project dir the app already creates via EnsureProjectDirs.
       ProjectDataDir = id => StoragePaths.ProjectRootDir(projectsDir, id),
   };
   ```

   `CostLedger` is already constructed twice in `EpisodeComponent` with the same
   path convention; reuse the single shared instance if you add a property to
   `AppServices` (that file is owned by another thread — coordinate).

2. **Add the nav entry** in `src\AudioNovelify.Uno\Components\AudioNovelifyApp.cs`:
   - `projectNavItems` array (~line 178): add
     `("Dashboard", "Chart", "dashboard", null),` (pick an icon that exists in
     `StudioUI.NavItemButton`'s icon set).
   - `content` switch (~line 147): add
     `"dashboard" => ProjectScoped("dashboard", () => Component<DashboardComponent>()),`.
   - That file is currently being edited by a sibling thread (Uno Components); land
     this after it merges.

3. **Create `DashboardComponent`** (new file
   `src\AudioNovelify.Uno\Components\DashboardComponent.cs`): render
   `DashboardMath.Headline(snapshot)` plus the worst-offenders list
   (`DashboardMath.WorstQaOffenders(snapshot)`) and pipeline run rows. Build the
   snapshot with `await service.BuildAsync(activeProjectId)` in a `UseEffect` keyed on
   project id + a refresh tick, same pattern as `ResultComponent`.

4. **Bulk QA button** (optional, same component): gather rendered wavs from
   `AppServices.ProjectWavDir(projectId)` (`chunk_&lt;id&gt;.wav`, written by
   `BatchRenderer`), map to `(chunkId, path)` pairs, then:

   ```csharp
   var runner = new BulkQaRunner();
   var report = await runner.RunAsync(projectId, pairs, chunkId => textLookup[chunkId]);
   await BulkQaRunner.WriteReportAsync(report,
       Path.Combine(StoragePaths.ProjectRootDir(projectsDir, projectId), "qa", "bulk-report.json"));
   ```

   Concurrency is capped at 4 internally (`BulkQaRunner.DefaultMaxConcurrency`);
   pass `maxConcurrency` explicitly to override.

5. **Solution file**: add `tests\AudioNovelify.Dashboard.Tests\AudioNovelify.Dashboard.Tests.csproj`
   to `AudioNovelify.sln` (`dotnet sln add`). The project links
   `BatchDashboardService.cs` via `<Compile Include>` (Uno targets `net10.0-desktop`
   and is not referenceable from a plain `net10.0` test project — same pattern as
   `AudioNovelify.UI.Tests`).

## Known limitations / decisions

- Take counts are app-wide (no project column on `takes`), see above.
- The QA section only fills when `ProjectDataDir` is set; unset = empty, never throws.
- `BulkQaRunner` delegates inspection through `IChunkInspector` (default adapts
  `ChunkQaService`) so the concurrency cap is testable with a fake inspector;
  `ChunkQaService.Inspect` itself was NOT modified.
- The service is read-only: no writes to DB, QA report, or ledger. The only file it
  writes is the explicit bulk-report path given by the caller.