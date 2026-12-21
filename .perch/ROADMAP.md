# AudioNovelify — Consolidated Product Roadmap

Date: 2026-12-21 · Consolidates 10 brainstorm docs + 4 feature-thread analyses in `.perch\`.
Status: executable as-is. No code modified.

---

## 1. Executive Summary

AudioNovelify today is a working but fragile one-shot pipeline: paste a novel → one
whole-book LLM annotation call → multi-voice TTS → merged WAV → M4B. Every brainstorm
converges on the same diagnosis: **the pieces exist, the glue doesn't.** The whole-book
annotation call overflows context and dies at 90% with no resume; re-rendering destroys
all manual fixes and all rendered audio; ElevenLabs — the provider we pay for — ignores
emotion entirely; `Intensity` is a dead field no downstream code reads; the local TTS
sidecar returns a sine wave; and four sibling modules (AnnotationStudio, SoundStage,
ImageStudio, VisualExport) have been built but **none is wired into the app** — their
`integration-notes.md` files, which every brainstorm and analysis doc references as the
wiring spec, do not exist on disk (verified 2026-12-21; see §5).

This roadmap fixes that in four milestones:

- **M0 — Make it not break, then wire what exists.** Land the bug-fix wave, write and
  execute the four missing integration notes, and build the durable pipeline runner +
  persistence-first schema (takes, undo, series tables). This is the unblock for
  everything else.
- **M1 — Make it sound good.** Deterministic annotation (parser + confidence-gated LLM
  escalation), the emotion→prosody mapper that finally uses `Intensity`, ElevenLabs
  emotion wiring, per-chunk QA + loudness normalization, take history + A/B audition,
  and the content-hash caches + cost caps that make all of it affordable to iterate on.
- **M2 — Make it audiovisual.** Annotated scene cues → SoundStage BGM/ambience mix,
  ImageStudio scene illustrations, VisualExport visual-novel MP4, SRT subtitles.
- **M3 — Make it a series.** Series memory/registry/pronunciation, voice packs,
  auto-cast, one-click Publish Pack (podcast RSS + M4B + mastering), translation.

The one-line thesis: **durability and wiring first, audio quality second, audiovisual
third, publishing and series compounding last.** Spending on M2/M3 features before M0's
pipeline survives a restart and M1's loop survives a re-annotation is waste.

---

## 2. Milestone Plan (dependency-ordered)

### M0 — Bug-fix integration + wiring + durable backbone

| Feature | Source doc | Module already built | Effort | Unblocks |
|---|---|---|---|---|
| Land current bug-fix wave (Core/Gateway/Infrastructure/Uno edits in flight) | — (sibling threads) | existing projects | M | everything; merge discipline for all later work |
| **Write the 4 missing `integration-notes.md`** and execute them (AnnotationStudio, SoundStage, ImageStudio, VisualExport) | §5 of this doc; referenced by every brainstorm | the 4 new modules | M | M1 (annotator rework), M2 (BGM/images/video), pipeline stages |
| `PipelineRunRow`/`PipelineStageRow` + ~300-line sequential `PipelineRunner` in Gateway (resume, retry, cancel, progress; NO workflow framework) | brainstorm-pipeline P1+P2 | Gateway (RenderQueue becomes tts-stage worker pool) | M | one-click episode; per-chapter resume; export queueing |
| Per-chapter annotation checkpointing (`ScriptRow.ChapterIndex`, resume at first chapter without rows) | brainstorm-pipeline P4; analysis-annotation | AnnotationStudio `NovelSectionSplitter` | M | kills the app's worst failure mode; M1's deterministic parser hooks in here |
| **Persistence-first schema batch (one coordinated migration):** take table + `ActiveTake`, undo-journal table, `ChapterIndex`, `SeriesId` (nullable) + all `Series*` tables, `Lang`/`TranslationOf`, `VisualDescription`/`EmotionProfileJson` on CharacterRow, cost/cache tables in separate `CostDbContext` | editing-ux S1/S3, pipeline P4, distribution §5, story-intel F2, i18n §4, cast-packs F5/F6 | Infrastructure `NovelDbContext`/`NovelDbInitializer` | M | prevents retrofit migrations after users have data; every later feature lands on ready columns |
| Fix destructive annotation: stop `ClearProjectWavs`+`ReplaceScriptAsync` wiping all audio/edits on re-annotate (diff-based replace, manual-override protection) | editing-ux §1 (verified bug) | ScriptComponent (Uno) | S | trust for the whole review loop; M1 S2 |
| Non-destructive render fix verification: `status != done` skip logic intact; cache-aware resume from partial renders | cost-control P1 | Gateway BatchRenderer | S | M1 caches, M3 resume |

**M0 exit criteria:** a 150k-word run survives app restart at any stage; re-annotating a
chapter no longer destroys rendered audio or manual edits; all four sibling modules are
reachable from the pipeline.

### M1 — Audio quality core

| Feature | Source doc | Module already built | Effort | Unblocks |
|---|---|---|---|---|
| `EmotionProsodyMapper` (Core): (emotion, intensity, language) → per-provider RenderDirective; `Instruct` overrides template | voice-prosody P1 ⭐ | Core `Emotion`/`ScriptChunk`/`TtsGateway` | S | finally uses `Intensity`; upgrades all 3 providers at once |
| ElevenLabs emotion wiring: style/exaggeration/stability from mapper + `seed` + per-character voice settings | voice-prosody P2; cast-packs risk §1 | Gateway `TtsGateway` | S | immediate audible jump on the paid cloud path |
| `ChunkInspector` (duration-vs-text sanity, clipping, silence) + `LoudnessNormalizer` (ffmpeg two-pass loudnorm, −18 LUFS/−2 dBTP, `*.norm.wav` sidecar) + QaReviewPanel | qa-accessibility #1/#2/#3 | Infrastructure (NAudio), ffmpeg already required | M | catches truncated/broken takes; SoundStage gets normalized stems (agreed −18 LUFS baseline) |
| Deterministic parser v1 in AnnotationStudio: quote-span scanner (EN/VI/JA/ZH/«»), EN+VI dialogue tags, cast matching via `VoiceMap`, confidence + `needs-llm` escalation, line typing, tag trimming | brainstorm-attribution P1–P4, P6 | AnnotationStudio `NovelSectionSplitter` | M | ≥70% of lines need no LLM; offline annotation; halves annotation tokens |
| Annotation cache + TTS chunk cache (content-hash keyed, `cache-v1:` schema) + cost estimator + monthly cap/spend ledger | cost-control P1/P2/P3 ⭐ | Gateway; new `CostDbContext` | M | re-render/re-annotate costs $0 on unchanged content; caps make M2's image/video spend safe |
| Take history + per-chunk re-render + A/B take selector + inline emotion/pause/speaker overrides | editing-ux S1/A2; voice-prosody P5 | Gateway RenderJob (explicit id lists exist); Infrastructure | M | the atomic fix loop; audition takes for casting |
| Undo journal for annotation ops (snapshot/restore, affected-rows only) | editing-ux S3 | Infrastructure | S | users trust the LLM reviewer at all |
| Diff view + selective apply for Review and re-generate | editing-ux S2 | ScriptComponent/EditorComponent | M | non-destructive iteration with the deterministic parser |
| Sidecar Phase 2: real engine router (Qwen3-TTS backend: instruct + 3s clone + VoiceDesign; edge-tts backend: free vi + fallback) replacing the sine-tone `shim.py`; per-character cloning via existing `ReferenceWavPath` plumbing | voice-prosody P3/P4/P6; i18n §2 | engine/shim.py contract (additive JSON: `prosody`, `take_seed`, `language`) | L | local CJK/emotion rendering; the vi lane; the flagship local feature |
| Play button + waveform strip (peaks sidecar) in Editor rows | editing-ux S4-lite | Uno EditorComponent | M | review without leaving the app |

**M1 exit criteria:** a full novel renders, QA-flags broken takes, normalizes to −18
LUFS, and any single bad line is fixed in <60 seconds with zero re-payment of the other
3,499 chunks.

### M2 — Audiovisual episode

| Feature | Source doc | Module already built | Effort | Unblocks |
|---|---|---|---|---|
| Annotation JSON scene contract (`mood`/`ambience`/`scene`/`summary` per chunk, controlled vocab, carry-forward nulls) | analysis-bgm Part A1; analysis-annotation §3.2 | AnnotationStudio `AnnotationPromptBuilder`, `SceneCue` | M | SoundStage + ImageStudio inputs |
| SoundStage mix stage: ducked BGM/ambience/SFX from `SceneCue` + `MoodLibrary` (CC0/CC-BY manifest, attribution enforced), wired as pipeline mix stage after M0 integration notes | analysis-bgm; brainstorm-distribution (mix stage) | **SoundStage** (`AudioMixer`, `DuckingEnvelope`, `MoodLibrary`) | M | anime-style BGM target; series branding stings (M3 F7) |
| ImageStudio scene illustrations: scene prompt build w/ verbatim `VisualDescription` blocks + style lock; Gemini (`gemini-3.1-flash-image`) + ComfyUI providers; hash cache (already has `ImageCacheStore`); pipeline image stage | analysis-image A.1–A.3; cost-control (image cache contract) | **ImageStudio** (`PromptBuilder`, both providers, cache) | M | M3 MP4 episode; cover art from scene images |
| `SrtWriter` (Core, pure) — SRT sidecar beside M4B/MP4 from `Timeline.ComputeStarts` | qa-accessibility #4; i18n #5 | Core Timeline | S | accessibility; clip captions; listening-along |
| VisualExport episode MP4: merged/mixed audio + ordered scene images → slideshow MP4 via concat demuxer + drawtext bubbles | analysis-video; distribution #5 | **VisualExport** (`SceneTimelineBuilder`, `TextBubbleRenderer`, `FfmpegCommandBuilder`, `VideoExportService`) | S (chain, don't rebuild) | the visual-novel video output the owner asked for |
| Pipeline stages for mix/images/video wired into `PipelineRunner` (sequential scheduling; images∥mix fork deferred) | brainstorm-pipeline P2/P9 | Gateway | M | one-click episode with BGM+images+video |
| TTS canary gate (1 take per speaker before full batch) + cost preflight dialog | brainstorm-pipeline P3/P5; cost-control P2 | Gateway | S | catches bad cast for ~1% of cost |
| ASS subtitles with speaker colors + per-language fonts (after SRT proven) | i18n v1.5 | VisualExport (`-vf ass` hook — propose to VisualExport owner) | M | styled video captions |
| EpisodePlayer (Windows-first, NAudio MediaPlayer) + speed (atempo-preprocessed wavs) + sleep timer at chapter boundaries | qa-accessibility #5 | none (new) | M | consumes the finished episode in-app |

**M2 exit criteria:** one button turns a chapter group into an MP4 episode with ducked
anime BGM, per-scene illustrations, and subtitles, resumable from any failure, with a
cost preview shown before spend.

### M3 — Publish / series

| Feature | Source doc | Module already built | Effort | Unblocks |
|---|---|---|---|---|
| Series memory: persist/restore `SceneSummaryAccumulator` state into `SeriesMemoryRow`; seed volume N+1 annotation from volumes 1..N | story-intel F1 | AnnotationStudio accumulator (prompt slots already exist) | S | volumes 2+ annotate better for free |
| Series character registry (`SeriesCharacterRow`, project inheritance) + pronunciation dictionary + continue-series button | story-intel F2/F3/F4 | Infrastructure; `VoiceMap` alias logic | M | kills cross-volume name fragmentation |
| Voice packs (versioned JSON: mappings + design recipes, no wav bytes; `VoicePackStore`) + cast lint (same-voice detection w/ twins opt-in) + cheap cast editor (audition play, voice picker, lint badges) | cast-packs F1/F2/F4 | Core (pure), Uno VoicesComponent | M | series recast for Book 2 at zero effort |
| Auto-cast: ElevenLabs `/v2/voices` catalog search + audition (LLM structured casting hints in persona prompt); seed-varied design candidates locally | cast-packs F3 | Gateway `TtsGateway` | M | first-pass casting |
| New `AudioNovelify.Distribution` project: `IExportProfile` + Publish Pack orchestrator; podcast profile (MP3+ID3+static RSS `feed.xml`); two-pass loudnorm mastering + `loudness-report.json`; M4B upgrade (full FFMETADATA tags, pinned AAC, 44.1k delivery WAV); verify ACX/retailer specs **with citations before hardcoding** | distribution #1–#4 ⭐ | VisualExport ffmpeg patterns, AudiobookExporter, RenderQueue | L | the last mile for series creators |
| MP4 profile chained to VisualExport + `SceneImageProvider` (manual-folder v1, ImageStudio adapter v1.1) + LLM show notes | distribution #5 + v1.5 | VisualExport, LlmGateway | M | watchable episodes |
| Translation stage: `LlmScriptTranslator` + character bible (JSON) + stray-name check; `Lang` on chunk; locale-aware voice resolution; ElevenLabs `language_code` routing | i18n v1 #1/#2/#3/#6 | Gateway; AnnotationStudio splitter; Characters table | M | 40-chapter ZH→EN story with stable names |
| `VisualDescription` on CharacterRow + pack field; ImageStudio reads via adapter (contract-only, ImageStudio owner wires) | cast-packs F6; analysis-image A.3 | ImageStudio `PromptBuilder` already expects the shape | S | audio cast and visual cast stay consistent |
| Series branding (sting from SoundStage manifest `sting` tag + series cover in M4B metadata) + per-volume timeline store | story-intel F7/F6 | SoundStage MoodLibrary, AudiobookExporter | M | producer-visible series identity |
| Vertical social clips (LLM highlight selection + portrait crop + ASS captions) | distribution #6 (v1.5) | VisualExport, TextBubbleRenderer | M | Shorts/TikTok growth lever |

**M3 exit criteria:** a 12-volume producer ships Book 7 with inherited cast, pronunciation,
memory, branding, and one-click podcast + audiobook + video publish packs.

---

## 3. Cross-Cutting Decisions (resolved)

1. **Where does the deterministic parser live — Core or AnnotationStudio?**
   *Call: AnnotationStudio for v1.* The attribution doc itself argues this (R2), and four
   threads are editing Core; a cross-thread file move during the bug-fix wave is the exact
   kind of collision this roadmap exists to avoid. Move to Core only when Gateway needs
   it directly.
2. **Loudness standard: one target or two?** qa-accessibility says −18 LUFS audiobook;
   distribution says −16 LUFS podcast. *Call: one `LoudnessTarget` in Core with two named
   profiles — `audiobook` (−18/−2/LRA10) and `podcast` (−16/−1.5/LRA11) — selected by
   export profile. Both docs are right; they describe different deliverables.*
3. **QA normalization vs SoundStage ducking — double-normalization risk.**
   *Call: QA normalizes voice stems to −18 LUFS before merge (qa-accessibility #2 wins);
   SoundStage mixes BGM/ambience around normalized stems and its own manifest carries the
   same standard constant. Merged-output mastering (distribution #3) runs only inside the
   Distribution export profiles, never in the main render path.*
4. **Undo/diff/take host components: editing-ux's ScriptComponent/EditorComponent, or a
   future AnnotationStudio review surface?** *Call: land in existing Script/Editor
   components now (editing-ux's own recommendation), with the journal and take table as
   persistence underneath so any future review surface is just a frontend.*
5. **Takes keyed by chunk Id or content hash?** *Call: content hash of (chunk text +
   speaker + emotion + params). Id-keyed takes silently misattach after re-annotation —
   editing-ux flagged this and it's the right call.*
6. **Local emotion engine: Qwen3-TTS vs Fun-CosyVoice vs F5-TTS.** *Call: Qwen3-TTS as
   the single local backend (better natural-language instruct, VoiceDesign, streaming);
   CosyVoice is a drop-in alternative if license or VRAM checks fail; no F5 — two clone
   backends is one too many.*
7. **ElevenLabs Vietnamese: promise it or verify it?** voice-prosody flags the docs are
   SSO-gated. *Call: ship the vi lane on edge-tts `vi-VN` (certain, free) as default;
   mark ElevenLabs vi as `verify-then-enable` behind a settings flag until verified
   in-app per model id. Never advertise unverified cloud vi.*
8. **Pipeline runner vs RenderQueue.** *Call: PipelineRunner replaces RenderQueue's
   orchestration role; the channel becomes the tts stage's worker pool. Do not wrap a
   queue in a queue.*
9. **Parallel stage execution.** *Call: sequential in v1 (pipeline P9's own verdict). The
   DAG model can express the images∥mix fork later; nothing in the target story needs it
   yet.*
10. **Annotation gate UI before or after editing-ux's review loop?** *Call: pipeline
    gates store only approve/reject + checkpoint and link into whatever review surface
    exists; in M0 that's the plain editor, by M1 it's the diff view. Gates never own UI.*
11. **Per-project vs global spend caps.** *Call: monthly global cap + `CostSpent` column
    on PipelineRunRow for per-run visibility. Per-project caps are deferred until the
    ledger exists (cost-control P3's reasoning holds).*
12. **Emotion presets (cast-packs F5) vs prosody mapper (voice-prosody P1) — overlapping
    territory.** *Call: the mapper owns the emotion→provider translation; character
    emotion presets own per-character overrides that feed INTO the mapper
    (`preset[emotion] ?? chunk ?? default`). One translation path, two input sources.*
13. **Series schema ownership.** story-intel wants six `Series*` tables; distribution wants
    `SeriesRow`/`EpisodeRow`; cast-packs F6 wants character columns. *Call: one M0 schema
    batch creates all of them (see M0 row 5) — splitting three migrations across threads
    into the same SQLite file is how migrations break. Additive-only, new tables, nullable
    columns; zero behavior change.*
14. **Who owns subtitles?** qa-accessibility (#4) and i18n (#5) both propose SRT from
    Timeline. *Call: `SrtWriter` lives in Core (pure function), ships in M2 from
    qa-accessibility's scope; i18n's ASS work is the v1.5 upgrade, and the VisualExport
    mux hook is proposed to the VisualExport owner, not built by the i18n side.*

---

## 4. Kill List

Rejected brainstorm ideas, with the reason:

- **LoRA per-character fine-tuning** (voice-prosody P10) — 3s zero-shot cloning made
  training stop paying rent; keep endpoints dormant.
- **SSML/inline markup in novel text** (voice-prosody) — annotation LLM already emits
  structured emotion; markup doubles the parsing surface.
- **Custom XTTS-v2 backend** (voice-prosody) — aging model, Coqui licensing mess, Qwen3-TTS beats it.
- **Kokoro as an emotion engine** (voice-prosody, i18n) — it's a flat cheap engine; edge-tts covers free+languages better.
- **ML/NER speaker extraction, spaCy/Stanza ports** (attribution) — Core stays dependency-free; confidence gate routes the hard 15% to the LLM.
- **Auto-applying alias merges / auto-merge duplicate characters** (attribution P8, story-intel) — wrong merges collapse two voices; flag, don't fuse.
- **Emotion inference from punctuation density alone** (attribution) — terrible signal in serialized fiction; bounded lexicon only.
- **B1 full DAW-style timeline** (editing-ux) — overlaps Audacity export and SoundStage; building it here forks effort.
- **B2 text-selection-to-audio linkage** (editing-ux) — fragile offset mapping across re-chunking; the row list already indexes.
- **LLM auto-QA scoring pass** (editing-ux B3, qa) — token burn for marginal yield over rules; keep the rules half.
- **Re-render-on-QA-fail auto-retry loop** (qa-accessibility) — burns TTS spend silently; flag + manual re-render.
- **Full-book post-hoc loudness normalization at merge** (qa-accessibility) — wrong granularity; per-chunk wins.
- **Workflow engines (Hangfire/Quartz/Temporal)** (pipeline P10) — desktop app, one queue, SQLite; 300 lines cover it.
- **Provider price scrapers** (cost-control P9) — pages change and break silently; static table + override + actual-usage capture.
- **Auto-downgrade mid-render at cap** (cost-control P9) — produces half-cloud/half-local audiobooks with mismatched voices; warn and pause.
- **YouTube upload automation** (distribution #7) — OAuth/quota/Content-ID compliance surface for a 10-second manual step.
- **In-app podcast hosting / Spotify-Anch direct ingestion** (distribution #8) — hosting is a CDN business; static RSS gives all the benefit at zero ops.
- **DRM/watermarking of exports** (distribution #9) — output is the user's own work; DRM protects nobody.
- **Voice gallery browser** (cast-packs F7) — project dirs + packs + audition flow already cover it.
- **Auto re-cast drift detection via embeddings** (cast-packs F8) — research problem, and deterministic seeds make it moot.
- **Age/gender→voice heuristics without catalog search** (cast-packs F9) — strictly dominated by catalog search + design candidates.
- **LLM-rewritten canon compression of story-so-far** (story-intel Tier C) — LLM call in the hot loop; the char cap is deterministic. Revisit only if the cap binds.
- **Vector search over past volumes for annotation context** (story-intel) — structured summaries already provide it at novel length.
- **Automatic pronunciation learning** (story-intel) — humans dictating the dict is the feature; discovery automation is a research project.
- **Standalone honorific-translation engine / per-language pronunciation-dictionary UI** (i18n #9/#10) — policy rules in the character bible cover it; the rest is rabbit hole.
- **Audio-description (AD) track** (qa #7) — no AD content exists for web novels; interface seam only, if ever.
- **Real-time collaborative review** (editing-ux) — single-user desktop app; pure overhead.
- **Per-episode cross-volume series render queue** (story-intel) — plumbing with no user-visible value until per-book quality exists.

---

## 5. Integration Backlog

**⚠ Finding: no `integration-notes.md` exists anywhere in the repo** (verified by full-tree
search, 2026-12-21). Every brainstorm and analysis doc references them as the wiring spec
(e.g. analysis-annotation.md:150, analysis-bgm.md:4, analysis-video.md:61). They were
either never committed or never written. **Step 0 of M0 is therefore to author these four
files from the module source + analysis docs, then execute them.** The wiring steps below
are reconstructed from the analyses and module code and must be confirmed against each
module's actual public surface before implementation.

### 5.1 AnnotationStudio
Referenced spec: `src/AudioNovelify.AnnotationStudio/integration-notes.md` (missing).
Wiring steps (from analysis-annotation.md §3–4):
1. Replace whole-book prompting in `ScriptComponent.GenerateAsync` with per-section calls: `NovelSectionSplitter` → `AnnotationPromptBuilder` → one `CompleteAsync` per chunk → `AnnotationPromptBuilder.TryParseAnnotation` → `LlmScriptAnnotator`'s defensive field parsing as fallback.
2. Drive `SceneSummaryAccumulator` (previous-scene summary, rolling story-so-far, `KnownCharacters`) around the sliding-window loop; wire `KnownCharacters` into the annotation prompt's known-characters slot.
3. Wire `PunctuationPauser.ComputePauseAfterMs(text, emotion)` to set `ScriptChunk.PauseAfterMs` (largest terminal punctuation gap); keep Timeline's 500/250ms defaults as fallback.
4. Map the annotation JSON `scene` object onto `SceneCue` (mood/ambience/location/characters/image_prompt) for SoundStage/ImageStudio consumption (M2).
5. Persist/serialize accumulator state for series memory (M3, story-intel F1).

### 5.2 SoundStage
Referenced spec: `src/AudioNovelify.SoundStage/integration-notes.md` (missing).
Wiring steps (from analysis-bgm.md Parts A1–A3):
1. Carry `SceneCue` alongside chunks (parallel list keyed by chunk Id; `ScriptChunk` stays untouched); annotator JSON gains optional `mood`/`ambience`/`sfx` keys with enum validation → `None` fallback.
2. Ship the licensing-safe default `MoodLibrary` manifest (Incompetech CC-BY + Freesound/Openverse CC0 ambience); enforce non-empty `attribution` for any non-CC0 file; generate CREDITS from the manifest at publish time.
3. Insert a mix stage after TTS: `AudioMixer` builds the 44.1 kHz stereo bed — voice clips resampled and placed at `Timeline.ComputeStarts`, BGM ducked via `DuckingEnvelope` from voice-active intervals, ambience at ≈−20 dB with 2s crossfades, mood-boundary crossfades, soft limiter, 16-bit write.
4. Consume QA-normalized `*.norm.wav` stems (−18 LUFS baseline per §3 decision 2/3) instead of raw chunk wavs.
5. Register as a pipeline `IPipelineStage` between tts and video (M2); add `sting` manifest tag for series intro/outro (M3).

### 5.3 ImageStudio
Referenced spec: `src/AudioNovelify.ImageStudio/integration-notes.md` (missing).
Wiring steps (from analysis-image.md A.1–A.3):
1. Wire `PromptBuilder` to the canonical character record: verbatim `VisualDescription` block per present character + global anime style preset + emotion/scene direction (the record column is added in M0's schema batch; the adapter is ImageStudio's).
2. Google provider: raw-REST `generativelanguage.googleapis.com/v1beta` `generateContent`, `x-goog-api-key`, `responseModalities:["IMAGE"]`, aspect-ratio mapping from Width/Height, reference-portrait part when present; surface safety-block and 429 distinctly. Model default `gemini-3.1-flash-image` (pricing [unverified] — re-check live page before launch).
3. ComfyUI provider: POST `/prompt` (API-format workflow template, 4 substitutable nodes) → poll `/history/{prompt_id}` → download via `/view`; pin `Seed` deterministically from character+chunk for reproducibility.
4. Verify `ImageCacheStore`'s cache key = hash(prompt + negative + seed + style + provider/model) and route through the shared cost ledger's image category.
5. Register as pipeline image stage (M2, optional behind config, scheduled sequentially before video).

### 5.4 VisualExport
Referenced spec: `src/AudioNovelify.VisualExport/integration-notes.md` (missing).
Wiring steps (from analysis-video.md Part B):
1. Input sources: scene images from ImageStudio output dir (M2) or a manual folder via `SceneImageProvider` (distribution's contract); durations from `Timeline.ComputeStarts` + measured wavs — the shared gap math is the A/V sync guarantee.
2. Chain into the app: `SceneTimelineBuilder` → `FfmpegCommandBuilder` (concat-demuxer slideshow, `scale/pad` + bottom bubble `drawtext`, H.264/AAC, `-movflags +faststart`) → `FfmpegRunner`; export runs as a pipeline/queue job, never blocks UI.
3. Audio input: consume the SoundStage mixed WAV when the mix stage is on; merged voice WAV otherwise (both exist as files; the builder is agnostic).
4. Propose the subtitle mux hook (`-i sub.srt` / `-vf ass`) to the VisualExport owner; don't build it from the i18n side.
5. v1.1 upgrades: `textfile=` drawtext path (kills escaping risk), Ken Burns `zoompan` per scene, title-card in/out via concat.

---

## 6. Standing Rules for Execution

- **Additive-only against sibling threads.** New files for new features; the single
  coordinated M0 migration is the only shared-schema event. Rebase before touching
  `NovelDbContext.cs`, `TtsGateway.cs`, `ScriptComponent.cs`, `FfmpegCommandBuilder.cs`.
- **Core stays dependency-free.** Pure functions, unit-tested, per locale/engine.
- **Sidecar contract changes are additive** (`prosody`, `take_seed`, `language` optional fields); stub and real engine coexist during migration.
- **Estimates are estimates.** Label ±20–30%, show estimate-vs-actual, never hardcode
  unverified retailer/API numbers (ACX specs, Gemini pricing) without a citation check.
- **No silent spend, no silent quality change.** Cap → warn/pause; degrade → propose, one click to accept.