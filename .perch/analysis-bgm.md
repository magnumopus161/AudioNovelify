# AudioNovelify — Background Audio Subsystem Analysis

Date: 2026-12-21. Companion build: `src\AudioNovelify.SoundStage\` +
`tests\AudioNovelify.SoundStage.Tests\`. Integration wiring plan:
`src\AudioNovelify.SoundStage\integration-notes.md`.

---

## Part A1 — Data model: SceneCue per script chunk

### Existing shape

`ScriptChunk` (Core) is a flat record: `Id, Speaker, Text, Emotion, Intensity,
Instruct, Status, PauseAfterMs`. `Timeline.ComputeStarts` already derives exact
start-ms per chunk from TTS durations + pause rules (500ms speaker change /
250ms same speaker / explicit `PauseAfterMs`). That start-time table is the
backbone the mixer uses for ducking — no new timing source needed.

### Proposed SceneCue

```csharp
public enum SceneMood { None, Tense, Wholesome, Battle, Melancholy, Festival, Night, Mystery, Romance, Comedic }

public sealed record SfxEvent(string AssetKey, int OffsetMs, double GainDb = 0.0);

public sealed record SceneCue(
    SceneMood Mood,                 // default None = no BGM for this chunk
    string? Ambience,               // null = keep previous ambience (or silence)
    IReadOnlyList<SfxEvent> Sfx,    // offsets relative to chunk start
    double MoodIntensity = 0.5);    // optional: scales duck floor / bed level
```

Attachment strategy (zero breakage): keep `ScriptChunk` untouched; carry a
`SceneCue?` alongside chunks (parallel list keyed by chunk Id, or a new
`AnnotatedScript` record). The annotator JSON gains optional keys
`mood`, `ambience`, `sfx` per chunk; anything missing degrades to
`SceneCue.None` (voice-only), never an error. This mirrors how
`LlmScriptAnnotator` already falls back to safe defaults on malformed fields.

### How the LLM annotator should decide moods

The annotator prompt (`PromptFiles` system/user templates) should be extended
with scene-level directives, not per-line emotion (emotion is already a field;
mood is *ambient*, it changes at scene boundaries not sentence boundaries):

1. **Scene segmentation first**: instruct the model to treat consecutive
   chunks in one location/time/action-beat as one scene; mood changes only at
   scene boundaries (new location, time skip, conflict start/resolution). This
   avoids mood thrash every 200ms pause.
2. **Controlled vocabulary**: constrain `mood` to the enum above and `ambience`
   to a fixed list (`rain`, `cafe`, `school`, `forest`, `city`, `crowd`,
   `office`, `beach`, `night_insects`, `none`). Free-text moods are rejected at
   parse time and mapped to `None` (existing fallback pattern).
3. **Derive from the text, not vibes**: give the prompt a decision rule table —
   dialogue-driven conflict/argument → `tense`; choreographed fight/combat →
   `battle`; slice-of-life warmth, meals, friends → `wholesome`; loss,
   confession, rain-after-funeral beats → `melancholy`; matsuri, party, holiday
   → `festival`; quiet interiors after dark, night travel → `night`; clues,
   unknown, suspense → `mystery`; explicit romance beats → `romance`.
4. **Carry-forward default**: `mood` may be `null`, meaning "same as previous
   chunk" — reduces token cost and prevents flicker; `ambience: null` likewise.
5. **Sfx sparingly**: instruct the model to emit at most 1–2 sfx per scene,
   with `offsetMs` approximated as a fraction of estimated speech time
   (chars × ~60ms). Sfx are flavor; the mixer clamps offsets into the chunk.
6. **Validation layer** (deterministic, post-LLM): map strings to enum via
   `Enum.TryParse(ignoreCase)`; unknown → `None`; clamp `OffsetMs` ≥ 0; drop
   unknown asset keys at load time (MoodLibrary reports missing assets, mixer
   skips them).

## Part A2 — Royalty-free audio sourcing

### Landscape (anime-style BGM + ambience)

| Source | What it has | License notes |
|---|---|---|
| **Openverse API** (openverse.org, CC0/CC-BY index) | Ambience heavy (rain, café, forest, crowds); anime BGM thin. Programmatic: `GET /api/2.0/search/?q=rain+ambience&license=cc0-pdl` returns JSON with attribution fields — good fit for a fetcher script. | Per-item: filter `license=cc0-pdl` or `cc-by`; must store `attribution` + `licenseurl` + `foreign_landing_url` per file. |
| **Freesound** | Excellent ambience library (rain, café, school bell, forest). No real anime BGM. | Items are individually CC0 or CC-BY (some CC-BY 3.0/4.0, some non-commercial only — filter "only use sounds that allow commercial use"). Requires account + API token for bulk. Store attribution per file. |
| **Pixabay Music / SFX** | Has "anime-style", "japanese", lofi orchestral BGM; no API, manual download; site license is Pixabay Content License (free commercial, no attribution required, but *not* CC0 — no legal guarantee, no reuse-redistribution). | Keep manual; record source URL per file as belt-and-braces attribution. |
| **Incompetech (Kevin MacLeod)** | Huge BGM catalog incl. Asian/Eastern-flavored instrumental cues. | CC-BY 4.0 (since 2019; older works CC-BY 3.0). Free with attribution "Kevin MacLeod (incompetech.com), Licensed under CC BY 4.0". Attribution must appear in app docs/credits. |
| **DOFGK / Anison-style CC packs, OpenGameArt** | Anime/game-style loops on OpenGameArt (CC0 and CC-BY items, filterable). Quality is game-asset tier, but usable as placeholders. | Per-item; verify CC-BY version. |
| **YouTube Audio Library** | Mood-tagged music, some "cinematic/Japanese" tags. | License is YouTube-specific, download tied to YouTube usage — **avoid** for a standalone app deliverable. |

Reality check: high-quality *anime-style* BGM under a truly free license is the
scarce category. The pragmatic default: ambience from Freesound/Openverse (CC0
preferred), BGM from Incompetech (CC-BY, one attribution line covers dozens of
cues) + OpenGameArt CC0 fills. Commissioned/licensed packs can replace the
manifest entries later without code changes because the manifest carries license
metadata per file.

### Licensing-safe default set (shipped placeholders)

- `mood/none` — (silent)
- `mood/tense` — incompetech "Volatile Reaction" or "Echoes of Time" (CC-BY 4.0)
- `mood/wholesome` — incompetech "Prelude and Action" / "Carefree" (CC-BY 4.0)
- `mood/battle` — incompetech "The Hedonist" / "Rites" (CC-BY 4.0)
- `mood/melancholy` — incompetech "Heartbreaking" (CC-BY 4.0)
- `mood/festival` — incompetech "Android Tango"-adjacent JP-flavored cue or OpenGameArt CC0 matsuri loop
- `mood/night` — incompetech "Cloister of Reflection" (CC-BY 4.0)
- `ambience/rain` — Freesound CC0 rain loop
- `ambience/cafe` — Freesound CC0 café room tone
- `ambience/school` — Freesound CC0 school corridor
- `ambience/forest` — Openverse CC0 forest birds

### Attribution metadata storage

The manifest JSON (implemented in `MoodLibrary`) carries per file:

```json
{ "file": "mood/tense.wav", "tags": ["tense"], "license": "CC-BY-4.0",
  "attribution": "Kevin MacLeod (incompetech.com), CC BY 4.0",
  "sourceUrl": "https://incompetech.com/..." }
```

Rule: any file with `license != CC0` **must** have non-empty `attribution`;
`MoodLibrary.Load` enforces this and refuses to serve the asset without it, so
the UI credits screen can be generated mechanically from the manifest (walk
manifest, group by attribution string, render credits list). Ship a CREDITS
file generated from the same manifest at publish time.

## Part A3 — Mixing strategy with NAudio (3.3.0, already an Infrastructure dep)

Verified against NAudio 3.x API surface (same core APIs as 2.x for these
classes):

- **WAV read**: `AudioFileReader(path)` → `WaveFormat` + `Read(float[] buffer,
  offset, count)` — decodes 16/24/32-bit PCM and IEEE float to float samples
  transparently.
- **Format convert**: `WaveFormatConversionStream(targetFormat, inStream)` —
  handles resample + channel mix + bit-depth in one pass; wrap in
  `BlockAlignReductionStream`. Used for voice→24kHz mono 16-bit.
- **Write**: `WaveFileWriter(path, WaveFormat)` — `Write(byte[], offset,
  count)`; format written once at open. Final mix written as 16-bit PCM.
- **Mixing**: no built-in multiplexer worth using (WaveFloatTo16 providers are
  single-stream); we mix manually into a `float[]` master buffer at the bed
  rate. Plan:
  - Master bed = **44.1kHz stereo float buffer** for the full timeline length
    (`totalMs` from `Timeline.ComputeStarts` + last duration).
  - Voice: each clip resampled to 44.1k mono, added at its start-ms offset at
    unity gain (1.0 → "100%").
  - BGM: ducking envelope from voice-active intervals. Gain = base (≈ −6 dB →
    0.5 linear as the *unducked* bed level) dropping to duck floor (≈ −18 dB
    → ~0.125) while voice is active, with exponential attack (≈150ms down) and
    release (≈600ms up) — sidechain-style envelope computed purely from start
    times, no DSP analysis needed.
  - Mood boundaries: when consecutive chunks share a mood, extend one bed; on
    change, 1–2s equal-power crossfade (implemented as overlapping fades of
    outgoing/incoming loops at the boundary).
  - Ambience: continuous bed at ≈ −20 dB (0.1 linear), crossfaded 2s on
    change, loops if shorter than scene.
  - Sfx: triggered at chunkStart + offsetMs, at their gain, mixed in; clamped.
  - **Soft limiter**: output `x → tanh(k·x)/tanh(k)` style or simple
    `sign(x)·min(|x|, 1)` hard clamp plus tanh knee above 0.9 — keeps
    sum-of-tracks from clipping audibly. Final cast to 16-bit stereo WAV
    (voice intelligibility at 24kHz mono is preserved *in the voice path* by
    the normalization step required for TTS contract; the delivered mix is the
    44.1k bed. See integration notes: pipeline keeps voice wavs on disk at
    24k mono — the mixer normalizes whatever it receives).

Edge cases handled: zero voice spans (BGM plays at full bed level), cues with
no assets (voice only), sfx beyond timeline end (clamped/dropped), empty input
(no output file / 1-second silence — decision: write valid empty WAV), stereo
vs mono voice files (channel-mix-down in conversion), files shorter than their
slot.