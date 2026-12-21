# Brainstorm: Automated Quality Control & Accessibility for Generated Episodes

*Brainstorm thread output — 2026-12-21. No existing files were modified.*

---

## 1. Goal and target user story

**Goal.** After a novel chapter is annotated and TTS-rendered into `ScriptChunk` WAVs, the pipeline
should automatically verify the audio it produced and then make the result consumable in more ways:
consistent loudness, no silent/broken takes, no truncations, and shipped-with-every-episode
accessibility artifacts (subtitles, speed control, sleep timer).

**Target user story.**

> *As a light-novel listener*, I queue a chapter overnight, and in the morning the episode is
> done: every speaker at the same volume, no dead-air takes, no half-rendered sentences, an SRT I
> can follow along with, and a sleep timer that stops the app at my chapter boundary. If something
> is wrong, I'm told *which chunk* is wrong and can re-render just that chunk — not the whole book.

**Why this matters now (grounded in the current code):**

- `BatchRenderer.RenderPendingAsync` (src/AudioNovelify.Gateway/BatchRenderer.cs) renders chunks in
  parallel with `maxWorkers=4` and marks status `done`/`error`. There is **no verification** — a
  200 ms wav, a clipped take, or a truncated render all count as `done`.
- `Timeline.ComputeStarts` (src/AudioNovelify.Core/Timeline.cs) needs per-chunk durations, so
  duration data already exists; it's just not compared against anything.
- `LlmScriptReviewer` proves the pattern: LLM pass over chunks with JSON-in/JSON-out. A pronunciation
  review pass fits the same shape.
- There is currently **no playback and no subtitle/SRT code anywhere in the solution** (grep-verified).
  The exporter chain (`AudiobookExporter.ToM4bAsync`, chaptered AAC via ffmpeg) ships audio but no
  timed text.
- The project already shells out to ffmpeg successfully (`VisualExport/FfmpegRunner.cs`,
  `Infrastructure` uses FFMpegCore + NAudio 3.3.0), so DSP work has a proven execution path.

---

## 2. Feature proposals, ranked by value/effort

Ranked: **value per unit of effort, descending.** Effort is for one experienced dev.

### #1 — Duration-vs-text sanity gate (truncation catcher) — S effort, high value
For every rendered chunk, compare measured wav duration against a character-count-based
expectation (words-per-minute heuristic calibrated on the local sidecar's own rate:
`expectedMs = chars / cps * 1000`, flagged when measured < ~60% or > ~180% of expected, with
minimum-duration floors for short lines). Pure math on data the pipeline already has
(durations are computed for `Timeline` anyway). Catches the single worst failure mode of TTS
pipelines: a provider timeout or sidecar hiccup returning a 0.5 s wav that gets marked `done`.
**Verdict: winner. Ship first, it's nearly free.**

### #2 — Per-chunk loudness normalization to a target LUFS — M effort, high value
The brief's headline problem: volume jumps between takes. Two implementation options:

- **Option A (recommended): ffmpeg `loudnorm` (EBU R128) two-pass per chunk**, done right after each
  chunk renders, before it hits the merge. Normalize every chunk to **−18 LUFS integrated** (the
  Audible/audiobook convention; −16 is the podcast convention and is louder than listeners expect
  from an audiobook) with **TP −2 dBTP, LRA capped ~10 dB**. ffmpeg is already a required dependency
  (`FfmpegRunner` locates it, `ResultComponent` even warns "is ffmpeg on PATH?"), and the codebase
  already accepts "ffmpeg on PATH" as the standard.
- Option B: pure-NAudio loudness measurement (ITU-R BS.1770 filter implemented in C#) with simple
  RMS-based gain. Doable but you're reimplementing BS.1770 gating by hand for no gain. Reject.

Store normalized wavs as `chunk_<id>.norm.wav` alongside the raw take (never destructive — raw stays
for re-normalization at a different target). `AudioMerger.CombineWithPauses` consumes the normalized
files. Cost: one ffmpeg spawn per chunk; at 24 kHz mono wavs that's milliseconds.
**Verdict: winner. This is the fix that listeners will actually notice.**

### #3 — Silence / dead-air and clipping detection — S effort, high value
Per rendered chunk, two NAudio passes over samples (samples are already in memory at merge time;
do it at render-completion time instead):
- **Clipping:** count samples at |x| ≥ 0.99 full-scale; flag > 0.1% of samples, and hard-fail at any
  run of ≥ 3 consecutive clipped samples.
- **Silence:** leading/trailing silence beyond 300 ms, or interior silence runs > 2 s (a stalled
  generation, or an emotion instruct that made the model produce nothing). Trim leading/trailing
  silence during normalization instead of just flagging it.
Reuses #1's analysis pass — one "chunk inspector" that returns a verdict struct. **Verdict: winner,
rides along with #1 as the same `ChunkInspector` class.**

### #4 — SRT subtitle export from the existing timeline — S effort, high value
The solution already computes exact per-chunk start times (`Timeline.ComputeStarts`) and has
speaker + text + `PauseAfterMs` on every chunk. An SRT writer is ~60 lines: merge consecutive
chunks of the same speaker (or cap at 2 lines / 42 chars per line, 7 s max cue), emit
`hh:mm:ss,mmm --> ...`. Ship it next to the M4B from the export step, and optionally mux as a soft
subtitle track (M4B via ffmpeg's `-mov_flags` is fiddly; a sidecar `.srt` next to the `.m4b` is the
pragmatic v1). This single feature unlocks: accessibility, listening-along, and clip-making for
socials. **Verdict: winner. Best ratio in the whole doc — the timeline already did the hard part.**

### #5 — Playback surface with speed control + sleep timer in the Uno UI — M effort, high value
The app currently exports audio but has **no player at all**. A minimal player completes the loop:
`MediaPlayer` (NAudio `SoundPlayer`→`MediaPlayer` on Windows) + speed control (`MediaFoundation`
playback rate, or naive resample) + sleep timer at **chapter boundaries** (the chapter metadata is
already built in `AudiobookExporter.ToM4bAsync`'s `[CHAPTER]` blocks — reuse that list).
Speed control via ffmpeg `atempo` per-chunk (pre-render) is the safe route; live playback-rate
manipulation on Windows/Uno is the risky part (Uno audio APIs are the weakest spot in this stack).
**Verdict: winner, but scope it to Windows-first with `atempo`-preprocessed wavs if Uno playback
proves flaky.**

### #6 — Pronunciation spot-check via STT round-trip — L effort, medium value
Transcribe rendered chunks (Whisper) and diff against the script text (normalized edit distance /
LLM-judged mismatch list). The codebase proves this pattern works: `LlmScriptReviewer` is exactly an
LLM-in-the-loop review pass, and `DatasetProject` shows they're already interested in TTS quality
datasets. But it's the most expensive item here: adds Whisper (ONNX runtime in-process via
`Whisper.net`, or the python sidecar in `engine/shim.py`), a model download, and it will produce
false positives on TTS quirks (non-word tokens, numbers, honorifics in romanized JP names — very
likely in a *light-novel* app). Do it as a **sampled** pass (e.g. 5% of chunks + all chunks > 200
chars), not every chunk, and feed results into a "review queue" UI, never auto-reject.
**Verdict: real, but phase 2. Sampled, advisory, never blocking.**

### #7 — Audio-description hook (AD track) — L effort, low value *now*
Full audio description (an AD script describing visuals, mixed into a second track) needs written AD
content — which doesn't exist for web novels, and generating it is its own LLM product. The only
honest v1 version is a **hook**: a pluggable `IAudioDescriptionProvider` interface on the exporter
that can inject a second mix later (e.g. an LLM-authored AD pass per scene, VoiceOver-style gap
detection against the timeline gaps). **Verdict: reject for v1; keep the interface seam only if the
player (#5) is built, since that's where an alternate mix would be selected.**

### Rejected outright
- **Re-render-on-QA-fail loop (auto-retry):** tempting, but it burns TTS spend silently (the codebase
  already has a comment in `BatchRenderer` about not burning spend on restarts). Flag + manual
  re-render button instead. Cheap to add later once we know the real false-positive rate.
- **Full-book loudness normalization at merge time (post-hoc single pass on the merged wav):**
  wrong tool. Merged-wav normalization would duck pauses and dialogue dynamically and can't fix
  per-take level jumps as well as per-chunk normalization, and it forces a full re-encode for any
  level change. Per-chunk (#2) is the correct granularity.
- **VAD-based "hallucinated speech" detection:** Whisper-specific problem; irrelevant until #6 exists.

---

## 3. Architecture sketch

All new code lands in new files/namespaces; no existing file is touched by this brainstorm (and
implementation should follow the same rule — additive only, wired in at the few obvious seam points).

```
Core (pure, no deps — where verdicts and math live)
  └─ QA/
       ChunkVerdict (record: Id, DurationMs, ExpectedMs, LUFS, PeakDb,
                      ClipRatio, LeadingSilenceMs, TrailSilenceMs, Warnings[])
       ExpectedDurationEstimator (chars → expected ms; cps configurable per TTS provider)
       LoudnessTarget (static class: -18 LUFS, -2 dBTP, LRA cap — one place to change the standard)
       SrtWriter (pure: chunks + starts → SRT string; same-speaker cue merging)

Infrastructure (already hosts NAudio + FFMpegCore — the DSP home)
  └─ QA/
       ChunkInspector        ← NAudio sample pass: clipping, silence, duration, LUFS measure
       LoudnessNormalizer    ← ffmpeg loudnorm two-pass via a small FfmpegRunner-style runner
                              (reuse the pattern in VisualExport/FfmpegRunner.cs, don't import it)
       (writes chunk_<id>.norm.wav + verdict JSON sidecar per chunk)

Gateway (orchestration — where the render loop learns to verify)
  └─ QA/
       QaPipeline            ← after each chunk completes in BatchRenderer's Task.Run:
                              inspect → normalize → verdict → status stays "done" but verdict
                              carries warnings; a RenderJob-level QaSummary aggregates counts
       SttPronunciationCheck (phase 2; uses ILlmCompletionClient for the diff judgment,
                              Whisper via engine sidecar or Whisper.net; sampled chunks only)
  (integration point: BatchRenderer already awaits per-chunk work and updates row status — the
   QA hook is one call at the end of the success path, gated by a new RenderOptions flag so
   existing behavior is byte-identical when QA is off.)

UI / Uno (player + review surface)
  └─ Playback/
       EpisodePlayer          ← MediaPlayer, speed (atempo-preprocessed wavs in v1), position
       SleepTimer             ← chapter-boundary stops fed by the existing chapter list
       QaReviewPanel           ← verdict list: chunk id, warning text, "re-render this chunk"
  └─ Export additions: SrtWriter output next to the M4B from the export command.
```

Data flow, one line: **render → ChunkInspector → LoudnessNormalizer → verdict JSON + norm wav →
merge (normalized files) → export (M4B + SRT) → player (speed/sleep) with QA badges.**

Notes:
- Verdicts persist as a JSON sidecar per chunk (fits the existing per-chunk wav-on-disk model and
  the `NovelDbContext` chunk rows can gain a nullable `QaJson` column *additively* later — that's an
  implementation-thread decision, not this doc's).
- The `engine/shim.py` sidecar is the natural home for Whisper if we go ONNX-free; but Whisper.net
  in-process avoids a second runtime install. Recommend **Whisper.net for phase 2**, sidecar only if
  memory pressure matters.

---

## 4. Dependencies and risks

| Item | Dependency | Risk | Mitigation |
|---|---|---|---|
| Loudness norm (#2) | ffmpeg on PATH (loudnorm/ebur128 filters) | Already a hard dependency for M4B export; `FfmpegRunner` shows the failure UX exists | Reuse `FfmpegRunner`'s locator + friendly error; QA degrades to "measure only" if ffmpeg missing |
| Inspector (#1, #3) | None (NAudio, already referenced) | Sample-accurate clipping on lossy inputs — n/a, chunks are WAV | None needed |
| SRT (#4) | None | Cue over-merging hurts readability | Cap cue length; unit-test the merger (pure function — trivially testable, matches repo's test style) |
| Player (#5) | Windows playback (NAudio MediaPlayer); Uno audio APIs are the weak spot | Uno `MediaPlayer` support across targets is the biggest unknown in this doc | Windows-first; fallback = generate atempo wavs and hand off to any external player; test in a spike before committing |
| STT check (#6) | Whisper model (~75 MB tiny / ~460 MB small) + compute | False positives on romanized names/numbers; cost per chunk | Sampled advisory mode only; never block `done`; whitelist tokens via the annotator's existing phonetic hints if any |
| Cross-thread | SoundStage (music/ducking) will want normalized dialogue stems | Two threads normalizing independently → double-ducking | LoudnessTarget lives in Core so SoundStage can read the same standard; agree on −18 LUFS dialogue baseline |
| Cross-thread | VisualExport muxes video from merged audio | If QA replaces merged wavs, VisualExport inputs change | QA outputs are additive (`*.norm.wav`); default merge path unchanged until a flag flips |

---

## 5. Recommended scope

**v1 (one focused thread, ~2–3 weeks):**
1. `ChunkInspector` — duration sanity + clipping + silence (proposals #1, #3).
2. `LoudnessNormalizer` — ffmpeg two-pass loudnorm, −18 LUFS / −2 dBTP, normalized sidecar files (#2).
3. `SrtWriter` — sidecar SRT beside the M4B, using existing timeline starts (#4).
4. QaReviewPanel in the UI: warnings list + per-chunk re-render button (no auto-retry).

**v2:**
5. EpisodePlayer with sleep timer at chapter boundaries; speed control via atempo-preprocessed wavs (#5).
6. Sampled STT pronunciation spot-check, advisory (#6).

**Later / rejected:** auto-re-render loop (spend risk), audio-description track (#7 — interface seam
only if the player exists), live playback-rate DSP, podcast-style −16 LUFS target (wrong convention
for audiobooks).

**The one-line opinion:** ship the inspector + loudness norm + SRT and nothing else — those three
are pure additions to a pipeline that already computes everything they need, and together they turn
"we rendered it" into "we know it's good and you can consume it."