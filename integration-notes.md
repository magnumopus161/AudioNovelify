# Integration Notes — Core M1/M2 additions (2026-12-21)

Scope of this thread: NEW files only under `src\AudioNovelify.Core\` and
`tests\AudioNovelify.Core.Tests\`. No existing file was modified, nothing was
committed. Core remains dependency-free and pure.

## Files added

### Core (src\AudioNovelify.Core\)
- `EmotionProsodyMapper.cs` — `RenderProviderKind`, `RenderDirective`,
  `EmotionProsodyPreset`, `ProsodyRequest`, `EmotionProsodyMapper` (static).
  Maps (emotion, intensity, language, optional presets) -> `RenderDirective`
  with per-provider output: ElevenLabs gets Style/Exaggeration/Stability
  (0..1) plus Speed/PitchOffset/Instruct; Generic gets instruct text only.
  Instruct resolution order: `preset[emotion] ?? chunk ?? default` (roadmap
  cross-cutting decision 12). `ComputeSeedHint` produces a deterministic
  positive 31-bit seed from (text, speaker, emotion, intensity).
- `LoudnessTarget.cs` — `LoudnessTarget` record with `Audiobook`
  (-18 LUFS / -2 dBTP / LRA 10) and `Podcast` (-16 / -1.5 / 11) profiles,
  `LoudnessMeasurement` record, `LoudnessNormalizer.BuildFilterArgs` /
  `BuildFilterString` producing ffmpeg `loudnorm=I=..:TP=..:LRA=..:
  measured_I=..:measured_TP=..:measured_LRA=..:linear=true` args. Validation
  only; no audio IO.
- `SrtWriter.cs` — `SrtCue` record; `SrtWriter.Write(cues, includeSpeakerLabels)`
  and `SrtWriter.FromChunks(chunks, durationsMs, includeSpeakerLabels)`
  (uses `Timeline.ComputeStarts` gap rules). CRLF, blank-line separators,
  zero-padded `HH:MM:SS,mmm` with HH > 99 support, empty/whitespace cues
  omitted without consuming cue numbers, speaker label prepended to the first
  line of the cue, `ToUtf8Bytes` (no BOM) for file writes.
- `ChunkSanity.cs` — `ChunkSanityFlag` flags enum (EmptyText, EmptyAudio,
  TooShort, TooLong), `ChunkSanity.Evaluate(text, durationMs)` /
  `IsSane` using a chars-per-second band (5..30 CPS; punctuation and
  whitespace excluded via `CountSpeaks`). Pure math, no audio IO.

### Tests (tests\AudioNovelify.Core.Tests\)
- `EmotionProsodyMapperTests.cs`, `LoudnessTargetTests.cs`,
  `SrtWriterTests.cs`, `ChunkSanityTests.cs`.

## Test result
`dotnet test tests\AudioNovelify.Core.Tests` — **113 passed, 0 failed**
(pre-existing 0 + new 113; baseline before this thread had its own count in
the same project). `dotnet build src\AudioNovelify.Core` — clean, 0 warnings.

## Integration follow-ups (for other threads — none done here)

1. **Gateway / TtsGateway (sibling thread owns it):** when a chunk carries a
   resolved `RenderDirective` with `RenderProviderKind.ElevenLabs`, translate
   `Style`/`Exaggeration`/`Stability` into the ElevenLabs request fields and
   `SeedHint` into `seed`. `Instruct` overrides `ScriptChunk.Instruct`. For
   the local sidecar, pass `Instruct` + `Speed` as the additive `prosody`
   field and `SeedHint` as `take_seed` (per roadmap sidecar contract).
2. **Infrastructure / LoudnessNormalizer (qa-accessibility scope):** measure
   chunk wavs (ffmpeg `loudnorm` print pass or NAudio + BS.1770), build a
   `LoudnessMeasurement`, then call
   `LoudnessNormalizer.BuildFilterString(LoudnessTarget.Audiobook, measured)`
   for the two-pass normalize; write `*.norm.wav` sidecars. Do NOT run
   mastering here; per roadmap §3 decision 3 the main render path uses the
   audiobook profile only.
3. **ChunkInspector QA (Infrastructure):** call `ChunkSanity.Evaluate(text,
   measuredDurationMs)` per rendered chunk; any flag != None goes to the
   QaReviewPanel. Combine with the clipping/silence checks that live in the
   audio layer; ChunkSanity deliberately covers only the duration-vs-text half.
4. **M2 SRT export (VisualExport/Distribution owners):**
   `SrtWriter.FromChunks(chunks, durationsMs, includeSpeakerLabels)` returns
   the string; `SrtWriter.ToUtf8Bytes` is BOM-free for file writes. The mux
   hook (`-i sub.srt` / `-vf ass`) belongs to the VisualExport owner per
   roadmap §5.4 step 4.
5. **Seed determinism:** `EmotionProsodyMapper.ComputeSeedHint` is stable for
   identical inputs; persist it with takes (content-hash keying, roadmap §3
   decision 5) so re-renders of unchanged content reproduce.

## Notes / assumptions
- Speed is now interpolated toward 1.0 as intensity -> 0 (`1 + (rate-1)*i`),
  so zero intensity means no rate change, never a zero rate.
- Intensity is clamped to [0,1]; NaN/inf degrades to 0. Speed clamps to
  [0.5, 2.0] (provider-safe band).
- Unknown emotions degrade to the neutral profile but never throw.
- `ProsodyRequest.Language` appends "Speak <lang>. Do not translate." to
  generic instruct text for non-English; ElevenLabs relies on `language_code`
  routing instead (gateway's job).
- Whole-solution build was intentionally not run: three sibling threads are
  editing Gateway/Infrastructure/Uno concurrently.