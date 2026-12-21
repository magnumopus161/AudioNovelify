# Brainstorm: Multilingual Audiobooks (Translation, Voice Mapping, Bilingual Mixing, Subtitles)

**Thread:** T3 3997939a · **Date:** 2026-12-21 · **Status:** proposal only — no code touched
**Grounding:** read-only pass over Core, Gateway, AnnotationStudio, SoundStage, VisualExport, and `engine\shim.py`.

---

## 1. Goal & Target User Story

**Goal:** let a user take a light novel in language A (e.g. Vietnamese or Chinese), translate it to
language B (e.g. English or Japanese) *without losing character consistency*, render it with a
voice pool appropriate to language B, optionally mix languages in one project (bilingual dialogue,
JP terms spoken in an EN narration), and export timed subtitles (SRT/ASS) alongside the merged
audio and the VisualExport video.

**User story (anchor):**
> "I have a 40-chapter Chinese web novel in `Novels/foo.txt`. I click Translate → English, get an
> editable translated script where '林月' is always *Lin Yue*, 'sanji' honorifics are either kept
> and glossed once or dropped per my policy. I render it in English with my existing cloned voices,
> and I get `foo.en.srt` plus the mixed wav and video, on one timeline."

**What the existing code already gives us (verified):**
- `ScriptChunk` (Core) is a plain record: `Id, Speaker, Text, Emotion, Intensity, Instruct, Status, PauseAfterMs` — no language field, but adding one is a clean extension, not a refactor.
- `LlmScriptAnnotator` (Gateway) already turns raw text → annotated chunk JSON via an OpenAI-compatible client; translation is structurally the *same* LLM step with a different prompt.
- `NovelSectionSplitter` (AnnotationStudio) already chunks by chapter headers in EN/VN/ZH under a token budget — the natural unit for chunked translation with a rolling character-name memory.
- `CharacterVoiceResolverInstance` (Core) resolves speaker → voice with aliases and per-character reference wavs — needs a per-locale dimension, not a rewrite.
- `TtsGateway` (Gateway) already dispatches three providers: OpenAI-compatible, ElevenLabs, LocalSidecar (`/tts/speak`, `/tts/voice-design`), with model discovery and per-chunk `instruct`.
- `Timeline.ComputeStarts` (Core) turns durations into absolute start times; `SoundStage.AudioMixer`/`DuckingEnvelope` mix placed wavs at 24 kHz mono; `VisualExport.SceneTimelineBuilder` consumes the same timeline for video. **Subtitles are a pure function of data we already have.**
- `engine\shim.py` is a stub sidecar (sine tone) delegating to an `alexandria-audiobook` env with **qwen-tts** — so the local engine slot is the right place for multilingual capability.

## 2. TTS Engine Research (verified 2026-12-21)

| Engine | Languages | Emotional/instruct control | Voice identity persistence | Fit for us |
|---|---|---|---|---|
| **Qwen3-TTS** (local, 0.6B/1.7B, Apache 2.0) | 10: zh, en, ja, ko, de, fr, ru, pt, es, it | ✅ natural-language `instruct` ("用特别愤怒的语气说"), 97 ms streaming | ✅ 3-s clone from 3 s reference; VoiceDesign model makes a character clip once, cloned forever | **Winner for local path.** Native ja/ko/zh — no romaji hacks for the big three. `language` param + `Auto`. |
| **ElevenLabs** (already integrated) | v3: 70+, v4: 90+ incl. ja/ko/zh/yue; multilingual_v2: 29 | ✅ v3/v4 audio tags | ✅ strongest cloning ecosystem; `language_code` per request; v4 explicitly good at language-switch consistency | **Winner for cloud path.** Zero new gateway work. |
| OpenAI `gpt-4o-mini-tts` (already integrated) | many, auto-detected | ✅ `instructions` field | ❌ fixed voice set only, no cloning | Fine for EN/narrator drafts; weak for JA/KO character work. Keep as budget fallback. |
| Kokoro (local, via OpenAI-compatible servers) | en + 7 others; **no ja/ko/zh-quality voices** | ❌ | weak | Reject as multilingual answer; fine for EN-only cheap rendering. |
| Piper (local) | per-language small models | ❌ | ❌ | Reject: robotic, no emotion channel — incompatible with our instruct pipeline. |

**Opinion:** don't build a fifth provider. The two integrated providers plus a Qwen3-TTS-backed
sidecar cover every language we care about. The local sidecar is where CJK actually gets good;
ElevenLabs is where polish and breadth live; OpenAI stays the fallback.

## 3. Feature Proposals (ranked by value/effort)

1. **Translation stage: `LlmScriptTranslator` (Core+Gateway).** Translate *annotated chunks* (post-annotation, speaker/emotion already resolved) rather than raw text, section-by-section via `NovelSectionSplitter`, carrying a rolling **character bible** (name↔translated name, pronouns, register). Emotion/intensity/instruct fields pass through untouched; only `Text` changes. Highest value, moderate effort — it's a new prompt + new gateway class, reusing the whole pipeline behind it.
2. **Character-name consistency + glossary memory.** The character bible is a JSON artifact per project: canonical name, target-language rendering, honorific policy, forbidden variants. Injected into every translation call; a cheap deterministic post-check flags chunks containing source-name substrings that survived translation. Reject the fancier alternative (embedding-based name alignment) as overkill for v1.
3. **Locale-aware voice resolution.** Add optional `Locale` to `TtsOptions` and a `VoiceProfile` per character per locale (`Characters` table: name, locale, voice, reference wav). `CharacterVoiceResolver` gains a locale parameter with fallback to the locale-less profile. This is the keystone: everything else routes through it. Effort is small because the resolver is already instance-based with a clean fallback chain.
4. **Honorable reject-by-default: romaji/kana reading aids.** A kana-annotation preprocessor for JP TTS is a solved problem *only if the engine is weak* (e.g. Kokoro/Piper). Qwen3-TTS and ElevenLabs v3/v4 both read kana natively. So: build it **only** for engines whose model card says no native kana, behind a per-voice `TextNormalization` hook; ship it in v1 only if the chosen local JP voice fails an A/B. Same story for CN pinyin — Qwen3-TTS is native. This is a rejected-for-v1 feature that the architecture keeps a slot for.
5. **Subtitle export (SRT/ASS) from `Timeline.ComputeStarts`.** Pure function: chunk start + measured wav duration + chunk text + speaker. SoundStage already measures every clip length; VisualExport already has the timeline. Write SRT (trivial) and ASS (styled: speaker colors, per-language fonts — Noto Sans JP/SC/KR selectable per script direction). Near-zero risk, immediate user-visible payoff for the video pipeline.
6. **Per-chunk language tagging + bilingual mixing.** Add `Lang` to `ScriptChunk` (default `null` = project language). The translator sets it when a chunk stays in source language (JP interjection, honorific term kept verbatim, mixed dialogue). `BatchRenderer` already batches by text length — group by `(voice, lang)` so the sidecar gets `language` hints and ElevenLabs gets `language_code`. Mixing itself is *already supported* by the timeline+mixer: different-language wavs placed at their starts just work. Effort: one field, one dispatch tweak, one prompt rule.
7. **Multilingual voice mapping UX (Uno UI).** A "Voices per language" editor: for each target locale, map every character to a voice; sidecar shows the 9 Qwen timbres with native-language badges, ElevenLabs shows the user's voice library filtered by supported language. Default policy: character keeps identity across locales (same cloned reference), except narrator which is per-locale.
8. **Translation review pass.** A cheap second LLM call (or the existing `LlmScriptReviewer` pattern) that diffs source vs translation for dropped dialogue lines and stray source-language fragments. Nice-to-have; the deterministic substring check in #2 covers 80% of it for free.
9. **Reject: automatic honorific *translation*.** Policies (keep / drop / gloss-once / localize to target-culture equivalent) belong in the character bible as a *rule the translator prompt follows*, not a post-processing engine. A standalone honorific engine is a rabbit hole with 5% of the value.
10. **Reject: per-language font/pronunciation dictionaries UI.** Defer indefinitely; the glossary in #2 plus native-script engines make user-maintained dictionaries mostly dead weight.

## 4. Architecture Sketch (mapped to existing projects)

```
Novel text (A)
   │  AnnotationStudio: NovelSectionSplitter            (unchanged)
   ▼
Gateway: LlmScriptAnnotator → ScriptChunk[]              (unchanged)
   │
   ├─ NEW  Gateway: LlmScriptTranslator
   │        input:  ScriptChunk[] + CharacterBible (JSON: names, honorific policy)
   │        output: ScriptChunk[] with localized Text + Lang tag
   │        reuses ILlmCompletionClient; one call per NovelSection,
   │        bible updated from each response (name-extraction pass)
   ▼
Infrastructure: ScriptRows + new columns: Lang TEXT, TranslationOf INTEGER (source chunk id)
                Characters table: + Locale, + per-locale Voice/ReferenceWavPath
   ▼
Core: CharacterVoiceResolver(speaker, locale) → ResolvedVoice   (extend, keep fallback chain)
      Timeline.ComputeStarts                                  (unchanged)
   ▼
Gateway: BatchRenderer → TtsGateway.SpeakAsync(chunk, options with Locale)
   │     • LocalSidecar: POST /tts/speak {text, language, ...}  → sidecar maps language →
   │       Qwen3-TTS (native ja/ko/zh/en/…), speaker = cloned-ref or Qwen timbre name
   │     • ElevenLabs:   model_id + language_code per request; v4 for polish
   │     • OpenAI:       fallback, instructions unchanged
   ▼
SoundStage: AudioMixer  (unchanged — language mixing is just placement)
   ├─ NEW  Core: SubtitleWriter → SRT / ASS from (starts, durations, chunks, speakers)
   ▼
VisualExport: VideoExportService + FfmpegCommandBuilder (add -i subtitles / -vf ass filter)
```

Sidecar (`engine\shim.py`, owned by the alexandria env): `/tts/speak` gains an optional `language`
field; Phase 2 delegates to `qwen-tts`' `generate_custom_voice` / `generate_voice_clone` with
`language=` set explicitly and `instruct=` fed from the existing `Instruct` field (Qwen3-TTS
consumes free-form instruct strings — the emotion taxonomy maps directly).

**What does NOT change:** the render pipeline, the mixer, the emotion taxonomy, the LLM
annotation prompt. Translation is a stage *before* rendering, and every downstream consumer
(renderer, mixer, subtitles, video) is language-blind by construction.

## 5. Dependencies & Risks

- **Dependency:** the sidecar's Phase-2 real engine (currently a sine-tone stub). Multilingual local TTS is blocked on `alexandria-audiobook`'s qwen-tts integration landing. Cloud path (ElevenLabs) is unblocked today.
- **Risk — translation drift:** character names mutating across 40 chapters is the #1 complaint about LLM translation. Mitigation is #2 (bible + deterministic check), not a bigger prompt. Test with a fixture book.
- **Risk — emotion taxonomies don't port:** some instruct strings ("sardonic") translate awkwardly into ja/ko TTS. Keep instruct in the *source* language for the sidecar (Qwen3-TTS handles CN/EN instructs on JP text fine per its docs) — do not translate instructs in v1.
- **Risk — ElevenLabs cost:** a 40-chapter novel re-rendered per locale is real money. The existing "don't re-render done chunks" rule in `BatchRenderer` must key on `(chunk, locale)` not chunk id, or every new locale silently skips everything. Flag this to whoever touches BatchRenderer.
- **Risk — schema migration:** `NovelDbInitializer` does additive `ALTER TABLE ... ADD COLUMN` migrations already; adding `Lang`/locale columns follows that pattern. Low risk but it's a shared file — coordinate with the bug-fix threads.
- **Risk — ASS fonts:** styled subtitles need CJK fonts present on the render machine; fall back to plain SRT when the font probe fails.
- **Cross-thread note:** VisualExport thread owns `FfmpegCommandBuilder`; subtitle muxing touches it. Propose the hook, don't build it here.

## 6. Recommended v1 vs Later

**v1 (the smallest thing that's genuinely multilingual):**
- `LlmScriptTranslator` + character bible + deterministic stray-name check (#1, #2)
- Locale field on chunk/voice resolution; sidecar `language` passthrough (#3, #6)
- SRT export from the existing timeline (#5)
- ElevenLabs `language_code` routing (works today, no sidecar dependency)

**v1.5:** ASS with speaker colors and per-language fonts; translation review pass (#8); the
per-locale voice-mapping editor in Uno UI (#7).

**Later / conditional:** kana/pinyin normalization aids (#4, only if a chosen engine proves weak),
honorific localization beyond policy rules (#9), pronunciation dictionaries (#10), auto language
detection for already-mixed input text.

---
*Sources: QwenLM/Qwen3-TTS README (github.com/QwenLM/Qwen3-TTS, 2026-12-21); ElevenLabs model docs
(elevenlabs.io/docs/models, 2026-12-21). Code references: src\AudioNovelify.Core\{ScriptChunk,
CharacterVoiceResolver, Timeline, VoiceMap}.cs; src\AudioNovelify.Gateway\{TtsGateway,
BatchRenderer, LlmScriptAnnotator}.cs; src\AudioNovelify.AnnotationStudio\NovelSectionSplitter.cs;
src\AudioNovelify.SoundStage\{AudioMixer, DuckingEnvelope}.cs; engine\shim.py.*