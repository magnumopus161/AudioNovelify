# Brainstorm: Editing / Review Experience — Making Manual Fixes Cheap

**Thread:** brainstorm-editing-ux · 2026-12-21
**Scope:** read-only brainstorm. No files modified. Grounded in `src\AudioNovelify.Uno\Components\EditorComponent.cs`, `ScriptComponent.cs`, `ResultComponent.cs`, `src\AudioNovelify.Core\ScriptChunk.cs`, `src\AudioNovelify.Infrastructure\NovelDbContext.cs`.

---

## 1. Goal and target user story

**Goal:** Turn AudioNovelify from a one-shot pipeline (paste text → LLM annotate → render all → merge) into a *review-and-repair loop* where fixing one bad chunk costs seconds, not minutes, and where the creator can see project-wide state at a glance.

**Target user story — the solo creator on a 20-chapter volume:**

> It's day 3 of a 20-chapter volume, ~3,500 rendered chunks. The LLM annotation got 95% right, and the 5% is what I'm here for: a misattributed line, an emotion flipped from "sad" to "angry" by a hallucination, a 4-second pause that should be 0.8, a chunk where the TTS butchered a name. I want to scan the whole volume for problems, drill into the bad ones, listen to the current take, maybe take a second take, edit the line or the emotion in place, re-render just that chunk, and move to the next problem. I should never wait on a full re-render and never lose a fix I already made.

The current UI fights this story in three specific ways (verified in code):

1. **Annotation is destructive.** `ScriptComponent.GenerateAsync` calls `services.ClearProjectWavs(project.Id)` then `ReplaceScriptAsync` — re-annotating the full text wipes *all* rendered audio and *all* prior manual edits. The single most expensive thing that can happen to this user is the button that's supposed to improve quality.
2. **Review is blind.** "Review Script" applies `LlmScriptReviewer` output directly (`ApplyReviewedScriptAsync`) with no diff, no preview, and no undo. The user is asked to trust an LLM over 3,500 chunks they may have curated.
3. **The Editor page shows status but no audio.** `EditorComponent` lists rows with status badges and a progress bar — there is no play button, no per-row re-render, no waveform, nothing to *listen* to without manually opening WAVs from disk (`chunk_{Id:D4}.wav` in the project wav dir, per `ResultComponent`).

---

## 2. Feature proposals, ranked by value/effort

Ranked for a solo creator on a large volume. "Value" = daily-use frequency × pain removed. "Effort" = engineering size, noted honestly.

### Tier S — build these first (high value, contained effort)

**S1. Per-chunk re-render + take history (A/B takes)** — **Value: 10/10, Effort: M**
Add a `Takes` concept: re-rendering a chunk writes `chunk_0042_t2.wav` instead of clobbering `chunk_0042.wav`, and the row records which take is active plus a list of prior takes with timestamps and the parameters (voice, emotion, intensity, instruct) used for each. The Editor row grows a ▶ play button and a "take N/M" selector. Merge picks the active take.
*Why it wins:* re-rendering one chunk is the atomic unit of this entire workflow. Today the user re-renders by resetting status to pending and firing "Render Pending" (which sweeps every pending row) and has no way to compare attempts. Takes make "that sounded wrong, try again" a two-click loop, and A/B comparison kills the "was take 1 actually better?" coin-flip.
*Effort drivers:* RenderJob already takes explicit chunk id lists, so targeted re-render is nearly free; the new part is the take-file naming and a small `takes` table (or a JSON column on `ScriptRow`).

**S2. Annotation diff view + selective apply** — **Value: 9/10, Effort: M**
`ReviewAsync` becomes a preview: compute the reviewed chunks in memory, present them as a side-by-side diff (chunk-by-chunk, field-level: speaker/emotion/intensity/text changes highlighted), let the user accept/reject per hunk or per field, and only then apply. Same treatment for re-running `GenerateAnnotatedScript` on edited source text — diff new annotations against the current script, keep manual overrides by default.
*Why it wins:* this directly neutralizes the destructive-regenerate problem. A solo creator re-annotates when they fix typos in source text or change the annotate prompt; today that costs the whole volume's audio. With diff + selective apply, they keep 99% of rendered takes.

**S3. Undo for annotation operations** — **Value: 9/10, Effort: M**
Wrap every mutating script operation (`ReplaceScriptAsync`, `ApplyReviewedScriptAsync`, per-row edits from S5) in a snapshot/restore journal: before each op, serialize the current script rows (and note which WAVs are affected) to a rolling undo stack, capped (e.g. last 10 ops or last 24h). "Undo last annotation" appears in Script/Editor headers.
*Why it wins:* trust. The moment the user makes manual edits, they become risk-averse; an undo stack is what lets them experiment with the LLM reviewer at all. Full DB-snapshot undo is simpler than a CRDT-style history and fits a single-user desktop app. Cheap version: one table of (opId, timestamp, JSON blob of affected rows).

**S4. Inline audio playback + waveform strip in the Editor row** — **Value: 8/10, Effort: M-L**
Each Editor row gets: play/stop of its active take, a slim waveform (peaks envelope downsampled and cached as JSON or PNG next to the WAV), and click-to-seek on the waveform. Selection-free at first: the waveform *is* the scrubber. Length/leading-trailing-silence badges computed from the WAV help spot "TTS added a 2s gap" problems visually without listening.
*Why it wins:* currently the user cannot review audio without leaving the app or losing scroll position. Waveforms also make pause/emotion problems scannable — long silences, clipped words, and flat (low-dynamic) delivery are visible, not audible. The envelope cache is the only real cost; compute once per WAV at render time.

### Tier A — strong, do in v1.5–v2

**A1. Keyboard-driven review flow ("grading mode")** — **Value: 8/10, Effort: M**
A focus mode over the chunk list: current chunk fills a card (text + emotion controls + waveform + take selector), `J/K` or `↑/↓` moves, `Space` plays, `R` re-renders (new take), `E` cycles emotion, `P` bumps pause, `✓` marks reviewed, `F` filters to next flagged chunk. Queue advances automatically on ✓.
*Why it's not Tier S:* it's an accelerator on top of S1/S4/S5 — building it first means building the primitives twice anyway. But for a 3,500-chunk volume this is the difference between an evening and a week. Any review flow without keyboard control fails at this scale.

**A2. Emotion / pause / instruct overrides per line** — **Value: 7/10, Effort: S-M**
Inline editing on the row: emotion dropdown (constrained to `Core.Emotion` values), intensity slider, pause-after ms stepper, free-text instruct override, and a speaker-picker (fixes the misattribution class of errors). Manual edits are flagged (`manuallyEdited` on the row) so S2's diff view can protect them and re-annotation doesn't silently overwrite them.
*Why not Tier S:* the data model already carries `Emotion/Intensity/Instruct/PauseAfterMs` on `ScriptChunk`, so the *edit* is cheap; but editing without playback and targeted re-render (S1) is useless. It's the second half of the atomic fix loop, so it lands right after S1.

**A3. Batch status dashboard ("triage board")** — **Value: 7/10, Effort: M**
The 30,000-foot view the Editor's Total/Done/Pending/Error badges gesture at but don't deliver: per-chapter (or per-100-chunk block) grid of status cells, one-click filters (errors, never-reviewed, long-pause, low-take-count, manually-edited), and a "problem queue" that orders chunks by estimated severity (error > reviewed-no > unreviewed). Deep-links into the review flow at the worst chunk.
*Why:* the badges are counts, not navigation. On a 20-chapter volume the user's daily question is "where am I and what's broken," and the honest answer today requires scrolling a 3,500-row list.

### Tier B — good, later

**B1. Full multi-track waveform timeline (SoundStage alignment)** — **Value: 5/10, Effort: L.** A DAW-style merged timeline showing all chunk waveforms, pauses as gaps, chapter boundaries. Genuinely useful for mastering the *merged* output, but the Audacity-bundle export already covers serious users, and per-chunk review (S1/S4) covers the fixing workflow. This is polish until the pipeline is trusted. Revisit with the SoundStage sibling module rather than inventing it here.

**B2. Text-selection-to-audio linkage in the source pane** — **Value: 4/10, Effort: L.** Highlight a sentence in source text → jump to/preview its chunk. Nice for debugging chunking, but `SmartChunker` boundaries + sequential ids make the row list the more natural index, and the mapping code (char offsets across re-chunking) is fragile. Skip unless chunking itself becomes a pain point.

**B3. Auto-QA pass (LLM or rules scoring chunks for likely problems)** — **Value: 6/10, Effort: M.** Pre-flag chunks likely to sound wrong (name mismatches vs. character list, punctuation anomalies, intensity=0 dialogue). Cheap rules-based version is worth doing *as input to A3's problem queue*, but a standalone LLM QA pass burns tokens on a 3,500-chunk volume for modest yield. Fold the rule-based half into A3; defer the LLM half.

---

## 3. Architecture sketch

Mapped onto the existing four layers. Nothing here requires touching sibling modules (ImageStudio/SoundStage/AnnotationStudio/VisualExport) — the touchpoints are Core model, Gateway queue/render, Infrastructure persistence, and the Uno components.

```
Core
  ScriptChunk.cs      + TakeInfo record (TakeId, WavPath, CreatedUtc, ParamsHash, IsActive)
  Emotion.cs          (unchanged; reuse as the constrained emotion set)
  NEW ChunkFlags.cs   flags: ManuallyEdited, Reviewed, Flagged  (bitmask on ScriptRow)
  NEW AnnotationJournal.cs  op types + serialized-row-blob model for undo snapshots

Gateway
  RenderJob.cs / RenderQueue.cs
    - Already accepts explicit id lists → targeted re-render = new RenderJob([id], ...)
      with a "take mode" flag so output paths use chunk_{id:D4}_t{n}.wav
    - On render completion: emit wave-form envelope (peaks) sidecar  ← or push envelope
      compute to Infrastructure at row-update time
  LlmScriptReviewer.cs
    - New ReviewAsync overload returning proposed diffs (proposed vs current per field)
      instead of applying directly; application moves to the UI-confirmed path

Infrastructure
  NovelDbContext.cs / ProjectStore.cs
    - ScriptRow: + TakeCount, ActiveTake, ManuallyEdited, Reviewed, Flagged columns
    - NEW TakeRow table (ChunkId, TakeNo, WavPath, ParamsJson, CreatedUtc)
    - NEW UndoOp table (OpId, ProjectId, Kind, CreatedUtc, AffectedRowsJson)
    - StoragePaths: waveforms/ subfolder for {chunk}_{take}.peaks.json (downsampled
      min/max envelope, ~600 points per 30s — tiny, fine as JSON; regenerate on demand)
  AudioMerger.cs
    - CombineWithPauses already takes a WAV list → caller passes active-take paths; no change needed

Uno UI (AudioNovelify.UI components)
  EditorComponent.cs
    - Row gains: play button (MediaElement on the active take), waveform strip,
      take selector, inline edit affordances (A2), re-render button (S1)
    - New "triage filter" bar above the list (A3)
  ScriptComponent.cs
    - Generate/Review route through the diff dialog (S2) and write undo snapshots (S3)
    - "Undo" action bound to the journal
  NEW ReviewFlowComponent.cs  (grading mode, A1)
    - Consumes the same row state + a keyboard handler; reuses EditorComponent's row cell
  Shared: a small PlaybackService in Uno/Services wrapping MediaElement lifecycle
    (single active player, stop-on-navigate) — one instance app-wide
```

**Key sequencing insight:** the undo journal (S3) and take table (S1) are both *persistence-first* changes. Land them before any UI polish, because every later feature writes through them and retrofitting a journal after users have edited is exactly the migration you don't want.

---

## 4. Dependencies and risks

| Risk | Impact | Mitigation |
|---|---|---|
| **Destructive `ClearProjectWavs` + `ReplaceScriptAsync` is load-bearing** — other code may assume wav filenames are `chunk_{id:D4}.wav` (ResultComponent does) | Take files break merge/export | Keep `chunk_{id:D4}.wav` as the *active* take's canonical path (copy/rename on take switch); take history lives in suffixed files. Mergers stay unchanged. |
| **Re-annotation invalidates the chunk↔WAV mapping** (ids shift) | Takes attach to wrong text | Take table keys on (ProjectId, chunk text hash), not just Id, so re-annotation can re-bind takes whose text is unchanged. This is the subtle one; get the hash key right early. |
| **Waveform compute cost** on 3,500 WAVs | Slow first open | Compute lazily per visible row + cache sidecar; envelope at render time is free (samples already in memory in BatchRenderer). |
| **MediaElement lifecycle in Reactor/Uno** — single-player discipline | Overlapping playback, leaked players | One PlaybackService, enforced stop on row unmount and navigation. Test on all Uno targets early; WinUI MediaElement behaves differently from Skia. |
| **Undo journal size** — 3,500-row JSON blobs × 10 ops | DB bloat | Store only *affected* rows per op; cap count + age; most ops (review) touch a subset. |
| **Sibling-thread collisions** — AnnotationStudio may want to own the review/diff surface | Duplicate or conflicting work | This doc deliberately keeps diff/undo in *existing* Script/Editor components as the v1 host; if AnnotationStudio lands a review surface first, S2/S3 become adapters into it. Flag this to the coordinator before building. |
| **Keyboard focus in a scrolling list (Reactor)** | Grading mode feels broken | Virtualize + explicitly manage focus; prototype A1 on 50 chunks before committing to 3,500. |

---

## 5. Recommended scope

### v1 (the "fix cheaply" milestone)
- **S1** per-chunk re-render with take history + A/B selector
- **S3** undo journal for annotation ops (land the persistence first, even if the UI button is crude)
- **S2** diff view for Review (and for re-generate), with manual-override protection
- **S4-lite** play button + waveform strip in Editor rows (no seek-drag yet; click-to-seek is v1.5)
- **A2** inline emotion/pause/speaker/instruct overrides

This is one coherent loop: *see it → listen → fix it → re-render just it → undo if I messed up.* Every piece is load-bearing for the others.

### v1.5 / v2
- **A1** keyboard grading mode (after the primitives stabilize)
- **A3** triage board (needs the Reviewed/Flagged columns from v1 to be useful)
- S4 full scrubbing/drag-seek, silence-detection badges

### Rejected (and why)
- **B2 selection-to-audio linkage** — fragile offset mapping across re-chunking for a problem the row list already solves. Revisit only if chunking quality complaints appear.
- **B1 full DAW timeline** — overlaps the Audacity export and the sibling SoundStage module; building it here forks the effort.
- **LLM auto-QA scoring pass** — token burn on large volumes for marginal yield over rules-based flags; keep only the rules half, folded into A3.
- **Real-time collaborative review / multi-user** — single-user desktop app; pure overhead.

---

*Brainstorm output only. No existing files were modified.*