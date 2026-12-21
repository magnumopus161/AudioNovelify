# Integration Notes — Visual Export (MP4 slideshow / visual-novel video)

Built: `src\AudioNovelify.VisualExport` + `tests\AudioNovelify.VisualExport.Tests` (36 tests, all passing).
Nothing in the 5 protected projects was edited. Only `AudioNovelify.sln` was touched (via `dotnet sln add`, 2 new project entries). **Nothing committed.**

## What exists now (verified)

| Piece | Where | Signature |
|---|---|---|
| Chunk timeline starts (ms) | `src\AudioNovelify.Core\Timeline.cs` | `Timeline.ComputeStarts(IReadOnlyList<ScriptChunk>, IReadOnlyList<int> durationsMs) → IReadOnlyList<int>` |
| Merged narration wav | `src\AudioNovelify.Infrastructure\AudioMerger.cs` | `AudioMerger.CombineWithPauses(List<string> wavPaths, List<ScriptChunk> chunks, string outputWavPath)` → 24 kHz 16-bit mono wav |
| Total program length | same file | `AudioMerger.PredictTotalMs(chunks, durationsMs) → int` |
| M4B export (existing pattern) | `src\AudioNovelify.Infrastructure\AudiobookExporter.cs` | `AudiobookExporter.ToM4bAsync(mergedWav, chapters, outputM4b)` |
| Studio Result screen | `src\AudioNovelify.Uno\Components\ResultComponent.cs` | `MergeAsync`, `ExportM4bAsync`, `ExportAudacityAsync` buttons in `HStack` (~line 134-137) |
| Exports dir | Uno services | `services.ProjectExportsDir(project.Id)`; merged wav = `{exportsDir}\{safeName}.wav` |

**Important:** per-chunk durations are NOT stored. `ResultComponent.MergeAsync` rebuilds `ScriptChunk`s from rendered rows and passes wav *paths*; durations are implicit in the per-chunk wav files (`WaveFileReader` length). The visual export needs durations, so the wiring step must read them (one `WaveFileReader.Length / 48` ms per chunk, 24 kHz × 2 bytes/sample).

**Scene images do not exist in the codebase yet** — no `illustration`/`image`/`scene` field on `ScriptChunk` or the DB (grep confirmed). The first integration therefore needs either (a) a folder-convention fallback (e.g. `{exportsDir}\scenes\{chunkId}.png`, falling back to a single placeholder image when missing) or (b) a new column on the rendered-row entity owned by whoever owns the illustration feature. Option (a) requires zero schema changes.

## New API surface (this project)

```csharp
// Pure planning
SceneTimelineBuilder.Build(IEnumerable<SceneInput>) → IReadOnlyList<SceneSegment>
    // validates (duration ≥ 34ms = 1 frame @30fps), sorts by StartMs, merges contiguous same-image scenes
SceneTimelineBuilder.BuildConcatFileContent(IReadOnlyList<SceneSegment>) → string
SceneTimelineBuilder.TotalDurationMs(IReadOnlyList<SceneSegment>) → int

// Pure argv building (no process launch)
FfmpegCommandBuilder.BuildSlideshowCommand(segments, mergedAudioWav, concatListPath, VideoExportOptions, IFfmpegLocator?) → string[]
VideoExportOptions(OutputPath, Format=Mp4|PreviewGif, Width=1280, Height=720, Fps=30, Crf, Preset, BubbleFontPath, …)
TextBubbleRenderer.BuildDrawTextFilter(fontPath, speaker, text) / EscapeForDrawText(text)

// Execution (own runner; LlmGateway.RunProcessAsync untouched)
new FfmpegRunner().RunAsync(IReadOnlyList<string> argv, TimeSpan? timeout, CancellationToken) → FfmpegRunResult
    // throws FfmpegProcessException (exit code + stderr tail), FfmpegTimeoutException, OperationCanceledException

// Facade: plan → write concat sidecar → build argv → run
new VideoExportService(runner, locator).ExportAsync(new VideoExportRequest(scenes, mergedWav, outputPath)) → VideoExportResult
```

## Wiring steps for the Studio UI (later, by whoever owns ResultComponent)

1. **Project reference:** add `<ProjectReference>` to `AudioNovelify.VisualExport.csproj` in `src\AudioNovelify.Uno\AudioNovelify.Uno.csproj`. (Not done now: editing the Uno csproj is off-limits this thread.)
2. **New button "Export Video"** in `ResultComponent.cs`, cloned from `ExportM4bAsync` (~line 89): same guard (`mergedWav` must exist → "Run Merge All first"), then build scene inputs:
   ```csharp
   var starts = Timeline.ComputeStarts(chunks, durationsMs);
   var scenes = pairs.Select((p, i) => new SceneInput(
       Text: p.Row.Text,
       ImagePath: SceneImageFor(p.Row.Id),          // folder convention or illustration feature
       StartMs: starts[i],
       DurationMs: durationsMs[i],
       Speaker: p.Row.Speaker)).ToList();
   var result = await new VideoExportService(new FfmpegRunner())
       .ExportAsync(new VideoExportRequest(scenes, mergedWav,
           Path.Combine(exportsDir, $"{safeName}.mp4")));
   ```
3. **Durations helper:** add a small private method in ResultComponent that reads each wav's length in ms (`new WaveFileReader(p.Wav).Length / 48` — 24000 Hz × 16-bit mono = 48 bytes/ms). Alternatively expose it from Infrastructure later; do NOT duplicate gap logic — `Timeline.ComputeStarts` already matches `AudioMerger.CombineWithPauses`'s silence math exactly, so A/V sync is sample-aligned by construction.
4. **Font path:** bubble overlay needs a font. Simplest v1: `BubbleFontPath: null` (no text overlay, pure slideshow) until a font asset ships; then pass e.g. `C:\Windows\Fonts\segoeui.ttf` behind a settings toggle.
5. **Progress/cancel:** `FfmpegRunner.RunAsync` accepts a `CancellationToken` — wire the existing busy/cancel plumbing in `ReactorHelpers.RunBusyAsync` if it exposes one.

## Chaining after the BGM mixer

There is **no BGM mixer in the codebase today** (grep: zero hits for Bgm/Mixer). When one lands, its output wav becomes the `MergedAudioWav` argument to `VideoExportRequest` instead of `AudioMerger.CombineWithPauses`'s output. Nothing in VisualExport cares which wav it gets — it trusts the wav's length and the scene starts derived from the same `Timeline.ComputeStarts` math. Requirement for the mixer author: keep scene starts derivable from `Timeline.ComputeStarts` (i.e. BGM must be a bed over the whole program, not a per-chunk insert that shifts boundaries). If the mixer changes boundaries, `SceneTimelineBuilder` output goes out of sync silently — that's the one invariant to preserve.

## Known v1 limits / later work

- **Ken Burns / zoompan:** out of scope (per brief). Hook: swap the `-vf` chain in `FfmpegCommandBuilder.BuildVideoFilterChain`.
- **drawtext `textfile=` upgrade:** current escaping is tested and safe, but `textfile=` (temp txt per scene) removes escaping risk and gives real multi-line layout. `TextBubbleRenderer` is the single place to change.
- **GIF preview:** built and tested (palette recipe, `-an`), but `BuildGifCommand` ignores BubbleFontPath (GIF preview is silent art only, as intended).
- **Concat-list quoting:** paths are emitted `'…'\''…'`-escaped inside the concat file; Windows paths with apostrophes are rare but handled.
- **Chapters in the MP4:** not emitted. If wanted, reuse the ffmeta metadata pattern from `AudiobookExporter.ToM4bAsync` as a third input.