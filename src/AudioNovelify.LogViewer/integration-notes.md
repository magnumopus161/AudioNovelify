# AudioNovelify.LogViewer — Integration Notes

Status: standalone library + test project, built and tested green (43/43) on
.NET 10, branch master, baseline 53343d6. Nothing committed. No existing file
was edited.

## What exists

- `src/AudioNovelify.LogViewer/AudioNovelify.LogViewer.csproj` — standalone
  classlib (net10.0), zero project/package references. `InternalsVisibleTo`
  for `AudioNovelify.LogViewer.Tests`.
- `LogEntry.cs` — `LogLevel` (Info < Warn < Error, ascending) + `LogEntry`
  record (file, byte offset, line number, nullable timestamp, level, message).
- `LogLineParser.cs` — tolerant line parser: round-trip (`:O`) timestamps as
  written by `AppHost.LogAsync`/`AppServices.LogError`, bracketed timestamps,
  level tags (ERROR/WARN/INFO/FATAL/CRITICAL/DEBUG/TRACE, bare or bracketed),
  stack-trace and bare-message lines (null timestamp). Never throws.
- `RotatedLogFile.cs` (`LogFileDiscovery`) — finds `startup.log`, `error.log`
  (and extra names) under the data dir plus rotation siblings
  `<name>.log.1..N` and `<name>.log.bak`; ignores unrelated files; orders
  bases by recency and current-above-rotated within a base.
- `LogFilter.cs` — `LogFilter` (MinLevel floor, case-insensitive Contains,
  From inclusive / To exclusive, file allowlist), `LogPage`, `LogTail`.
- `LogReader.cs` — `QueryPageAsync` (newest first, page size 200 default,
  shared byte budget, default cap 5 MB, oversized files read from their tail so
  newest content wins), `TailAsync` (last-N-lines + incremental offset/length
  polling, rotation/shrink detection via offset-past-EOF -> `Truncated`),
  `DiscoverFiles`. Opens files with `FileShare.ReadWrite | FileShare.Delete` so
  the live app can keep appending while the viewer reads. Byte accounting is
  offset-based (split on `\n`), independent of platform newline style.
- `LogDiagnostics.cs` — `Summarize(entries, repeatThreshold=5, windowFrom)`:
  level counts, timestamp range, exception type + count patterns (most common
  first, cap 25), repeated errors (digits/GUIDs/hex normalized so variants with
  different ids collapse; only groups above the threshold are reported), and
  `LastFatal` (latest ERROR-level entry; untimed trailing lines rank newest)
  with captured stack lines.
- `LogViewerService.cs` — Uno-facing facade (`AudioNovelify.LogViewer`
  namespace): `DefaultLogDir` mirrors `StoragePaths` (LocalAppData\
  AudioNovelify), `QueryAsync`, `TailAsync`, `SummarizeAsync` (pages through
  the cap). This is the type the Logs UI should bind to.
- `tests/AudioNovelify.LogViewer.Tests/` — 43 xunit tests: mixed-format
  parsing, discovery/rotation ordering, paging math (200/page, beyond-last-
  page), level/text/time/file filters, tail N + incremental + rotation reset,
  summary counts, exception/repeat/fatal extraction, normalization, 5 MB-style
  cap with newest-content-wins, argument guards.

## Wiring steps (exact)

1. **Project reference** — `src/AudioNovelify.Uno/AudioNovelify.Uno.csproj`:
   add inside the existing `<ItemGroup>` with the other ProjectReferences:
   ```xml
   <ProjectReference Include="..\AudioNovelify.LogViewer\AudioNovelify.LogViewer.csproj" />
   ```
   The library has no dependencies, so this cannot break sibling work.

2. **'Logs' nav item** — `src/AudioNovelify.Uno/Components/AudioNovelifyApp.cs`
   (owned by the Uno Components thread; NOT edited here): add a nav entry
   alongside the existing tabs (Projects/Script/Voices/Editor/Result/...) that
   routes to a new `LogsComponent`. Suggested label: "Logs".

3. **New component** — create
   `src/AudioNovelify.Uno/Components/LogsComponent.razor` (new file, no
   conflicts): inject/construct `new LogViewerService()` (its default ctor
   already points at `LocalAppData\AudioNovelify`, the same dir
   `AppServices.InitializeStorageOrFallback` uses for `startup.log` and
   `error.log`). UI shape:
   - Level dropdown -> `QueryAsync(minLevel: ...)`
   - Search box -> `QueryAsync(contains: ...)`
   - File selector -> `DiscoverFiles()` populated into `QueryAsync(files: [...])`
   - Paging -> `QueryAsync(page: n)`, `LogPage.HasMore` drives "Load more"
   - Optional live-follow toggle -> poll `TailAsync(lines: 200,
     sinceOffset: prev.ByteOffset, fileLength: prev.FileSizeBytes)` every few
     seconds; when `Truncated` is true, reset state and re-tail.
   - Optional diagnostics panel -> `SummarizeAsync()`, render
     `LogSummary.Exceptions`, `.RepeatedErrors`, `.LastFatal`.

4. **DI (optional)** — if the app prefers DI over `new`, register
   `LogViewerService` as singleton in `AppServices.Create` next to the other
   services; no other call sites change.

5. **Solution file (optional)** — `AudioNovelify.sln` does not currently list
   `AudioNovelify.LogViewer`/`AudioNovelify.LogViewer.Tests` (they were added
   after the last `dotnet sln add`). Add when convenient:
   ```
   dotnet sln AudioNovelify.sln add src\AudioNovelify.LogViewer\AudioNovelify.LogViewer.csproj
   dotnet sln AudioNovelify.sln add tests\AudioNovelify.LogViewer.Tests\AudioNovelify.LogViewer.Tests.csproj
   ```
   Both projects build and test standalone without being in the sln.

## Notes for reviewers

- Log line format in the wild is `{DateTimeOffset.UtcNow:O} {message}` (both
  `AppHost.LogAsync` and `AppServices.LogError`); the parser also tolerates
  bracketed/plain timestamps and level-tagged lines for future writers.
- `LogLevel` is ordered ascending (Info=0, Warn=1, Error=2); `MinLevel` is a
  floor. Keep that order if the enum is ever extended (add Debug below Info).
- The 5 MB cap is total bytes read per query, shared across files; rotated
  (older) files are read first so truncation always drops the oldest content.
- Tail byte offsets assume `\n`-terminated appends, which both writers do;
  a final unterminated line is deliberately not emitted until terminated.