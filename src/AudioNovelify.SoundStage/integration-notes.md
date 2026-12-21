# AudioNovelify.SoundStage — Integration Notes

Status: built and tested in isolation. **No existing files were modified.**
Nothing is committed. Both projects were added to `AudioNovelify.sln` via
`dotnet sln add` (src folder + tests folder); no other solution edits.

Built (new files only):

- `src\AudioNovelify.SoundStage\AudioNovelify.SoundStage.csproj` (net10.0, NAudio 3.3.0, ProjectReference → Core)
- `src\AudioNovelify.SoundStage\SceneCue.cs` — `SceneMood` enum, `SfxEvent`, `SceneCue` record + tolerant JSON `Parse`
- `src\AudioNovelify.SoundStage\MoodLibrary.cs` — `LibraryEntry`, manifest loader, mood/ambience/sfx resolution, credits extraction
- `src\AudioNovelify.SoundStage\DuckingEnvelope.cs` — pure interval → gain-curve math (no NAudio)
- `src\AudioNovelify.SoundStage\AudioMixer.cs` — `VoiceTrack`, full mix pipeline, soft limiter, WAV writer
- `src\AudioNovelify.SoundStage\ToneGenerator.cs` — synthetic test/placeholder WAVs
- `src\AudioNovelify.SoundStage\AssemblyInfo.cs` — InternalsVisibleTo tests
- `tests\AudioNovelify.SoundStage.Tests\` — 34 tests, all passing (`dotnet test` on this csproj only)
- `.perch\analysis-bgm.md` — Part A analysis (data model, sourcing, mixing strategy)

---

## 1. Where the pipeline changes: raw concatenation → AudioMixer

Today `AudioNovelify.Infrastructure\AudioMerger.CombineWithPauses` (lines 11-38)
writes chunk wavs back-to-back into a 24 kHz mono wav with silence gaps. It is
called from the render path (find callers via
`grep -r "CombineWithPauses" src\` — expected in Gateway/UI service wiring).

**Wiring step (later, by whoever owns Infrastructure/Gateway):**

Replace the concatenation call with:

```csharp
// old: AudioMerger.CombineWithPauses(wavPaths, chunks, outputPath, ...);
var starts = Timeline.ComputeStarts(chunks, durationsMs);          // already exists
var tracks = chunks
    .Select((c, i) => new VoiceTrack(wavPaths[i], starts[i], cues[i]))  // cues[i] may be null
    .ToList();
new AudioMixer(MoodLibrary.Load(libraryDir)).Mix(tracks, outputPath);
```

`AudioMixer.Mix` already applies the same pause semantics implicitly: gaps
between voice spans become duck-release tails instead of dead silence, which
is the intended sound. If exact old timing must be preserved, pad by passing
`Timeline.ComputeStarts` output unchanged (it does).

**Infrastructure.csproj / Gateway.csproj** will need
`<ProjectReference Include="..\AudioNovelify.SoundStage\AudioNovelify.SoundStage.csproj" />`
added by the thread that owns those files. Note NAudio 3.3.0 is already a
transitive dependency via Infrastructure, so no new package downloads.

**Output format change:** the old merger emits 24 kHz mono; `AudioMixer.Mix`
emits **44.1 kHz stereo 16-bit**. Anything downstream that assumes 24k mono
(e.g. `AudiobookExporter`, ffmpeg post-processing, players) must either accept
the new format or re-normalize. Grep for `24000` literals in Infrastructure/UI
when wiring.

## 2. What ScriptChunk / annotation must gain

`ScriptChunk` itself is **unchanged** (deliberately — sibling threads own it).
Cues ride alongside:

- New type: `AudioNovelify.SoundStage.SceneCue` (Mood, Ambience, Sfx list, MoodIntensity).
- Carry as a parallel `IReadOnlyList<SceneCue?>` indexed by chunk Id, or wrap:
  `record AnnotatedScript(IReadOnlyList<ScriptChunk> Chunks, IReadOnlyList<SceneCue?> Cues)`.

**Gateway changes needed (owned by the Gateway thread):**

- `LlmScriptAnnotator.AnnotateAsync` currently parses `speaker/text/emotion/intensity/instruct`.
  Add per-chunk optional keys `mood`, `ambience`, `moodIntensity`, `sfx[]` and call
  `SceneCue.Parse(el, previousMood, previousAmbience)` (carries forward on
  missing/`"same"`, never throws on garbage — tested).
- Prompt templates in `PromptFiles` need the scene-mood directive block from
  `.perch\analysis-bgm.md` Part A1 (controlled vocabulary, scene boundaries,
  carry-forward, ≤2 sfx per scene).
- Signature change: `AnnotateAsync` returns `(chunks, cues)` or the new
  `AnnotatedScript`. All existing fields keep working; this is additive.

## 3. Library directory configuration

- `MoodLibrary.Load(libraryDir)` reads `<libraryDir>\manifest.json`
  (entries: file, tags, license, attribution, sourceUrl). Missing dir → created;
  missing manifest → empty library (voice only). Non-CC0 entry without
  attribution → `InvalidOperationException` at load (licensing gate).
- Recommended location: `<project storage>\bgm-library\` — i.e. extend
  `AudioNovelify.UI\StoragePaths.cs` with a `BgmLibraryDir` property (owned by
  the UI thread), defaulting to `%AppData%\AudioNovelify\bgm-library`.
- Seed it with `ToneGenerator.WriteSilence` placeholders or real assets per
  `.perch\analysis-bgm.md` Part A2, and generate the app credits screen from
  `MoodLibrary.DistinctAttributions()`.

## 4. Known deviations / follow-ups

- **WaveFormatConversionStream not used in the final path.** This machine's ACM
  rejects 24k↔44.1k conversion (`AcmNotPossible` at `acmStreamOpen`), so the
  mixer uses manual decode → downmix → linear-interp resample instead
  (deterministic, tested, no ACM dependency). If higher-quality sinc resampling
  is ever wanted, swap `LinearResample` in `AudioMixer.ReadNormalizedMono`; the
  voice contract (24 kHz mono 16-bit on disk) is unchanged.
- `ReadAllFloats` handles 32-bit IEEE float (NAudio 3.x decodes to float) plus
  16/8-bit PCM; other depths throw a clear message caught as "skip file".
- Envelope/mix constants live as `public const` on `AudioMixer`
  (BedGainDb −6, DuckFloorDb −18, AmbienceGainDb −20, Attack 0.15 s,
  Release 0.6 s, Crossfade 1500 ms) — tune there or promote to config later.
- Ambience runs currently end at the next ambience change or timeline end with
  equal-power fades; per-scene ducking applies to the BGM bed only (ambience is
  not ducked — deliberate, it sits at −20 dB).

## 5. Build/test commands used (and safe to repeat)

```powershell
dotnet build  src\AudioNovelify.SoundStage\AudioNovelify.SoundStage.csproj
dotnet test   tests\AudioNovelify.SoundStage.Tests\AudioNovelify.SoundStage.Tests.csproj
```

Never build the whole solution while sibling threads have in-flight edits.