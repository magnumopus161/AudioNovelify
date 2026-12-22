# Audition Grids - integration notes

Branch `master`, baseline 53343d6. No existing files were modified; nothing committed.
All new files, per the sibling-thread rule:

## Files created

| File | Purpose |
|---|---|
| `src/AudioNovelify.Core/AuditionGrid.cs` | `AuditionGrid`, `AuditionCell`, `AuditionReport`, `AuditionReportVoice`, `AuditionGridException`. Pure data + scoring + validation + JSON. |
| `src/AudioNovelify.Infrastructure/Auditions/AuditionGridStore.cs` | `AuditionGridStore` (JSON CRUD per project), `ICharacterVoiceAccessor`, `CharacterVoiceInfo`, `WinnerApplyResult`, `AppliedWinnerInfo`. |
| `tests/AudioNovelify.Auditions.Tests/` | New test project (references Core only): 37 tests - scoring/ties, validation, JSON round-trip, report export. |
| `tests/AudioNovelify.Auditions.Store.Tests/` | New test project (references Infrastructure): 21 tests - store CRUD in temp dirs, winner apply via fake accessor, plus end-to-end winner apply through the real `ProjectStore` on a temp SQLite db. |

Not added to the .sln (sibling threads own solution churn; `dotnet sln add` is a one-liner
when the tree settles).

## Wiring steps (what an integrating thread must do)

### 1. Character voice accessor (the only ProjectStore seam)

`AuditionGridStore.ApplyWinnerAsync` never touches EF directly. It calls
`ICharacterVoiceAccessor`, whose production implementation wraps
`ProjectStore.UpsertCharacterAsync` (src/AudioNovelify.Infrastructure/ProjectStore.cs,
signature: `UpsertCharacterAsync(int projectId, string name, string voice, string aliasOf,
string personaDescription, string sampleText, string referenceWavPath, string notes = "",
CancellationToken ct = default)`).

**Critical:** `UpsertCharacterAsync` overwrites EVERY field. The accessor must do a
read-modify-write: `GetCharactersAsync(projectId)` -> find by name (case-insensitive) ->
call `UpsertCharacterAsync` with the character's existing `AliasOf`,
`PersonaDescription`, `SampleText`, `ReferenceWavPath`, `Notes` and only the new `Voice`.
A working implementation is in
`tests/AudioNovelify.Auditions.Store.Tests/WinnerApplyIntegrationTests.cs`
(`ProjectStoreCharacterAccessor`) - copy it into `AudioNovelify.Uno/Services/` (or
Infrastructure) when wiring the UI.

### 2. Store construction (AppServices)

`AuditionGridStore` takes a root directory. Suggested:
`Path.Combine(StoragePaths.DefaultDataDir("auditions"))` or
`StoragePaths.ProjectRootDir(projectsRoot, projectId) + "\auditions"` - either way the
store lays out `project_{id}/{safeGridId}.audition.json` itself, so pass whatever
directory the app already uses for per-project data roots (VoicePackStore pattern).
Register it in `AppServices` next to `Projects` / take stores.

### 3. UI (VoicesComponent / casting flow)

- Create grid: build `AuditionGrid` (10-20 word `SampleText`, >=1 `AuditionCell` per
  candidate voice with `TakePath` pointing at the rendered take wav), then
  `store.Save(projectId, gridId, grid)`. `Save` validates and throws
  `AuditionGridException` - surface `ex.Message` to the user.
- Rate: `store.Get` -> set cell `Rating` (0-5, null = unrated) -> `Save` again.
- Winner: `store.ApplyWinnerAsync(projectId, gridId, accessor)`. Returns
  `WinnerApplyResult` with `Applied`, `VoiceId`, `PreviousVoice`, `Reason` on failure
  (missing character / no character name / no cells). Never throws for those cases;
  only null accessor / missing grid throw.
- Export for sharing: `store.ExportReportAsync(projectId, gridId, outputPath)` writes
  the JSON report (voices, ratings, notes, winner, average, sample text).

### 4. Take integration (optional, existing TakeStore)

`AuditionCell.TakePath` is just a path hint - no TakeStore dependency. If cells should
carry take provenance, the caller resolves the wav from
`TakeStore.GetTakesForHashAsync(chunkHash)` / `TakeKeyBuilder.Build(...)` (Infrastructure/Takes)
when populating cells; the store itself stays path-agnostic.

### 5. .sln registration

```
dotnet sln add tests\AudioNovelify.Auditions.Tests\AudioNovelify.Auditions.Tests.csproj
dotnet sln add tests\AudioNovelify.Auditions.Store.Tests\AudioNovelify.Auditions.Store.Tests.csproj
```

## Test results (2026-12-22)

- `AudioNovelify.Auditions.Tests`: **37/37 passed**
- `AudioNovelify.Auditions.Store.Tests`: **21/21 passed** (includes 2 end-to-end tests
  against real `ProjectStore` + `NovelDbInitializer` on temp SQLite)

## Behavior contract summary

- Winner = highest rating; null ratings never beat rated ones; rating ties -> most recent
  `SavedAtUtc`; identical timestamps -> ordinal-smallest voice id (deterministic).
- Validation: name required; sample text 10-20 words and <=500 chars; >=1 cell; voice ids
  non-empty and unique case-insensitively; ratings 0-5 or null; version 1..CurrentVersion.
- `FromJson` is strict: unknown JSON members rejected (`UnmappedMemberHandling.Disallow`),
  known-bad shapes throw `AuditionGridException`, never raw `JsonException`.
- Corrupt grid files surface as `AuditionGridException` on `Get`/`List` (visible, never
  silently skipped).
- Applied winners leave an auditable sidecar (`{gridId}.winner.json`) readable via
  `GetAppliedWinner`, without polluting the grid's pure data shape.