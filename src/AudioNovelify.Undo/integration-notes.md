# Editor Undo Layer (M0 UndoJournal activation) - integration notes

Branch: master. Baseline commit: 53343d6. Nothing committed by this thread.

## What was built

NEW project: `src\AudioNovelify.Undo\AudioNovelify.Undo.csproj` (net10.0,
references AudioNovelify.Infrastructure only). Deliberately NOT placed in
`src\AudioNovelify.Uno\Services\` as originally sketched: the Uno assembly
targets `net10.0-desktop` and cannot be referenced by any test project, so a
service living there could never be unit-tested without the "linked file"
workaround. This project is plain net10.0, referenced by the new test project,
and the Uno app can reference it later with zero code changes.

NEW test project: `tests\AudioNovelify.Undo.Tests\` - 14 tests, all green.

### Files

1. `src\AudioNovelify.Undo\UndoJournalStore.cs`
   - Persists script-row edit history into the M0 `undo_journal` table
     (`UndoJournalRow`, OpKind = `"script_row_edit"`).
   - `JournalBeforeEditAsync(rowId, projectId)` - reads the row's CURRENT
     values of the four editable fields (text, emotion, speaker, pauseAfterMs)
     and appends a journal entry. Missing row -> null, no entry.
   - `JournalSnapshotAsync(rowId, projectId, snapshot)` - journals a caller-held
     snapshot without a DB read.
   - `UndoLastEditAsync(projectId)` - pops the newest unapplied entry, re-applies
     its snapshot to the row (all four fields by id), marks the entry
     `IsRestored`, and DELETES every newer entry for the project (linear-undo
     fork semantics).
   - Pruning: after every write, keeps only the newest 200 entries per project
     (`DefaultMaxEntriesPerProject`), deleted in one batched statement.
   - Corrupt payload entries are skipped with a warning (via `WarnSink`, default
     `Trace.TraceWarning`) and deleted, so they can never wedge Undo.
   - All writes go through `SqliteStorageHelper.ExecuteWriteAsync` (transient
     lock/readonly retry), matching TakeStore.

2. `src\AudioNovelify.Undo\UndoRedoService.cs`
   - Ctrl+Z facade: `EditAsync(projectId, rowId, apply)` (journal-then-write),
     `UndoAsync(projectId)`, `RedoAsync(projectId)`, `CanUndoAsync(projectId)`,
     `CanRedo`.
   - `EditAsync` journals the row's DB values BEFORE running the caller's writer,
     so restore values are exact even if UI state drifted. If the row is gone the
     edit is REFUSED (returns false) - the journal can never silently miss an edit.
   - Redo stack is session-scoped (in memory): undo pushes the pre-undo values,
     redo re-applies them, any new edit clears the stack. Redo across app
     restarts is out of scope for M0 (the durable table is the undo history).

3. `src\AudioNovelify.Undo\EditorEditGuard.cs`
   - Tiny wrapper for the edit calls the UI will make: `SetTextAsync`,
     `SetEmotionAsync`, `SetSpeakerAsync`, `SetPauseAfterMsAsync`, and
     `ApplyAsync` (combined multi-field change = ONE journal entry).
   - Pure-ish: constructible from three delegates (readSnapshot / writeSnapshot /
     editAsync) for UI-free unit tests; the convenience constructor takes an
     `UndoRedoService` and routes everything through it.
   - Exactly one journal entry per field change - never per field twice.

## Wiring follow-ups (exact steps; no existing file was edited by this thread)

### Step 1 - add the project reference (Uno app)
`src\AudioNovelify.Uno\AudioNovelify.Uno.csproj`: add
`<ProjectReference Include="..\AudioNovelify.Undo\AudioNovelify.Undo.csproj" />`.
Optionally add both projects to `AudioNovelify.sln` (`dotnet sln add`) when the
solution is next touched by an integration pass.

### Step 2 - construct the service (AppServices)
In `src\AudioNovelify.Uno\Services\AppServices.cs`:
- Add a constructor parameter + property, e.g.
  `public UndoRedoService Undo { get; }`
- In `Create()`, after `storage.DbFactory` exists (next to `var takes = ...`):
  `var undo = new UndoRedoService(storage.DbFactory);`

### Step 3 - route editor edits (EditorComponent)
In `src\AudioNovelify.Uno\Components\EditorComponent.cs` (currently read-only:
it has no row-editing UI yet; wire when the inline editors land):
- Build one guard per render: `var guard = new EditorEditGuard(services.Undo);`
- Replace direct row writes with guard calls, e.g. the text/emotion editors:
  `await guard.SetTextAsync(project.Id, row.Id, newText);`
  instead of writing `row.Text = ...; db.ScriptRows.Update(row)`.
- For multi-field edits (e.g. a dialog that changes speaker + emotion together):
  `await guard.ApplyAsync(project.Id, row.Id, s => s with { Speaker = newSpeaker, Emotion = newEmotion });`
  One undo step restores all fields.
- Refresh the row list after undo/redo so the UI shows restored values:
  `await ReloadAsync();`

### Step 4 - Ctrl+Z / Ctrl+Y shortcuts
- Bind Ctrl+Z (and Edit-menu "Undo") to
  `if (await services.Undo.CanUndoAsync(project.Id)) { await services.Undo.UndoAsync(project.Id); await ReloadAsync(); }`
- Bind Ctrl+Y / Ctrl+Shift+Z to
  `if (services.Undo.CanRedo) { await services.Undo.RedoAsync(project.Id); await ReloadAsync(); }`
- `CanUndoAsync` hits SQLite; for hotkey responsiveness cache the bool in state
  after each edit/undo and refresh it on load.

### Step 5 (optional) - guard against journal growth from non-editor writers
Only the editor path journals. Pipeline writers (`ProjectStore`, `BatchRenderer`
status flips, take pipeline) must NOT go through `EditAsync`, or undo would
fight the pipeline. The snapshot projection only covers the four editable
fields, so accidental journaling of status changes cannot happen anyway.

## Test evidence

`dotnet test tests\AudioNovelify.Undo.Tests\AudioNovelify.Undo.Tests.csproj`:
**14/14 passed** (journal round-trip with exact old values on all four fields,
payload capture, missing-row refusal, linear-history fork, pruning at 200 per
project incl. per-project scoping, corrupt-entry skip with warning, service
edit/undo/redo round-trip, redo-stack clearing on new edit, guard one-entry-per
change, guard combined apply as one entry, guard pure test seam without DB).

`dotnet build src\AudioNovelify.Undo\AudioNovelify.Undo.csproj`: clean,
0 warnings, 0 errors.

Note: the brief asked for the service at `src\AudioNovelify.Uno\Services\
UndoRedoService.cs`. Moving it there later is mechanical (cut the three .cs
files into that folder, keep the same namespaces or update the two using
directives); the reason it ships as its own project is testability - the Uno
project targets net10.0-desktop and no test project can reference it.

## Gotchas found while building (worth knowing for the integration pass)

- `UndoJournalRow` has no FK on ProjectId, so journal entries survive project
  deletion (orphans accumulate silently). Pruning is per-project and does not
  clean orphans. Fine for M0; a cleanup pass could delete entries whose
  ProjectId no longer exists.
- EF `ExecuteDeleteAsync` does NOT flush tracked entity changes, so the restore
  + IsRestored flag + newer-entry deletion must share one `SaveChangesAsync`
  (they do, in `ApplyEntryCoreAsync`).
- `ScriptRow.ProjectId` is a required FK in this schema; tests and any seeding
  code must create the `ProjectRow` first.