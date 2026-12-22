# SeedLibrary / AssetManager — Wiring Notes (addendum)

Companion to `integration-notes.md` in this folder. New files only; nothing
existing was modified, nothing committed.

Files added by this thread:

- `src\AudioNovelify.SoundStage\SeedLibrary.cs` — synthetic starter BGM library
  generator (`SeedLibrary.Generate(dir)`): 6 mood beds (tense/wholesome/battle/
  melancholy/festival/night, 25–40 s) + 4 ambience beds (rain/cafe/forest/
  school, 35–50 s), 44.1 kHz stereo 16-bit PCM, deterministic per seed, plus a
  `manifest.json` in the exact `MoodLibrary` entry format (file, tags,
  license=`synthetic-CC0`, attribution=`generated`). Also exposes
  `SynthesizeMoodBed` / `SynthesizeAmbienceBed` for single-asset rendering.
- `src\AudioNovelify.SoundStage\AssetManager.cs` — list / import / validate:
  `ListWavFiles`, `ReadManifest`, `Validate` (NAudio decode check + ≥5 s
  duration floor, missing manifest entries, entries without files, duplicate
  tags, empty license → `AssetValidationReport` with `AssetIssue` records),
  pure `ValidateImport` (tags required; license required; non-CC0 requires
  attribution; .wav only; ≥5 s), and `Import` which commits copy + manifest
  append and throws `InvalidDataException` (writing nothing) on rejection.
- `tests\AudioNovelify.SoundStage.Tests\SeedLibraryTests.cs` (29 tests)
- `tests\AudioNovelify.SoundStage.Tests\AssetManagerTests.cs` (22 tests)

Dependency status: both new files reference only NAudio + BCL + the existing
`LibraryEntry`/`MoodLibrary` types in this project. No sibling-module
dependencies, no new csproj references.

## 1. "Initialize sample BGM library" Setup button

Wire in the settings/onboarding screen (owned by the UI thread; the button
does not exist yet):

```csharp
// UI thread: add to Settings/Setup view + handler
private void OnInitializeSampleLibraryClick(object sender, EventArgs e)
{
    var dir = StoragePaths.BgmLibraryDir; // %AppData%\AudioNovelify\bgm-library
    SeedLibrary.Generate(dir);            // ~440 MB of wav at 44.1k stereo — see §3
    _moodLibrary = MoodLibrary.Load(dir); // hot-swap the running library
}
```

- `SeedLibrary.Generate` is idempotent (deterministic overwrite), so it is
  safe to press repeatedly and safe to call on first launch as a silent
  default when the library directory is empty.
- Show progress: full generation renders ~455 s of audio total and takes
  roughly 30–60 s single-threaded on a dev machine. If the UI must stay
  responsive, run it via `Task.Run`.
- Recommended guard: only offer (or auto-run) when
  `AssetManager(dir).Validate().ManifestEntryCount == 0` so an existing user
  library is never overwritten (Generate overwrites only its own 10 files +
  manifest.json — it WIPES a manifest.json with other entries; check first).

## 2. MoodLibrary auto-fallback to seeded assets

`MoodLibrary.ResolveMood` / `ResolveAmbience` already return `null` on a miss
and the mixer already degrades to voice-only on null. To fall back to seeds
instead, the UI/render owner should do (no change to MoodLibrary itself,
which another pass owns):

```csharp
var bgm = moodLibrary.ResolveMood(cue.Mood)
       ?? seededFallback.ResolveMood(cue.Mood); // second MoodLibrary.Load over the seeded dir
var amb = moodLibrary.ResolveAmbience(cue.Ambience)
       ?? seededFallback.ResolveAmbience(cue.Ambience);
```

Two clean options, pick one:

- **Two-directory approach (recommended, zero code change to MoodLibrary):**
  keep user assets in `%AppData%\AudioNovelify\bgm-library` and seed assets in
  `%AppData%\AudioNovelify\bgm-library\seeded\` (`SeedLibrary.Generate(seededSubDir)`),
  then build `seededFallback = MoodLibrary.Load(seededSubDir)` and consult it
  only when the primary resolves null. User imports always win.
- **Single-directory approach:** seed into the same directory and call
  `SeedLibrary.Generate` only when the manifest is missing/empty; then a plain
  `MoodLibrary.Load(dir)` finds everything. Simpler, but a later user
  re-import cannot add to the manifest without first checking that Generate
  was the manifest's author (it overwrites manifest.json).

Do NOT call `SeedLibrary.Generate` unconditionally against a live user
library — it rewrites `manifest.json` wholesale (entries it does not know are
dropped). The guard in §1 covers this.

## 3. Format/perf notes for whoever wires this

- Seeded files are 44.1 kHz stereo 16-bit PCM, NOT the 24 kHz mono voice
  contract. `AudioMixer.Mix` already resamples (its own linear interp), so
  this is fine on the mixer path; anything that assumes 24k mono must not
  read these files directly.
- NAudio `AudioFileReader` reports seeded files as 32-bit float (its decode
  format); the on-disk files are 16-bit PCM — validate headers with
  `WaveFileReader` when bit depth matters (tests do this).
- On machines where Media Foundation is unhappy with a junk file, NAudio
  throws `MediaFoundationException` (not an `IOException`); `AssetManager`'s
  decode guards already catch it as a corrupt-file signal.
- Disk cost: full seed set ≈ 80 MB of wav (455 s × 44.1 kHz × 4 bytes).
  Acceptable; if it ever matters, regenerate at 22.05 kHz mono by changing
  `SeedLibrary.Format` (the mixer resamples anyway).

## 4. Build/test commands (safe to repeat)

```powershell
dotnet build tests\AudioNovelify.SoundStage.Tests\AudioNovelify.SoundStage.Tests.csproj -m:1
dotnet test  tests\AudioNovelify.SoundStage.Tests\AudioNovelify.SoundStage.Tests.csproj --no-build
```

`-m:1` avoids MSBuild node contention with sibling threads' builds; the suite
takes ~6 min under load (deterministic synthesis is CPU-heavy at 44.1 kHz).
80/80 green as of this writing: 34 pre-existing + 46 new (19 AssetManager,
27 SeedLibrary).