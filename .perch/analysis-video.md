# Visual Export Analysis — AudioNovelify Video / Visual-Novel Slideshow

Date: 2026-12-21 · Branch: master · Status: analysis + design for new project `src\AudioNovelify.VisualExport`

## PART A — Analysis

### 1. Current ffmpeg usage pattern (`src\AudioNovelify.Infrastructure\AudiobookExporter.cs`)

- **Library, not raw CLI:** `ToM4bAsync` uses **FFMpegCore 6.0.0** (`FFMpegArguments.FromFileInput(mergedWav)` + metadata input → `aac` output). No `ProcessStartInfo` argv handling exists in this file. The new subsystem builds **raw argv arrays** instead (own runner), because FFMpegCore's fluent API is awkward for concat-demuxer inputs and drawtext filters, and the brief forbids reusing shared process helpers.
- **Chapter markers:** emitted as a sidecar `;FFMETADATA1` file written next to the output (`Path.ChangeExtension(outputM4b, ".ffmeta")`), one `[CHAPTER]` block per chapter with `TIMEBASE=1/1000`, `START`/`END` in ms (last chapter END = 999999999), `title=...`. Note: `END` of chapter *i* is the *start* of chapter *i+1*, not its true end — acceptable for mp4 chapter playback but sloppy; video export does not need this path.
- **Labels:** `WriteAudacityPackage` emits `labels.txt` in Audacity format `start_s<TAB>end_s<TAB>Speaker: Label` from `(Speaker, StartMs, Label)` tuples, plus `project.lof` file list; all zipped. This is the only "labels" output today.

### 2. Timeline data available (`src\AudioNovelify.Core\Timeline.cs`, `ScriptChunk.cs`, `AudioMerger.cs`)

- `ScriptChunk` record: `Id, Speaker, Text, Emotion, Intensity, Instruct, Status, PauseAfterMs?`. **No image field exists anywhere in the codebase today** — scene images will have to come from a future illustration feature or an external folder; the builder therefore takes plain `(text, imagePath, startMs, durationMs, speaker)` inputs.
- `Timeline.ComputeStarts(chunks, durationsMs, …)` → `IReadOnlyList<int>` start-ms per chunk. Gap logic: explicit `PauseAfterMs` overrides; else 500 ms between speakers / 250 ms same speaker.
- `AudioMerger.CombineWithPauses` writes the merged wav at **24 kHz, 16-bit, mono** using the *same* gap logic, so **A/V sync = feed the merged wav as a single audio input and trust the shared gap math**; scene boundaries derived from `Timeline.ComputeStarts` land exactly on audio sample boundaries.
- `AudioMerger.PredictTotalMs` = last start + last duration (total program length).

### 3. Confirmed ffmpeg CLI strategy (verified against ffmpeg documented behavior)

**Images + durations — concat demuxer is the right v1 tool:**
```
ffmpeg -y -f concat -safe 0 -i list.txt -i merged.wav \
  -vf "scale=1280:720:force_original_aspect_ratio=decrease,pad=1280:720:-1:-1:color=black,format=yuv420p" \
  -r 30 -c:v libx264 -preset medium -crf 23 \
  -c:a aac -b:a 192k -shortest -movflags +faststart out.mp4
```
- `list.txt` lines: `file '<abs path>'` then `duration <seconds>` after each file, and **the first file repeated without duration** (classic concat-demuxer quirk; ffmpeg docs require the last file to be repeated so the final duration takes effect).
- Durations are decimal seconds (`"F3"` format → ms precision, no locale issues since `ToString(CultureInfo.InvariantCulture)`).
- `-shortest` + `-r 30` + `force_original_aspect_ratio` + `pad` handles mixed-resolution images and guarantees the video ends with the audio.
- Alternative considered: per-input `-loop 1 -t <dur>` — rejected for v1: one input stream per scene doesn't scale past ~20 scenes and forces filter_complex re-stitching. Concat demuxer handles hundreds of scenes.
- **Ken Burns `zoompan` — out of scope for v1** (per brief). Hook point for v2: replace `scale,pad` in the `-vf` chain with per-scene `zoompan=z='min(zoom+0.0005,1.15)':d=<frames>` per concat segment via split inputs.

**Text overlay — drawtext, chained after the scale/pad chain:**
```
drawtext=fontfile='<font path>':text='escaped text':fontsize=36:fontcolor=white:
box=1:boxcolor=black@0.55:boxborderw=16:x=(w-text_w)/2:y=h-th-40
```
- Escaping order matters (implemented in `TextBubbleRenderer`): `\` → `\\`, `'` → `'\''` (shell/filter quote), `:` → `\:` (filter option separator), `%` untouched (no expansion in non-textfile mode), `\n` → literal `\n` two-char sequence for a line break inside the filter.
- **Robustness note for integration:** the recommended production path is actually `textfile=` (write each scene's text to a temp `.txt` and point drawtext at it), which avoids all escaping risk and supports real newlines. `TextBubbleRenderer` supports both; the argv builder uses `text=` for testability and documents `textfile=` as the v1.1 upgrade.

**Encoding:** `libx264` + `aac` (`-c:a aac -b:a 192k`) is the correct H.264/AAC MP4 pair for portability; `-movflags +faststart` for streaming.

### 4. Visual-novel layout — documented decision

**Default v1: full-bleed 1280×720 image (letterboxed via scale+pad) with a bottom-centered semi-transparent bubble panel** (`y=h-th-40`, `boxcolor=black@0.55`). Rationale: anime audio-drama episodes almost always use full-bleed art with a subtitle-style panel; the bottom-half split ("image top + solid text panel bottom") is better served later by compositing a real panel PNG once the UI thread ships one (needs a font + box renderer, or a pre-rendered 9-slice asset). **Centered bubble** rejected: covers artwork and fights the audio-drama genre convention. Both remain one-constant changes in `FfmpegCommandBuilder` (`y=` expression + `box=` flags).

### 5. Preview GIF

Two-pass: `fps=<n>,scale=<w>:-1:flags=lanczos,split[a][b];[a]palettegen[p];[b][p]paletteuse` — the documented palette GIF recipe; low fps (8) and small width (640) by default. No audio in GIF (format can't hold AAC).

## PART B — Built (see `src\AudioNovelify.VisualExport` + `tests\AudioNovelify.VisualExport.Tests`)

| Component | Responsibility |
|---|---|
| `SceneTimelineBuilder` | Pure: validate (durations ≥ 1 frame), sort by start, merge consecutive same-image scenes (durations summed, texts joined with `\n`), emit ordered `SceneSegment` plan + `ConcatFilePlan` text. |
| `TextBubbleRenderer` | drawtext-safe escaping (quotes, colons, backslashes, newlines, apostrophes), speaker prefix formatting, builds the `drawtext` filter string. |
| `FfmpegCommandBuilder` | argv **arrays** for slideshow MP4, MP4+overlay, GIF; validates ffmpeg presence (`IFfmpegLocator` injectable); pure, no process launch. |
| `FfmpegRunner` | Own `Process` wrapper (does NOT reuse LlmGateway's RunProcessAsync): timeout via `CancellationTokenSource`, external cancellation, stderr captured ring buffer, non-zero exit → `FfmpegProcessException` with stderr tail. |
| `integration-notes.md` | Wiring points for Result/Studio UI, input sources, BGM-mixer chaining. |

No existing files modified except `AudioNovelify.sln` via `dotnet sln add` (2 new projects). No commits made.