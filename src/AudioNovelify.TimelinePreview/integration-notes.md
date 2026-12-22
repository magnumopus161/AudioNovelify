# Integration Notes — Scene Timeline Preview (data layer only)

Built: `src\AudioNovelify.TimelinePreview` + `tests\AudioNovelify.TimelinePreview.Tests` (48 tests, all passing).
**Nothing committed. No existing file edited.** The only shared file this thread touched was `AudioNovelify.sln` (via `dotnet sln add`); a concurrent sibling thread edited it at the same moment, so the solution was reverted to HEAD to avoid clobbering their work. **The two new projects are NOT in the solution yet** — whoever lands last should re-run:

```
dotnet sln AudioNovelify.sln add src\AudioNovelify.TimelinePreview\AudioNovelify.TimelinePreview.csproj tests\AudioNovelify.TimelinePreview.Tests\AudioNovelify.TimelinePreview.Tests.csproj
```

## What exists now (new, pure, unit-tested)

| Type | File | What it does |
|---|---|---|
| `PreviewScene` | `PreviewScene.cs` | Record: `Index, StartMs, DurationMs, Speaker, Mood (SoundStage.SceneMood), HasImage, HasAudio, QaFlags, ChunkIds`, plus `EndMs`. |
| `TimelinePreviewBuilder` | `TimelinePreviewBuilder.cs` | `Build(IEnumerable<TimelinePreviewInput>, Func<string,int>? durationResolver = null) → IReadOnlyList<PreviewScene>`. Sorts rows by Id, measures wavs via NAudio (`AudioFileReader.TotalTime`), falls back to `DurationHintMs` when the wav is missing/unreadable, clamps everything >= 0, positions with `Timeline.ComputeStarts` (so strip == mixer == video export by construction), merges consecutive same-speaker AND same-mood runs (gap stays inside the merged duration), union QA flags across a run. |
| `TimelinePreviewInput` | same file | Input record: `ScriptRow Row, string? WavPath, int? DurationHintMs, string? CueMood, bool HasImage`. Cue mood is a **string** (enum name, case-insensitive; unknown/null → `SceneMood.None`) — deliberately decoupled from `SceneCue` persistence, which doesn't exist yet. |
| `PreviewRenderModel` | `PreviewRenderModel.cs` | Pure px math: `Layout(viewportWidthPx, zoom)` → `PreviewSceneRect[]` (proportional widths, 4 px min clamp, contiguous), `FitZoom`, `GetViewportInfo` (zoom, content width, visible ms window, clamped offsets), `HitTest(x, ...)` → scene index or -1 (exact inverse of Layout). |
| `PreviewSvgExporter` | `PreviewSvgExporter.cs` | `Export(scenes, widthPx = 960) → string` — standalone SVG, one rect per scene, mood-color fill (`MoodColor(mood)`, distinct per enum value), speaker initials (`Initials`, max 2 chars, labels omitted under 24 px), full XML escaping of `<>&"'`, invariant culture. |

QA flag constants: `TimelinePreviewBuilder.FlagMissingAudio / FlagMissingImage / FlagMissingText / FlagZeroDuration`.

## Where the strip should render (do NOT edit now; owner threads own these files)

1. **`src\AudioNovelify.Uno\Components\EditorComponent.cs`** — best home for an editing-phase strip. In `Render()`, after `rows` state loads (`GetScriptRowsAsync`), build inputs from the loaded rows:
   ```csharp
   var wavDir = services.ProjectWavDir(project.Id);
   var inputs = rows.Select(r => new TimelinePreviewInput(
       Row: r,
       WavPath: File.Exists(w = Path.Combine(wavDir, $"chunk_{r.Id:D4}.wav")) ? w : null,
       DurationHintMs: OutputPlan.ComputeDurationsMs(
           [new RenderedClip(r.Id, "", 0, r.Text, r.Speaker)], defaultMs: 1000)[0],
       CueMood: null, // until cues persist; SceneCueStore sidecar is section-level today
       HasImage: new FolderSceneImageProvider(services.SceneImagesDir).ResolveImage(r.Id) is { } p && File.Exists(p)))
       .ToList();
   var scenes = TimelinePreviewBuilder.Build(inputs);
   ```
   Render as a horizontal `StackPanel`/canvas of rects: `new PreviewRenderModel(scenes).Layout(stripWidthPx)` gives each rect's `X/Width`; `HitTest(px)` maps clicks back to `scene.ChunkIds[0]` for jump-to-row.
2. **`src\AudioNovelify.Uno\Components\ResultComponent.cs`** — after a render pass, show the final strip above the mix/export buttons. `LoadOrderedWavsAsync` already returns ordered `(Row, Wav)` pairs; feed the same builder and use `MoodColor(scene.Mood)` for the fill. The exported SVG string (`PreviewSvgExporter.Export`) is a drop-in "Export preview image" sidecar (write to `services.ProjectExportsDir(project.Id)`).
3. **Project reference:** add `<ProjectReference Include="..\AudioNovelify.TimelinePreview\AudioNovelify.TimelinePreview.csproj" />` to `src\AudioNovelify.Uno\AudioNovelify.Uno.csproj`. The library depends only on Core + Infrastructure (ScriptRow) + SoundStage (SceneMood, ToneGenerator in tests) — no UI, no Reactor, safe for Uno.

## Notes for later wiring

- **Cues:** `TimelinePreviewInput.CueMood` is a string on purpose. When per-chunk cues persist (currently `SceneCueStore` saves *section-level* `SceneCueRecord` with no per-chunk alignment), map `SceneCue.Mood.ToString()` in; the builder parses case-insensitively and treats unknown as None.
- **Merged-segment jump:** a merged scene covers several `ChunkIds`; the UI should jump to the first one and could highlight the whole run.
- **Zoom/scroll:** `PreviewRenderModel.Layout(width, zoom: pxPerMs)` + `GetViewportInfo(viewportWidthPx, scrollOffsetMs, zoom)` are the only two calls a scroller/zoom slider needs; hit-test takes the same zoom so px stays consistent.
- **`OutputPlan.ComputeDurationsMs`** (size-based, 48 bytes/ms) is fine as the *hint* for unrendered rows; once a wav exists the builder measures it precisely.
- **Baseline caveat:** at branch time `src\AudioNovelify.SoundStage` contained uncommitted sibling-work files (`AssetManager.cs`, `SeedLibrary.cs`) that fail to compile at HEAD+their-wip. My library does not depend on those files, but a full-solution build will fail until that thread's work lands or is reverted. My test project builds and passes independently (48/48).
