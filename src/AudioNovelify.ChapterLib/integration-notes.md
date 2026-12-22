# AudioNovelify.ChapterLib — integration notes

New standalone chapter-library project (no edits to any existing file were needed
or made). Depends only on `AudioNovelify.Core` (for `LoudnessTarget` /
`LoudnessNormalizer`). Nothing here references Gateway, Infrastructure, Uno or
the data layer, so it cannot conflict with sibling work.

## What ships

| File | Role |
| --- | --- |
| `ChapterMarker.cs` | Pure data: `Title`, `StartMs`, optional `Subtitle` / `ChapterImagePath`, positional `Index`. Untitled markers render "Chapter N" from their position. `With(index)` re-positions after sorting. |
| `IChapterTitleGenerator.cs` | Seam for LLM chapter titles. `DefaultChapterTitleGenerator` returns "Chapter N"; wire an LLM-backed implementation later without touching the extractor. |
| `ChapterExtractor.cs` | Groups `ScriptRowInput` rows by `ChapterIndex` (the M0 `ScriptRow.ChapterIndex`), one marker per present chapter (gaps and non-zero base OK), anchor = earliest positive `StartMs` else first row, output sorted by start (ties by chapter index), titles via the generator seam. |
| `FfmpegMetadataWriter.cs` | Pure FFMETADATA1 sidecar builder: `AudiobookMetadata` tags (title/artist/album/date/genre/comment) + `[CHAPTER]` blocks, END = next start, last END clamped to total duration, newline-injection stripped. Same convention as `Infrastructure.AudiobookExporter` but standalone. |
| `M4bBuilder.cs` | Orchestrates one export: writes the sidecar next to the output (deleted in `finally`), builds the ffmpeg argv, runs it through `IFfmpegRunner`. Pinned AAC 64 kbps / 44.1 kHz / stereo. Optional linear-safe `loudnorm` to `LoudnessTarget.Audiobook` when a measurement is supplied. Chapter images embedded as attached pictures (`-disposition:N attached_pic`). Returns `M4bBuildResult` (Success / Skip / Fail) — missing ffmpeg is a **graceful skip**, never an exception. |
| `IFfmpegRunner.cs` | Process seam: `LocalFfmpegRunner` (argv arrays, no shell, timeout default 30 min, bounded stderr tail, unstartable exe → exit −1 result) and `FakeFfmpegRunner` for tests. Deliberately NOT LlmGateway. |
| `CueSheetWriter.cs` | Pure .cue emitter: one TRACK per chapter, INDEX 00/01, MM:SS:FF at 75 fps (floor, never round-up), CRLF, quoted titles escaped. |
| `ChapterImageStore.cs` | Resolves a picture per chapter: explicit `ChapterImagePath` if the file exists, else `chapter{N}.png|jpg|jpeg|webp` (N = 1-based index) in an optional image folder. |

## Wiring steps (all additive; do them when you are ready)

### 1. ResultComponent M4B export (the main payoff)

`src\AudioNovelify.Uno\Components\ResultComponent.cs`, currently around line 289:

```csharp
// today:
var chapters = pairs.Select(p => ($"Chunk {p.Row.Id}", TimeSpan.Zero)).ToList();
await AudiobookExporter.ToM4bAsync(mergedWav, chapters, outPath);
```

Replace with (requires adding a ProjectReference
`src\AudioNovelify.ChapterLib\AudioNovelify.ChapterLib.csproj` to
`AudioNovelify.Uno.csproj` — or route through Infrastructure if Uno must not
reference ChapterLib directly):

```csharp
// rows: project your annotated ScriptRows into the extractor input
var rowInputs = rows.Select(r => new ScriptRowInput(r.ChapterIndex, r.Text, startMsOf(r.Id)))
                    .ToList();
var markers = await new ChapterExtractor().ExtractAsync(rowInputs);

var images = new ChapterImageStore(imageFolder).ResolveImages(markers)
    .Select((p, i) => p is null ? null : new ChapterImage(i, p))
    .Where(x => x is not null).Cast<ChapterImage>().ToList();

var builder = new M4bBuilder(new LocalFfmpegRunner());
var result = await builder.BuildAsync(
    "ffmpeg",                       // or the configured ffmpeg path
    mergedWav,
    outPath,
    new AudiobookMetadata(Title: projectName, Artist: narratorName, Album: projectName,
                          Date: year, Genre: "Audiobook"),
    markers,
    totalDurationMs: mergedDurationMs,
    loudness: measuredOrNull,       // from Infrastructure Qa loudness measurement, optional
    images: images);

if (result.Skipped) { /* surface result.Reason; e.g. "ffmpeg not installed" */ }
```

Notes:
- `startMsOf` comes from whatever timing the merged timeline already has
  (chunk boundaries / pause timings); the extractor tolerates null starts.
- The optional loudness measurement is the natural place to reuse
  `Infrastructure\Qa\LoudnessNormalizer` output — pass a `LoudnessMeasurement`
  and the builder adds the two-pass-equivalent linear filter itself.
- Missing ffmpeg degrades to `Skipped`, so the M4B button should show the
  reason instead of throwing.

### 2. Cue sheet export (optional)

Anywhere a .cue is wanted (Audacity/CD workflow):

```csharp
File.WriteAllText(outCue, CueSheetWriter.Build(Path.GetFileName(mergedWav), markers));
```

### 3. LLM chapter titles (optional)

Implement `IChapterTitleGenerator.GenerateTitleAsync(chapterIndex, firstRowText)`
in Gateway (it owns the LLM plumbing) and pass the instance to
`new ChapterExtractor(titles)`. Returning null/whitespace falls back to
"Chapter N". Keep ChapterLib free of any Gateway reference — the seam is an
interface in ChapterLib.

### 4. Chapter images

Point `ChapterImageStore` at the ImageStudio output folder
(`chapter1.png`, `chapter2.jpg`, … per 1-based chapter), or set
`ChapterMarker.ChapterImagePath` per chapter when the UI lets the user pick a
scene image. The builder embeds them as M4B attached pictures automatically.

## Test coverage (39 tests, all green)

- Extractor: grouping, null-index rows ignored, gaps/non-zero base, null/negative
  starts, anchor selection, custom generator + fallbacks, empty/null input.
- FFMETADATA: full content snapshot, sorting + END clamping, blank tags omitted,
  newline-injection stripped, invalid-input guards.
- Cue sheet: MM:SS:FF math (floor semantics), track/index output snapshot,
  10+ track numbering, quote/newline escaping, empty-input guards.
- M4bBuilder: pinned argv (AAC/64k/44100/stereo, sidecar mapping), loudnorm
  filter string, image disposition argv, sidecar write+delete lifecycle,
  graceful skip on unstartable ffmpeg and on thrown FileNotFound, fail on
  non-zero exit with stderr tail, empty-chapter fail, vanished-image skip.
- LocalFfmpegRunner: missing exe → exit −1 result, timeout kill, argv guards.
- ChapterImageStore: explicit path, missing file, folder lookup with extension
  preference, null folder.

## Solution registration

Both projects were added to `AudioNovelify.sln` (src + tests solution folders,
GUIDs `{7C4A1111-...-0001}` / `{7C4A1111-...-0002}`). Note: `dotnet sln add`
silently no-op'd on this machine during the concurrent sibling builds, so the
sln entries were written directly; `dotnet sln list` confirms both are present.