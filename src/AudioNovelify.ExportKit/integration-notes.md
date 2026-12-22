# AudioNovelify.ExportKit — Integration Notes

Status: built and tested in isolation. **No existing files were modified.** Nothing is
committed. New files only:

- `src\AudioNovelify.ExportKit\` — ExportProfile, ExportQuality, OutputLayout,
  OutputManifest, ExportOrchestrator, IExportTask seam + 4 built-in task stubs
- `tests\AudioNovelify.ExportKit.Tests\` — 32 tests (profile/naming, layout
  resolution + collision, manifest JSON, orchestrator skip/resume/cancel/fail,
  built-in task behavior)

Dependencies: ExportKit references **Core** (LoudnessTarget), **Distribution**
(PublishPackOrchestrator, IExportProfile) and **VisualExport** (VideoExportService) —
all three compile standalone with Core-only dependency graphs, so the references are
safe. **No** reference to SoundStage, Infrastructure, UI, Uno or Gateway.

---

## 1. What ExportKit is

Three pieces, one job: stop ResultComponent/EpisodeRunner from guessing paths.

1. **`ExportProfile`** — name + targets (`ExportTarget` enum: AudioOnly, AudioWithBgm,
   Video, Subtitles, M4b, Podcast) + `ExportQuality` (bitrate, sample rate,
   `LoudnessTarget` from Core) + naming template (`{project}-{yyyyMMdd}-{kind}`
   default; tokens `{project}`, `{yyyyMMdd}`, `{kind}`).
2. **`OutputLayout.ResolveAndCreate(projectDataDir, profile, project)`** — resolves
   every target under `<dataDir>\outputs\{audio|video|subtitles|publish}\`, creates
   the dirs, never overwrites (numeric `-1`, `-2` suffix on collision), writes
   `output-manifest.json` into the outputs root, and returns the manifest with
   `.For(target)` lookups.
3. **`ExportOrchestrator.RunAsync(tasks)`** — runs `IExportTask`s sequentially;
   skips a task whose output already exists and is valid (file exists + size >=
   `MinimumValidBytes`; non-empty dir for pack tasks); stops at first failure;
   cancellation propagates; `TaskEvent` fires per task.

## 2. Wiring steps (by owning thread)

### 2.1 Uno — EpisodeRunner (owned by the "Uno Components" thread)

Today `EpisodeOutputs.For` (EpisodeRunner.cs:25-33) hardcodes
`{exportsDir}\{safe}_mixed.wav`, `{safe}.mp4`, `{safe}.srt`. Replace that guess with
the layout:

```csharp
using AudioNovelify.ExportKit;

var profile = new ExportProfile("episode",
    [ExportTarget.AudioOnly, ExportTarget.Video, ExportTarget.Subtitles])
{ Quality = ExportQuality.Audiobook };

var layout = new OutputLayout();
var resolution = layout.ResolveAndCreate(projectsDir, profile, project.Name);
var mixedWav = resolution.For(ExportTarget.AudioOnly)!.Path;
var mp4      = resolution.For(ExportTarget.Video)!.Path;
var srt      = resolution.For(ExportTarget.Subtitles)!.Path;
```

Then build the task list and hand it to one `ExportOrchestrator`:

```csharp
var tasks = new IExportTask[]
{
    new AudioMergeExportTask(mixedWav, ct => Task.Run(() =>
        mixer.Mix(tracks, mixedWav), ct)),            // SoundStage.AudioMixer seam
    new VideoExportTask(mp4, ffmpegRunner, scenes, mergedWav, locator),
    new SrtExportTask(srt, () => srtText),
};
var run = await new ExportOrchestrator().RunAsync(tasks);
```

Resume falls out for free: a re-run after failure skips whatever already landed.

### 2.2 Uno — ResultComponent (same thread)

`ResultComponent.cs` computes `exportsDir`/`safeName` itself (lines ~129-172).
Swap those four `Path.Combine(exportsDir, ...)` sites for one
`OutputLayout.ResolveAndCreate` call + `.For(target)` lookups. Keep `StoragePaths`
for the *wav* (per-chunk) directory — that is render scratch, not export output.
ExportKit deliberately does **not** own the chunk wav dir.

### 2.3 Podcast pack (Distribution owner / Distribution thread)

`PodcastPackTask` wraps `PublishPackOrchestrator` + `PodcastProfile`:

```csharp
var packDir = resolution.For(ExportTarget.Podcast)!.Path;
var podcastTask = new PodcastPackTask(packDir,
    new PodcastProfile(ffmpegProcessRunner, feedUrl, description, sceneImage),
    sourceAudioPath);   // must have ep.meta.json sidecar written next to it
```

Caveat: `PodcastProfile` names its MP3 `ep{NN}.mp3` from the metadata sidecar, so
the pack folder should be resolved once per episode; the orchestrator's
skip-if-non-empty check then treats a complete pack as done.

### 2.4 M4B (Infrastructure owner)

`M4bExportTask` takes a producer delegate because `Infrastructure.AudiobookExporter`
is EF-coupled and not referenced:

```csharp
var m4b = resolution.For(ExportTarget.M4b)!.Path + ".m4b"; // or a folder, per your packaging
var task = new M4bExportTask(m4b, ct =>
    AudiobookExporter.ToM4bAsync(sourceWav, m4b, metadata, ct));
```

### 2.5 Loudness

`ExportQuality.Loudness` carries the `Core.LoudnessTarget` (Audiobook −18 LUFS,
Podcast −16 LUFS) and is recorded in the manifest. The actual loudnorm two-pass
work stays where it is (Infrastructure.Qa / Distribution.MasteringProfile);
ExportKit only declares intent. When wiring a mastering step, pass
`profile.Quality.Loudness` into `LoudnessNormalizer.BuildFilterString`.

## 3. What ExportKit deliberately does NOT do

- No ffmpeg argv, no NAudio, no EF: producers are injected as delegates or via the
  three referenced public APIs.
- No chunk-wav/render-scratch ownership (`project_N\wav\` stays a UI concern).
- Does not add itself to `AudioNovelify.sln` (avoiding solution-file conflicts with
  sibling threads); whoever lands last runs `dotnet sln add` for both projects.

## 4. Follow-ups for the owning threads

1. Uno thread: adopt `OutputLayout` in EpisodeRunner + ResultComponent (sections 2.1/2.2).
2. Distribution thread: expose the ffmpeg runner the PodcastProfile needs so the
   pack task can be constructed from the episode screen.
3. Anyone: add both csprojs to the solution and run the full test suite once all
   five sibling threads have landed.