# Brainstorm: Casting System Deep-Dive — Cast Editor, Voice Packs, Auto-Casting, Emotion Presets, Consistency Lint

**Thread:** brainstorm-cast-packs · 2026-12-21 · Brainstorm only, no code modified.
**Grounding read:** `CharacterVoiceResolver.cs`, `VoiceMap.cs`, `Emotion.cs`, `VoicesComponent.cs`, `TtsGateway.cs`, `TtsOptions.cs`, `TtsProviderSettings.cs`, `PersonaService.cs`, `NovelDbContext.cs`, `ProjectStore.cs`, `BatchRenderer.cs`, `engine/shim.py`, `ImageStudio/PromptBuilder.cs`.

---

## 1. Goal & Target User Story

**Goal:** Turn the flat "Characters & Voices" table into a real *casting* system: per-character casting records rich enough to survive a rewrite, shareable across projects and people (voice packs), auto-castable from character descriptions, emotionally expressive per voice, and self-checking (no two accidental characters sharing a voice).

**Target user story:**

> Priya is producing a 40-chapter light novel. She annotates the script, hits **Auto-Cast**, and gets a first-pass cast where each character has a distinct voice picked by description (age, gender, tone), auditioned on a one-line sample she can replay. She fixes two picks she dislikes in the **Cast editor**, which shows resolved voices and warns when two characters landed on the same one. She saves the result as a **voice pack** ("Seraphina Academy cast, v3") and reuses it when she starts Book 2 — same characters, zero re-casting. The pack also carries each character's **visual description**, so ImageStudio character sheets stay consistent with the audio she just cast.

The current system already does the plumbing half: alias chains (`VoiceMap`), per-character voice + reference wav (`CharacterVoiceResolver`), LLM persona generation → voice-design wav (`PersonaService` + `VoicesComponent.GeneratePersonasAsync`), and per-chunk emotion annotation (`ScriptRow.Emotion` × 12-emotion taxonomy in `Emotion.cs`). What's missing is everything *above* the plumbing: no editing surface beyond textboxes, no sharing, no auto-cast against a real voice catalog, no per-voice emotion tuning, and no safety net against duplicate assignments.

---

## 2. Feature Proposals (ranked by value/effort)

### F1. Cast Consistency Lint — ⭐ v1, top pick
**Value: high · Effort: low.**
Pure Core logic, zero new I/O, kills the single most embarrassing failure mode in a merged audiobook (two characters, same voice, listener can't tell who's talking).

- `CastLint` in Core: given resolved profiles, flag (a) two non-alias characters resolving to the same voice string, (b) two characters with the same non-empty `ReferenceWavPath`, (c) voice names not in the provider's known voice list (typo → silent fallback to `coral`/default), (d) alias cycles are already handled by `VoiceMap` (good), but a dangling `AliasOf` pointing at a deleted character is worth flagging.
- Severity model: *error* (same voice+ref wav = definitely wrong), *warning* (same voice, different ref wav = maybe intentional twins), *info* (unknown voice id).
- Surface: badges on the Cast list (reuse `StudioUI.Badge`) + a "Run lint" that blocks/warns before render in `BatchRenderer`-adjacent UI.
- Note the twins nuance: siblings/clones legitimately share voices — lint must allow an explicit "intentionally same voice" opt-in flag per character rather than being an unconditional blocker.

### F2. Voice Packs (import/export JSON) — ⭐ v1, top pick
**Value: high · Effort: low-medium.**
Series producers (the app's whole reason to exist) recast the same cast every book. Today the cast lives in a per-project SQLite table with a unique index on `(ProjectId, Name)` — nothing crosses project boundaries.

- **Schema (new file, versioned):**
  ```json
  {
    "voicePack": { "version": 1, "name": "Seraphina Academy", "author": "priya", "createdAtUtc": "..." },
    "provider": "elevenlabs",              // pack records the voice namespace it belongs to
    "characters": [
      { "name": "ELENA", "voice": "21m00Tcm4TlvDq8ikWAM", "aliasOf": null,
        "emotionProfile": { "angry": { "intensity": 0.9, "instruct": "sharp, clipped" }, "sad": { ... } },
        "visualDescription": "silver hair, teal eyes, academy uniform",
        "tags": ["protagonist", "female"] }
    ]
  }
  ```
- **Key design decision: packs ship mappings, not wav bytes.** `ReferenceWavPath` is an absolute local path — useless and privacy-leaky to share. v1 export includes the *design recipe* (`PersonaDescription` + `SampleText`) so the importer can re-run voice design locally, plus the voice id if one exists in the pack's provider namespace. A later v1.1 can embed base64 wavs (a 3-sec 24 kHz mono wav ≈ 150 KB; a 20-character pack ≈ 3 MB, fine for a file).
- Import = "merge into current project": match by name (case-insensitive, reuse resolver's comparer), create missing characters, optionally overwrite voice/emotion fields. Never touch `ScriptRow` data.
- **Storage:** app-level library folder (e.g. `%APPDATA%/AudioNovelify/voicepacks/*.json`), not the per-project DB — packs are user-global artifacts, same category as prompt files (`PromptFiles.cs` precedent).
- Cross-provider reality: a pack is only meaningful if the target project uses the same provider (`provider` field gates a confirmation dialog: "This pack was made for ElevenLabs; your project uses gpt-4o-mini-tts. Voice ids won't match — import persona descriptions only.").

### F3. Automatic Casting via voice catalog search + audition — ⭐ v1 (ElevenLabs path)
**Value: high · Effort: medium.**
"Generate Personas" today designs one wav per character and gives no choice. Better: rank real catalog voices against the persona, let the user audition.

- **ElevenLabs shared-voice library API exists and is perfect for this** — `GET /v2/voices` (list shared voices) supports filtering by category, gender, age, accent, language, locale, use-case, search term, and sorting by trending/popularity (verified against the API reference, 2026-12: https://elevenlabs.io/docs/api-reference/voices/voice-library/get-shared). Add `ListVoicesAsync(...)` to `TtsGateway` next to the existing `ListModelsAsync`, plus `SearchVoicesAsync(query)` for the free-text path.
- **Matching:** extend `PersonaService` to emit structured casting hints (`ageRange`, `gender`, `tone`, `accent`) alongside the prose description — one extra JSON field in the same LLM call, no new round-trip. Map hints → API filter params, then optional second LLM pass to rerank the top ~10 results by name/description fit.
- **Audition:** `SpeakAsync` with the candidate voice + the character's `SampleText` (already persisted). Cache audition wavs under `ProjectVoicesDir` keyed by voice id + sample hash.
- **Local sidecar:** no catalog exists. The honest fallback is *generate-and-shortlist*: design N=4 candidate voices from the description with varied seeds, let the user pick — which the sidecar `seed` parameter already supports. Don't pretend local parity is possible; label the modes distinctly in the UI.
- Keep it advisory: auto-cast *proposes*, the user confirms. A silent bulk re-cast is a trust killer.

### F4. Cast Editor (rich per-character editing) — ⭐ v1, but cheap version
**Value: high · Effort: low if scoped down.**
The current UI is a wall of textboxes; `ReferenceWavPath` is a raw path string, persona description is unvalidated free text. But resist the urge to build a full character sheet app — this thread's brief and the sibling ImageStudio thread overlap there.

- v1 scope: (a) inline **play button** per character that speaks `SampleText` with the resolved voice (one `SpeakAsync` call, huge UX win for a casting screen), (b) a **voice picker dropdown** fed by the F3 catalog list instead of a raw voice-id textbox, (c) lint badges from F1, (d) pack import/export buttons from F2.
- Explicitly *not* v1: a dedicated Cast workspace page with tabs. The existing `VoicesComponent` rows can carry everything; a page redesign belongs to a later UX pass.

### F5. Per-Character Emotion Presets — v1.5
**Value: medium-high · Effort: medium.**
The emotion pipeline is 80% built: annotation produces `ScriptRow.Emotion` from a validated 12-value taxonomy, `BatchRenderer` forwards it, and `TtsGateway` translates non-neutral emotions into instructions — but crudely (`$"Speak with {emotion} emotion."` for OpenAI-compat; **ElevenLabs ignores emotion entirely** today; sidecar receives `instruct` only when the annotator set it). "How angry does *this* voice sound" is the missing tuning layer.

- Model: per character, a map emotion → `{ intensity override, instruct override }`. Render-time resolution: `resolved.Instruct = characterPreset[chunk.Emotion]?.Instruct ?? chunk.Instruct ?? defaultTemplate(characterPreset, emotion)`.
- Keep the data shape tiny: `EmotionProfile` = dictionary on the character record (serialized as JSON in a new column or in the pack). Don't build an emotion *editor* UI for v1.5 — presets ship with voice packs and are edited as JSON or via a simple intensity slider list.
- Provider reality check, this is the whole risk: presets are only audible on instruction-following providers. OpenAI-compatible `gpt-4o-mini-tts` respects `instructions` (already gated by `SupportsOpenAiInstructions`); the sidecar passes `instruct` through; ElevenLabs needs voice-settings tuning (`stability` per emotion, e.g. lower stability for angry) or v3 audio tags — a per-provider adaptation table in `TtsGateway`, one small strategy class per provider. Presets that a provider can't express degrade to their neutral path, never error.

### F6. Shared Visual Description (Cast ↔ ImageStudio) — v2 (the contract is the v1 work)
**Value: medium · Effort: low now, coordination cost high.**
ImageStudio's `PromptBuilder` already consumes a `CharacterVisual(Name, VisualDescription)` shape and embeds descriptions *verbatim* for consistency — the sibling thread clearly wants a canonical character record. The Cast thread owns that record.

- Add `VisualDescription` to `CharacterRow` (and to the voice pack schema, above). One field, one editing box in the Cast editor, and ImageStudio reads it through a thin adapter.
- **Coordination risk is the story:** ImageStudio's `PromptBuilder` deliberately mirrors shapes "so this project never has to reference Core (avoids cross-thread build coupling)." The same discipline should apply in reverse: the cast thread adds the *column and the pack field*; whoever owns ImageStudio decides how it reads them. This brainstorm proposes the field, not the wiring.

### F7. Voice Gallery / audition library browser — reject for now
A browsable library of all saved audition wavs across projects. Sounds nice, but `ProjectVoicesDir` already organizes by project, packs (F2) carry the re-generation recipe, and F3's audition flow covers the "find a voice" need. This is a v3+ nice-to-have with no forcing function.

### F8. Auto re-cast drift detection ("voice consistency over time") — reject
Embedding-comparing rendered chunks to detect a voice drifting mid-book. Real research problem, wrong place: this app has a deterministic `seed` per voice today, and cross-provider voice drift isn't fixable by the app anyway. Skip.

### F9. Character age/gender → default-voice heuristics *without* catalog search — reject as standalone
Fuzzy "map ELENA to coral because she sounds young" rules baked into Core. Fragile, provider-specific, and strictly dominated by F3's catalog search when a provider is configured and by design-candidates locally. If F3 lands, this idea has no remaining value.

---

## 3. Architecture Sketch (mapped to existing projects)

```
Core (pure, no deps)
├─ CharacterVoiceResolver.cs   (existing; extend ResolvedVoice with Instruct/EmotionHint fields)
├─ VoiceMap.cs / Emotion.cs    (existing; unchanged)
├─ NEW CastLint.cs             — pure rules F1 over IEnumerable<CharacterVoiceProfile>-like input
├─ NEW VoicePack.cs            — pack record/schema + versioned JSON DTOs (System.Text.Json, no EF)
└─ NEW EmotionProfile.cs       — emotion → {Intensity?, Instruct?} record + pack (de)serialization

Gateway (I/O)
├─ TtsGateway.cs               (extend: ListVoicesAsync / SearchVoicesAsync via /v2/voices for
│                               ElevenLabs; seed-varied design candidates for sidecar; no-op for
│                               OpenAI-compat which has no catalog)
├─ PersonaService.cs           (extend prompt: emit structured casting hints {age,gender,tone,accent})
└─ NEW VoicePackStore.cs       — app-level JSON library: list/import/export/validate packs

Infrastructure (persistence)
├─ NovelDbContext.cs           (CharacterRow + columns: VisualDescription, EmotionProfileJson,
│                               SameVoiceGroupId?; migration via existing NovelDbInitializer pattern)
└─ ProjectStore.cs             (upsert/save paths carry new fields; SyncCharactersFromScript
                                unchanged)

UI (AudioNovelify.Uno — Reactor components)
└─ VoicesComponent.cs          (F4 cheap editor: audition play button, voice picker from
                                ListVoicesAsync, lint badges, pack import/export buttons;
                                new EmotionProfile editing deferred to v1.5)

Cross-project (CONTRACT ONLY — sibling threads own their modules)
├─ ImageStudio                 — reads VisualDescription; cast thread only adds the data field
└─ SoundStage                  — untouched by this topic
```

Design rules kept from the codebase's own conventions: Core stays pure (lint and pack logic are unit-testable like `CharacterVoiceResolverTests`); provider differences live behind `TtsProviderKind` switches in `TtsGateway`; cross-module shapes are mirrored records, never cross-referenced projects.

---

## 4. Dependencies & Risks

1. **Provider asymmetry is the core risk.** Emotion presets (F5) and voice search (F3) each behave completely differently per provider: catalog search is ElevenLabs-only, instruction-following is OpenAI-compat + sidecar-only, and the local sidecar (`engine/shim.py`) is still a **stub** (returns sine-wave tones, "Phase 1"). Every feature must degrade gracefully, and the UI must say which mode it's in. Do not build a "universal" abstraction that silently half-works.
2. **ElevenLabs API surface drift.** The shared-voice listing endpoint and its filter params were verified against the docs this week but are a third-party contract; wrap behind `ListVoicesAsync` so a version bump touches one method. Also: shared-voice usage counts against the API plan — auditioning 10 candidates per character costs real characters/money; cache auditions.
3. **Migration discipline.** New `CharacterRow` columns must follow the existing `NovelDbInitializer` `CREATE TABLE IF NOT EXISTS` pattern (or whatever ALTER strategy that file has settled on by implementation time) — sibling threads are also touching persistence for their modules; a broken migration blocks everyone. Sequence this after the current bug-fix wave lands.
4. **Cross-thread file collisions.** This design adds fields to files (`NovelDbContext.cs`, `CharacterRow`, `VoicesComponent.cs`) that sibling threads are actively editing. When implementation starts, rebase first; the pack/lint/resolver work is all *new files* and can proceed collision-free in the meantime.
5. **Pack format lock-in.** Ship `version: 1` and never mutate semantics of a version in place; additive-only per version, or a migration function per bump. Getting this wrong makes shared packs someone else's corruption bug.
6. **Persona prompt change is cheap but shared.** Extending `PersonaService`'s JSON contract (`{description, sample}` → adding hints) touches prompt files; `PromptFiles.cs` and AnnotationStudio's prompts are sibling territory — coordinate before editing prompt assets, or keep the new hints in a *second* small LLM call scoped to casting.

---

## 5. Recommended Scope

**v1 (one focused implementation pass):**
- F1 Cast lint (Core rules + badges + same-voice opt-in flag)
- F2 Voice packs (JSON schema, `VoicePackStore`, import/export UI — mappings + design recipes, no wav embedding yet)
- F3 Auto-cast for ElevenLabs (catalog search + audition) and seed-varied design candidates for sidecar; OpenAI-compat gets persona-design only, clearly labeled
- F4-cheap Cast editor upgrades (audition play, voice picker, lint badges)

**v1.5 (fast follow):**
- F5 Emotion presets: data model in packs + DB, render-time instruct resolution in `TtsGateway`, per-provider adaptation table, minimal editor

**v2:**
- F6 VisualDescription sharing with ImageStudio (needs coordination with the ImageStudio thread)
- Pack v1.1 with embedded wavs for offline portability

**Rejected:** F7 gallery, F8 drift detection, F9 heuristic voice mapping (reasons above).

The through-line: v1 makes casting *safe* (lint), *portable* (packs), and *fast* (auto-cast + audition) without touching the render pipeline; v1.5 makes it *expressive*; v2 makes it *shared with the visual side*.