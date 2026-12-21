# Brainstorm: AudioNovelify as a long-running series tool ("Story Intel")

Date: 2026-12-21 · Thread: brainstorm-story-intel · Status: proposal, no code touched.

## 1. Goal and target user story

**Goal.** Turn AudioNovelify from a per-book converter into a *series production system*: state
(characters, plot memory, pronunciation, timeline) lives above individual books, so book 7 of a
series annotates, voices, and renders with everything book 1..6 taught the tool. Quality should
compound with volume count instead of resetting per book.

**Target user story.** A light-novel audio producer runs a 12-volume series. Today each volume is
an independent `ProjectRow`: the LLM re-guesses speaker names ("Lan" vs "Lan-san" vs "the
sister"), mispronounces the same name three ways across volumes, and re-learns characters that
were canonized in volume 1. With Story Intel, the producer creates a **Series** once. Volume 2's
annotation prompt already carries volume 1's cast list, story-so-far memory, pronunciation
dict, and the timeline through the end of volume 1. A consistency pass flags that volume 3
invented a speaker "Guard Captain" who is probably the registry's "Captain Hara" before audio is
rendered. The finished book gets the series cover treatment, the same 2-second sting, and the
sponsor slot at a fixed position. The producer's real cost drops per book instead of staying flat.

**What exists to build on** (grounding, all read today):
- `src/AudioNovelify.Infrastructure/NovelDbContext.cs` — `ProjectRow`/`CharacterRow`/`ScriptRow` in SQLite; everything is keyed by `ProjectId`, no series level exists.
- `src/AudioNovelify.AnnotationStudio/SceneSummaryAccumulator.cs` — rolling `StorySoFar` (capped 1600 chars), previous-scene summary, `KnownCharacters` set. **In-memory only; `Reset()` throws it all away.** This is the single highest-leverage seam: it is already exactly the shape series memory needs, it just dies with the process.
- `src/AudioNovelify.AnnotationStudio/AnnotationPromptBuilder.cs` — `BuildUserPrompt` already accepts `storySoFar`, `previousSceneSummary`, `knownCharacters` slots. Filling those slots from persisted series state needs **no prompt-layer change at all**.
- `src/AudioNovelify.Core/CharacterVoiceResolver.cs` + `VoiceMap.cs` — alias chains per project; the natural per-series upgrade target.
- `src/AudioNovelify.SoundStage/MoodLibrary.cs` — licensing-safe manifest (CC0 or attribution required), mood/ambience/sfx tags, degrades to voice-only. Stings and ambience slots fit this manifest model.
- `src/AudioNovelify.Infrastructure/AudiobookExporter.cs` — chapter-marked M4B export already takes a chapter list with start times.

## 2. Feature proposals, ranked by value/effort

### Tier A — build first (high value, low effort)

**F1. Persist the rolling story memory per series.** ✅ Winner.
Seed a `SceneSummaryAccumulator` from a persisted `SeriesMemoryRow` (story-so-far text, last
scene summary, scene counter, per-volume summary index) before annotating volume N, and write it
back after each scene. Volume N+1 starts with a real "previously on…" instead of a cold start.
The class, the prompt slots, and the cap logic all already exist; this is mostly storage + wiring.
Value: direct annotation quality for volumes 2+ (speaker consistency, plot continuity in
`instruct`/emotion). Effort: small.

**F2. Character registry at series level, projects inheriting it.** ✅ Winner.
New `SeriesRow` + `SeriesCharacterRow` (name, canonical spelling, voice, alias chain, persona
description, reference wav path). `ProjectRow` gains nullable `SeriesId`; on project load, series
characters seed the project's `CharacterRow` set and the annotator's `knownCharacters`. Reuse
`VoiceMap`'s alias-chain logic as-is — it already resolves chains with cycle protection.
Value: kills the cross-volume name-fragmentation problem, which is the #1 quality bug in
multi-book productions and also the cheapest to fix structurally. Effort: small-medium
(schema + load path, no new concepts).

**F3. Pronunciation dictionary per series.** ✅ Winner.
`SeriesPronunciationRow` (surface form → spoken form, e.g. "Ainz" → "Ainz Ooal Gown" phonetic
hint). Injected into the annotator prompt as a "pronounce exactly like this" block AND applied
at TTS text-prep (the Gateway's `TtsGateway`/`TtsOptions` text path). The prompt side is free
(one more block in `BuildUserPrompt`-style composition); the TTS side needs a text-rewrite hook.
Value: high — mispronounced proper nouns are the complaint listeners actually leave reviews
about. Effort: small.

**F4. Reading-progress resume across volumes.** ✅ Winner, but scoped down.
Per-project resume already effectively exists (`ScriptRow.Status`: pending/error/done,
`ResetFailedToPendingAsync`). What's missing is the *series* view: a "continue series" action
that opens the next unrendered volume and jumps to the first pending chunk. That's a UI query
over existing state plus one button — not a new persistence model.
Value: medium-high for the producer's workflow; near-zero effort. Effort: small.

### Tier B — strong, but sequence after Tier A

**F5. Cross-volume consistency lint.** Lint pass after annotation, before render: collect
speakers and proper nouns from the new volume's script, diff against the series registry, and
flag (a) unknown speakers, (b) fuzzy near-matches ("Hara-senpai" vs "Captain Hara" via normalized
string similarity), (c) terms used with different spellings across volumes. Output is a review
queue in the UI, not auto-fixes. Value: high for big series, but it's a quality-of-life tool —
Tier A already prevents most of these mismatches at the source, so F5 is a safety net, not the
cure. Effort: medium (fuzzy matching needs care to avoid noise).

**F6. Per-volume timeline of events.** Store the per-scene summaries produced during annotation
(F1's index) as a timeline: `{volume, sceneIndex, summary, characters, location, mood}`. This
gives two things for free: a series bible view in the UI, and *retrospective* consistency checks
(volume 9 references a character who "died" in volume 4 — the timeline knows). Cheap to store
because the summaries already exist from F1; the value is mostly in the UI and lint. Effort:
small-medium.

**F7. Series branding: intro/outro sting from SoundStage.** A per-series manifest entry (sting
asset file, license metadata — reuse `MoodLibrary`'s licensing-safe rules verbatim) rendered at
book head/tail via `AudioMerger`, and series cover art stamped into the M4B chapters/metadata at
`AudiobookExporter`. The sting is basically one more `LibraryEntry` category; cover art rides
the existing ffmpeg metadata path. Value: visible product polish, low differentiation cost per
book. Effort: small-medium. Depends on F2 (branding hangs off a series).

**F8. Sponsor slot.** A per-series "ad slot" definition (position: pre-roll/mid-roll/post-roll,
asset, duration) inserted into the merged audio at export. Technically trivial with `AudioMerger`
(silence + file splice). The honest question is who asked for it: if the user's producer persona
monetizes, this is a retention feature; if not, it's shelf-ware. Kept in Tier B for that reason.
Effort: small.

### Tier C — rejected or deferred, with reasons

- **LLM-rewritten "canon compression" of the story-so-far block (instead of the current
  truncate-oldest-first cap).** Tempting, but it adds an LLM call to the hot loop, creates a
  second failure mode inside the sliding window, and the existing char-capped accumulation is
  deterministic and testable. Defer until F1's persisted memory shows the 1600-char cap is
  actually the binding constraint on real books.
- **Auto-merge duplicate characters across volumes.** Auto-merging is dangerous: "Lan" and "Lan"
  (the villain who shares the name) are a real pattern in long series. Flag, don't fuse — that's
  why F5 is a review queue.
- **Vector/semantic search over past volumes for annotation context.** Big infrastructure (embeddings,
  index lifecycle) for context that F1+F6's structured summaries already provide at novel length.
  Revisit only if series exceed ~20 volumes and summaries genuinely stop being enough.
- **Automatic pronunciation learning (TTS feedback loop).** Attractive, but pronunciation errors
  are cheaply fixed by a human dictating the dict (F3); automating the discovery phase is a
  research project, not a feature.
- **Series-level cross-volume batch rendering queue.** `RenderQueue`/`BatchRenderer` already
  handle job batching; wrapping them in a series loop is plumbing with little user-visible value
  until the per-book quality features exist. Later, trivially.

## 3. Architecture sketch (mapped to existing projects)

**Core (`AudioNovelify.Core`)** — new pure types, no dependencies added:
- `SeriesMemory` record: story-so-far text, last scene summary, scene count, pronunciation dict reference.
- `ConsistencyIssue` record: `{kind: unknown_speaker | near_match | spelling_drift, evidence, suggestion}`.
- Reuse `VoiceMap` for series-level alias chains (no change needed).

**Infrastructure (`AudioNovelify.Infrastructure`)** — schema is the bulk of the work:
- New tables in `NovelDbContext`: `SeriesRow`, `SeriesCharacterRow`, `SeriesPronunciationRow`, `SeriesMemoryRow`, `SeriesTimelineRow`, `SeriesBrandingRow`. `ProjectRow` gains nullable `SeriesId`.
- New `SeriesStore` (mirrors `ProjectStore`'s `SqliteStorageHelper.ExecuteWriteAsync` pattern).
- Extend `AudiobookExporter` chapter metadata with series title/branding fields (metadata only; ffmpeg path unchanged).

**Gateway (`AudioNovelify.Gateway`)** — thin:
- Annotation call sites pass series state into the existing `BuildUserPrompt` slots (storySoFar, previousSceneSummary, knownCharacters) plus one new pronunciation block; persist/restore `SceneSummaryAccumulator` state around the sliding-window loop.
- TTS text-prep hook applies the pronunciation dict rewrite.

**AnnotationStudio** — almost untouched:
- `SceneSummaryAccumulator` stays pure; add serialize/deserialize of its state (or a store interface Core defines) so Gateway can persist it. No prompt changes.

**SoundStage / VisualExport** — additive:
- `sting` tag category in the mood manifest for intro/outro assets (licensing rules unchanged).
- `AudioMixer`/`AudioMerger` splice point for sting + sponsor slot at book head/tail.

**Uno UI (`AudioNovelify.Uno`)**:
- `ProjectsComponent` grows a series grouping (projects nested under series, "continue series" button per F4).
- New `SeriesComponent`: cast registry editor, pronunciation dict editor, timeline view, branding picker, consistency-lint queue (F5/F6/F7).

## 4. Dependencies and risks

- **Sibling threads own the seams this touches.** AnnotationStudio (rolling annotator), SoundStage (manifest/mixer), VisualExport (ffmpeg), Infrastructure (schema). This design is additive to each, but the `NovelDbContext` schema change and the `SceneSummaryAccumulator` serialization are coordination points — land F2's schema and F1's serialize hooks with whoever owns those files, not around them.
- **Schema migration.** Adding `SeriesId` and six tables to an existing SQLite DB needs a migration path; the codebase uses a `NovelDbInitializer`/`SimpleDbContextFactory` — check whether migrations are already automated before assuming EF migrations tooling.
- **Memory drift.** Persisted story-so-far is written from LLM summaries; a bad summary silently poisons later volumes. Mitigation: keep per-volume raw summaries (F6 timeline) as the source of truth and treat the rolling block as a derived cache that can be rebuilt.
- **Pronunciation dict is a manual curation surface.** Empty dict = feature appears broken. Ship with "auto-seed suggestions from new proper nouns flagged during annotation" (a list to accept, not applied silently).
- **Lint false positives (F5)** will train users to ignore the queue. Ship with a threshold and a dismiss-with-memory button from day one.
- **Scope creep toward "wiki app".** The series bible UI is a means to better annotation, not a Notion clone. Every series UI surface should justify itself by what it feeds back into the prompt.

## 5. Recommended v1 scope vs later

**v1 ("Series Memory" release):** F1 + F2 + F3 + F4.
Persisted rolling memory, series character registry with inheritance, pronunciation dictionary, and the continue-series workflow. This is the compounding core: volumes 2+ get better annotation *and* better voices with zero extra producer effort. It also happens to be the cheapest possible version — every piece reuses an existing class, prompt slot, or store pattern.

**v1.5:** F6 timeline (falls out of F1's persistence) + F7 branding (sting + cover).
Both are cheap once v1's tables exist, and branding is what makes the producer *show* the series is one product.

**v2:** F5 consistency lint (after enough volume-to-volume data exists to tune false-positive rates) + F8 sponsor slot (only if the monetization persona is confirmed).

**Build order within v1:** F2 schema first (everything else hangs off `SeriesId`), then F1 (memory persistence), then F3 (dict), then F4 (UI surface). F1 and F3 can parallelize.