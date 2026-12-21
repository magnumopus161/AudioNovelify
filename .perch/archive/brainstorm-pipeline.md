# Brainstorm: Chained Pipeline Runner (JobGraph/DAG, resume, gates, cost preview)

Date: 2026-12-21. Brainstorm thread only — no code was modified. Grounded in the repo as it
reads today (`master` working tree; sibling threads are actively editing `src/AudioNovelify.*`).

---

## 1. Goal and target user story

**Goal:** A user drops in a novel (.txt), clicks one button, and gets a finished episode —
annotated script, voiced audio, mixed soundtrack, scene images, and a rendered video — without
gluing five buttons together, without losing everything when step 4 fails on chunk 2,847, and
without a surprise API bill.

**Target user story:**

> "I have a 150k-word light novel volume. I want to listen to it in my car tonight.
> Show me what it will cost before I spend anything. Let me glance at the annotated script
> and a few sample takes before you render three thousand chunks. If something breaks at
> 2 a.m., resume from where it stopped — not from zero."

**Today's reality (grounding):**

- The flow is five manual buttons in `ScriptComponent` (Uno): Generate Annotated Script →
  Review Script → render → merge, with no orchestration between them.
- `RenderQueue` ([RenderQueue.cs](/C:/Users/nguye/AudioNovelify/src/AudioNovelify.Gateway/RenderQueue.cs))
  is an in-memory unbounded `Channel<RenderJob>` — no persistence, no restart survival.
- `JobStore` ([JobStore.cs](/C:/Users/nguye/AudioNovelify/src/AudioNovelify.Infrastructure/JobStore.cs))
  is 30 lines: it only resets stuck `generating` rows to `pending`. There is no job entity.
- `ScriptRow.Status` (`pending/generating/done/error`) is the only per-chunk state; it works
  well for TTS resume (`BatchRenderer` already skips `done` rows unless `force`), but there is
  no equivalent state for parse, annotate, cast, mix, image, or video stages.
- Annotation is all-or-nothing and whole-book-in-one-prompt (see
  [analysis-annotation.md](/C:/Users/nguye/AudioNovelify/.perch/analysis-annotation.md)):
  context-window overflow, output-token ceiling, and quality decay on long books.
- Sibling modules exist and are getting built now: `AnnotationStudio` (section splitting),
  `SoundStage` (mix/BGM/ducking), `ImageStudio` (ComfyUI + Google image providers),
  `VisualExport` (ffmpeg video), `LoraGateway`/`PersonaService` (cast). None of them know
  about each other — the seams between them are the user's hands.

The pipeline pieces all exist. **What's missing is the graph that strings them together and
the persistence that makes failure survivable.** That is exactly this proposal.

---

## 2. Feature proposals (ranked by value/effort)

### P1. `PipelineRun` + `PipelineStage` entities in the DB — the durable backbone
**Value: very high. Effort: low-medium. Winner — build this first, everything else hangs off it.**

Two new EF entities, co-located with `ProjectRow`/`ScriptRow` in Infrastructure:

- `PipelineRunRow`: Id, ProjectId, Kind (episode/video/full), Status
  (`planned/running/paused_at_gate/completed/failed/cancelled`), ConfigSnapshot (JSON),
  CostEstimate, CostSpent, StartedAtUtc, UpdatedAtUtc.
- `PipelineStageRow`: Id, RunId, StageName, Order, Status
  (`pending/running/gates_open/done/failed/skipped`), Attempts, MaxAttempts, Error,
  ArtifactPaths (JSON), CheckpointJson (stage-local state, e.g. "last annotated chapter").

Design notes:
- SQLite/EF already handles the concurrency dance (`SqliteStorageHelper.ExecuteWriteAsync`);
  stage writes follow the same pattern.
- Config snapshot matters: re-running a failed stage must use the *same* TTS/voice/prompt
  settings as the original run, not whatever the user changed since.
- The existing `ScriptRow.Status` stays as-is for the TTS stage (don't duplicate state);
  the pipeline row for `tts` just points at the script rows' aggregate status.

### P2. `StageRunner` — a small sequential DAG executor, not a workflow framework
**Value: very high. Effort: medium. Winner.**

The DAG is a straight line: `parse → annotate → cast → tts → mix → images → video`, with
optional parallel forks (`images` ∥ `mix`; `video` needs both). Do **not** reach for
Hangfire/Quartz/Temporal: this is a desktop app with one queue at a time, EF already is the
job store, and the "stuck generating" reset in `JobStore` shows the team already hand-rolls
recovery. A framework would be more moving parts than problem.

Instead, a ~300-line `PipelineRunner` in Gateway:

```csharp
public interface IPipelineStage {
    string Name { get; }
    Task<StageResult> ExecuteAsync(StageContext ctx, CancellationToken ct); // resumable
}
```

- The runner loads a run's stages in order, executes each through a policy object
  (retry with backoff for transient provider errors; no retry for validation errors),
  writes stage status + checkpoint before/after, and emits `IPipelineProgress` events
  (generalize the existing `IRenderProgress` shape: `(runId, stage, status, done, total, detail)`).
- Each stage must be idempotent per chunk/scene: "done means the artifact exists on disk
  and the row says done; skip both." `BatchRenderer` already proves this pattern for TTS.
- Cancellation is cooperative through `CancellationToken` all the way into TTS and ffmpeg
  calls (`FfmpegRunner` already takes one).
- The runner replaces `RenderQueue`'s role rather than wrapping it: `RenderQueue`'s
  unbounded in-memory channel becomes an implementation detail of the `tts` stage's worker
  pool (or gets deleted in favor of `BatchRenderer`'s internal semaphore, which is where the
  concurrency control actually lives today).

### P3. Cost preflight — estimate before spend
**Value: high. Effort: low. Winner — cheap insurance against a $40 accident.**

A `CostEstimator` in Gateway that, given the project's source text and run config:

- counts chars → tokens (chars/4 heuristic, or the LLM provider's tokenizer when available),
  for annotation (per section, per `analysis-annotation.md`'s chunked design) — this also
  becomes the chapter-splitting input for P4;
- counts script rows × avg chars × TTS price per 1k chars from `TtsProviderSettings`;
- counts image-provider calls from `ImageStudio.PromptBuilder` scene counts × per-image price
  (ComfyUI local = $0, Google provider = its per-image rate);
- returns a `CostPreview { LlmTokens, TtsChars, TtsUsd, ImageUsd, TotalUsd, Warnings[] }`
  shown in a confirmation dialog before the run leaves `planned`.

Every spendy stage writes actuals back to `CostSpent` so the run card shows estimate vs.
actual. Warnings include the classic footguns: "annotation exceeds output token ceiling —
will split into N sections", "N chunks unresolved to narrator voice — falling back to default".

**Rejected as overkill:** per-request price tables synced from providers. Hardcode current
rates in a settings-backed table; nobody audits a $3 estimate to the cent.

### P4. Per-chapter annotation checkpointing (the parse/annotate stages)
**Value: very high. Effort: medium. Winner — but coordinate with the AnnotationStudio thread.**

`analysis-annotation.md` already designs scene-aware chapter splitting (`NovelSectionSplitter`
exists in AnnotationStudio). The pipeline adds the durability wrapper: annotate chapter-by-
chapter, persist each chapter's chunks as `pending` rows keyed by a `sourceRange` (or a
`chapterIndex` column on `ScriptRow` — new column, sibling threads will need to know), and
record progress in the stage's `CheckpointJson`. Resume after a provider failure means
"start at first chapter with no rows", not "redo the book". This single change removes the
worst failure mode in the whole app today (a 3-hour annotation dying at 90%).

### P5. Human-in-the-loop gates after annotation and after TTS-sample
**Value: high. Effort: low-medium. Winner — but make them skippable, default off.**

When a gate is on, the runner pauses at `gates_open` and the UI shows a review card:

- **Post-annotation gate:** diff-style summary — N chunks, speaker roster, emotion histogram,
  first/last 20 rows — with "approve" or "edit + approve" (edits flow through the existing
  row editor; the `brainstorm-editing-ux.md` review-repair loop is the natural partner).
- **Post-TTS-sample gate:** render *one* take per distinct speaker (a "canary batch", a
  few dozen chunks, pennies) before the full batch. This is the best money-saver in the doc:
  it catches a broken voice mapping or reference-wav mistake for ~1% of the cost.

Gate state lives in the run row, so a paused run survives app restart. If the gate is off
(default), the run is fire-and-forget.

### P6. Episode manifest + one-click "New Episode"
**Value: medium-high. Effort: low. Recommended for v1.1.**

An `EpisodeRow` (or reuse `DatasetProject`'s pattern): a named subset of the script/scene
timeline with its own run config. "Drop in a novel" ultimately means "produce episode N";
the manifest makes re-running cheap config changes (new intro music, faster pacing) cheap.
This is where the sibling VisualExport/SoundStage work will want to attach per-episode
settings anyway.

### P7. Artifact store with content hash cache
**Value: medium. Effort: medium. Later.**

Content-hash keyed cache for TTS wavs, images, and ffmpeg outputs: re-rendering an
unchanged chunk/scene reuses the artifact instead of re-spending. `BatchRenderer`'s
"skip done rows" is the seed of this; generalize it into a store the video stage can also
consult. Risky to design prematurely — wait until two stages actually share it.

### P8. Auto-retry ladder with provider fallback
**Value: medium. Effort: medium. Later.**

Retry policies per stage (3× exponential backoff, then fail), optionally falling through to
a second configured LLM/TTS provider on persistent error. Nice, but meaningless until P1/P2
exist and until users actually hit provider flakes at volume.

### P9. Parallel stage execution (images ∥ audio)
**Value: low-medium. Effort: medium-high. Reject for v1.**

Sequential stages are simple, debuggable, and the bottleneck is per-chunk TTS concurrency
(already parallelized inside `BatchRenderer` with its semaphore + sub-batching). Stage-level
parallelism doubles the state machine's complexity (partial-failure interleaving) for maybe
30% wall-clock savings on runs where images are even enabled. The correct move: keep the
DAG model *able* to express forks, but schedule strictly in order in v1.

### P10. Full-blown workflow engine (Hangfire/Quartz/Temporal/Restate)
**Reject outright.** Wrong fit: desktop app, single user, SQLite, one active run at a time,
and the team already hand-rolls recovery semantics (`JobStore.ResetStuckGeneratingAsync`).
A hosted engine adds a server dependency or embedded-host complexity that the 300-line
`PipelineRunner` covers completely. If this app ever goes multi-tenant server-side,
revisit — then it's Temporal-shaped, not Hangfire-shaped.

---

## 3. Architecture sketch (mapped onto existing projects)

```
┌───────────────────────── AudioNovelify.Uno (UI) ─────────────────────────┐
│ "New Episode" button → CostPreview dialog (P3) → gates config (P5)        │
│ Run progress card: per-stage bars from IPipelineProgress                  │
│ Gate review cards (annotation diff / TTS canary player)                   │
└──────────────▲───────────────────────────────────────────────────────────┘
               │ IPipelineProgress events / run+stage queries
┌──────────────┴───────── AudioNovelify.Gateway ───────────────────────────┐
│ PipelineRunner (P2): sequential DAG executor, retry policies, cancel      │
│   stages: ParseStage, AnnotateStage(P4) → [gate] → CastStage              │
│           → TtsStage (wraps BatchRenderer + RenderQueue worker pool)      │
│           → [gate] → MixStage (SoundStage.AudioMixer)                     │
│           → ImageStage (ImageStudio providers) ∥ → VideoStage             │
│                (VisualExport.VideoExportService)      (scheduled in order)│
│ CostEstimator (P3) — called by UI preflight and by runner for actuals     │
│ IRenderProgress generalized → IPipelineProgress                           │
└──────────────▲───────────────────────────────────────────────────────────┘
               │ IPipelineStage implementations call into:
┌──────────────┴─────┬──────────────┬──────────────┬───────────────────────┐
│ AnnotationStudio   │ SoundStage   │ ImageStudio  │ VisualExport          │
│ (split, cues)      │ (mix, duck)  │ (providers)  │ (ffmpeg, timeline)    │
└────────────────────┴──────────────┴──────────────┴───────────────────────┘
┌───────────────────────── AudioNovelify.Infrastructure ───────────────────┐
│ NovelDbContext += PipelineRunRow, PipelineStageRow, (EpisodeRow later)    │
│ SqliteStorageHelper write path reused; migration for new tables +         │
│ ScriptRow.ChapterIndex column (P4)                                        │
│ JobStore keeps ResetStuckGenerating; add ResetStuckPipelineRunsAsync       │
└───────────────────────────────────────────────────────────────────────────┘
```

Key mappings:

- **Core** gains only contracts: `IPipelineStage`, `StageContext`, `IPipelineProgress`,
  `StageResult` — pure interfaces/records, no dependencies (Core is the lowest-level project
  everything already references, so this breaks nothing).
- **Gateway** hosts the runner and stages; stages are thin adapters that call the sibling
  module APIs as-is. The runner consumes `RenderQueue`'s channel internally for TTS workers,
  so `BatchRenderer` and its sub-batching survive untouched.
- **Infrastructure** owns all persistence. New rows only — no existing entity changes except
  the additive `ScriptRow.ChapterIndex` (nullable, defaults null; siblings' bug-fix threads
  should be told before this column lands).
- **Uno UI** gets one new screen surface (run progress + gates) driven by progress events;
  `ProgressAggregator` in UI already exists as the aggregation pattern to extend.
- **ImageStudio/SoundStage/VisualExport** stay exactly as they are: they're the stages'
  payloads. This is important given sibling threads are mid-flight on them — the pipeline
  consumes their public surface, never their internals.

---

## 4. Dependencies and risks

| Risk | Impact | Mitigation |
|---|---|---|
| Sibling threads actively editing Core/Gateway/Infrastructure (annotation rework, ImageStudio, VisualExport) | Merge pain on shared files | Pipeline adds *new* files for the runner; touches only `NovelDbContext` (additive rows) and `ScriptRow` (one nullable column). Land P1/P2 before annotation-rework lands, or vice versa — not simultaneously. |
| Annotation rework changes chunk identity/splitting mid-stream | P4's per-chapter checkpoint depends on section boundaries | Consume `NovelSectionSplitter` as the boundary source instead of re-deriving; version the checkpoint schema (`checkpointVersion`). |
| SQLite single-writer under concurrent progress events | UI spam / lock contention | Batch progress writes (throttle stage-row status writes to ~1/sec per stage); chunk-level `ScriptRow` updates already work this way in `BatchRenderer`. |
| Cost estimates wrong (tokenizer mismatch, provider price drift) | Trust erosion | Label estimates "±30%"; show estimate vs. actual side by side; hardcode prices in config, not code. |
| Gate design freezes UI/UX before editing-ux thread lands its review loop | Rework | Gate UI = thin card that *links into* whatever review surface the editing-ux thread builds; gate stores only approve/reject + checkpoint. |
| Long runs + app restart leave half-written artifacts | Corrupt episode output | Stage contract: artifact written to temp path, moved into place + row marked done in one write; runner treats "row pending but file exists" as re-do. |
| The one-command promise invites garbage-in (empty/bad .txt) | Wasted preflight confusion | Preflight validates non-empty source, sane char count, resolvable character names before any spend. |

---

## 5. Recommended v1 scope vs. later

**v1 (the episode in one click):**
1. P1 — `PipelineRunRow`/`PipelineStageRow` + EF migration (the backbone).
2. P2 — `PipelineRunner` with sequential scheduling, retry policy, cancellation, progress events.
3. P4 — per-chapter annotation with resume (kills the worst failure mode).
4. P3 — cost preflight dialog + actuals write-back.
5. Stages wired to existing modules: annotate (LlmScriptAnnotator/AnnotationStudio), cast
   (PersonaService/CharacterVoiceResolver), tts (BatchRenderer as-is), mix (SoundStage),
   video (VisualExport). Images stage optional behind config.
6. P5 gates: **TTS canary gate only** in v1 (highest value, least UI); annotation gate is a
   simple "review rows before render" pause that the existing editor already supports.

**v1.1 / later:**
- P6 episode manifests.
- Annotation review gate with diff UI (pairs with editing-ux thread's loop).
- P7 artifact content-hash cache.
- P8 provider fallback ladders.
- Stage-level parallelism (only if wall-clock on image-heavy runs actually hurts).

**Explicitly rejected:** workflow-engine frameworks (P10), premature parallel scheduling (P9),
per-request price sync (inside P3).

---

## Top 3 picks (summary)

1. **Durable pipeline backbone (P1+P2):** two new EF rows and a ~300-line sequential
   `PipelineRunner` in Gateway — resume-per-stage, retry policies, cancel, progress events —
   instead of any workflow framework.
2. **Per-chapter annotation checkpointing (P4):** chapter-by-chapter annotate with DB
   progress removes the app's worst failure mode (a whole-book annotation dying at 90%).
3. **Cost preflight + TTS canary gate (P3+P5):** an estimate-before-spend dialog and one
   take-per-speaker sample render before the full batch — catches bad casts for ~1% of cost.