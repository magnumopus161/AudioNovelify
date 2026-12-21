# Brainstorm: Vivid, Emotion-Aware Character Voices (Prosody Layer)

Date: 2026-12-21 · Thread: brainstorm-voice-prosody · Status: proposal (no code touched)

## 1. Goal & target user story

**Goal:** Make every rendered line sound *cast*, not read. A listener should hear a
character's personality (voice identity), their emotional state in that moment
(emotion rendering), and their energy level (intensity → prosody), without the user
hand-tuning anything per line.

**Target user story:** Linh, a Vietnamese light-novel translator, imports a 200-chapter
web novel. The app annotates speakers, emotions and intensity per chunk (this already
works). She casts 14 characters once — most by cloning a reference clip, a few from
descriptions — then hits Render. The output sounds like a radio drama, not a GPS voice.
When one line is off, she regenerates just that line from 3 audition takes and keeps the
best. Vietnamese dialogue renders cleanly; the narrator switches language per chapter.

### What the code already gives us (grounding)

- `Core/Emotion.cs` — 12-emotion taxonomy (neutral, happy, sad, angry, fear, surprise,
  disgust, shame, hope, tense, tender, mocking). Solid.
- `Core/ScriptChunk.cs` — carries `Emotion`, `Intensity` (0–1), `Instruct` per chunk.
  The data model for prosody is already there.
- `Gateway/LlmScriptAnnotator.cs` — LLM emits emotion + intensity + per-line instruct.
  **`Intensity` is currently a dead field**: nothing downstream reads it. Biggest
  single win available.
- `Gateway/TtsGateway.cs` — 3 provider paths:
  - `OpenAiCompatible`: sends `instructions` for `gpt-4o-mini-tts` (already maps
    non-neutral emotion → "Speak with {emotion} emotion." when `Instruct` is empty).
    Good emotion handling, but weak Vietnamese.
  - `ElevenLabs`: **emotion-blind**. Sends only `stability=0.5, similarity_boost=0.75`,
    hard-coded. Never passes style/exaggeration/speaker_boost, never uses `chunk.Instruct`.
    `Instruct` and `Intensity` are thrown away. Also no `seed`/continuity params.
  - `LocalSidecar`: POSTs `instruct`, `voice`, `seed`, `reference_wav` — the contract is
    already emotion- and clone-ready, but `engine/shim.py` is a stub that returns a
    440 Hz sine tone. The Python side is the empty half of the room.
- `Core/CharacterVoiceResolver.cs` + `VoiceMap.cs` — per-character voice + alias chains
  + `ReferenceWavPath` already flow into `BatchRenderer`. Per-character cloning hook
  exists end-to-end except in the engines.
- `Gateway/PersonaService.cs` — LLM already writes a voice description per speaker.
  Ready to feed ElevenLabs Voice Design and Qwen3-TTS VoiceDesign.

## 2. Engine reality check (verified Dec 2026, with sources)

| Engine | Emotion/instruct control | Vietnamese | Asian languages | Voice cloning | Notes |
|---|---|---|---|---|---|
| **EdgeTTS** (free, via sidecar) | ❌ none. No custom SSML — service only accepts Edge-generated SSML; only rate/volume/pitch knobs ([edge-tts README](https://github.com/rany2/edge-tts)) | ✅ `vi-VN` voices | ✅ broad locale coverage | ❌ | Free, reliable, flat delivery. Fallback tier only. |
| **Kokoro-82M** | ❌ no instruct path; StyleTTS2 architecture, speed knob only ([HF model card](https://huggingface.co/hexgrad/Kokoro-82M)) | ❌ v1.0 covers 8 langs (en + 7 others), no vi | ⚠️ ja/zh/zf exist | ❌ | 82M params, dirt cheap (~$0.06/hr audio), great English. Emotion-blind — same class of problem as EdgeTTS. |
| **Qwen3-TTS** (0.6B/1.7B, Apache, open) | ✅✅ natural-language instruct controls emotion, prosody, rate, timbre; voice *design*; **3-second voice clone** ([GitHub](https://github.com/QwenLM/Qwen3-TTS)) | ❌ **not in the 10 supported languages** (zh, en, ja, ko, de, fr, ru, pt, es, it) | ✅✅ best-in-class for ja/ko/zh incl. dialects | ✅ 3s clone, reusable prompts | The emotion-control winner. The alexandria shim already expects qwen-tts. |
| **Fun-CosyVoice 3.0** (0.5B, open) | ✅ instruct: emotions, speed, volume, dialects ([GitHub](https://github.com/FunAudioLLM/CosyVoice)) | ❌ not in its 9 languages | ✅ zh + 18 dialects, ja, ko | ✅ zero-shot cross-lingual | Strong alternative to Qwen3 for CJK; slightly less natural-language control. |
| **ElevenLabs** (cloud, multilingual_v2 → v3 GA / v4 "most emotive", Sep 2026) | ✅✅ best cloud emotion; voice settings + v3 audio tags ([blog](https://elevenlabs.io/blog)) | ✅ listed multilingual (70+ langs; Vietnamese is on the list — verify in-app per model) | ✅ | ✅ IVC + Voice Design (already wired) | Best *cloud* all-rounder incl. Vietnamese. Cost is the constraint. |
| **OpenAI gpt-4o-mini-tts** (already wired) | ✅ free-form `instructions` | ⚠️ "best-accent" approach; Vietnamese quality inconsistent | ⚠️ | ❌ (no clone) | Cheapest cloud emotion path; fine for EN/CN, mediocre for vi. |

**The uncomfortable truth:** the only engine with *both* real emotion control *and*
verified native Vietnamese today is **ElevenLabs**. The best open-weight emotion engines
(Qwen3-TTS, CosyVoice) don't do Vietnamese. So this is not an engine-shopping problem —
it's a **routing and intensity problem**: use the best engine each line deserves.

## 3. Feature proposals (ranked by value/effort)

### P1. Emotion → prosody translator (`EmotionProsodyMapper`, Core) ⭐ best value/effort
A pure-C# module mapping `(emotion, intensity)` → per-provider render directives:
- **ElevenLabs:** `style` (0–1) and `exaggeration` scale with intensity; stability drops
  with intensity (calm=0.7, tense=0.3); `speaker_boost` up for dramatic peaks. Currently
  all hard-coded — this alone upgrades every existing cloud render.
- **OpenAI:** richer instruction strings than today's one-liner: per-emotion templates
  ("crack slightly, breathy, slow the pacing…"), intensity-adjective mapping.
- **Sidecar:** structured `prosody: {speed, pitch_shift, energy, breathiness, rate}`
  block plus a composed instruct string; engines that can't do instruct consume the
  numeric knobs (edge-tts rate/pitch, Kokoro speed).
- Uses `chunk.Instruct` when the annotator supplied one (it overrides the template).

Zero new infra, all three providers improve at once. **Build this first.**

### P2. ElevenLabs emotion wiring + per-character voice settings
Fix the provider that's already paid for but emotion-blind: pass `style`/`exaggeration`
from P1, add `seed` (request-level determinism is supported per the TTS API docs), and
persist per-character voice settings (stability/speed) on `CharacterVoiceProfile`.
Small diff, immediate audible quality jump on the recommended cloud path.

### P3. Per-character cloning via sidecar reference wav (already 80% wired)
`ReferenceWavPath` already flows `CharacterVoiceResolver` → `BatchRenderer` → sidecar.
Complete it in the sidecar: **Qwen3-TTS-Base `generate_voice_clone`** with 3s reference
+ `create_voice_clone_prompt` for reuse (batch-friendly), or F5-TTS for non-CJK. This is
the flagship local feature: cast any character from a 3-second clip. For ElevenLabs,
persist the IVC/Professional voice ID per character instead of a wav.

### P4. Replace `engine/shim.py` stub with a real Qwen3-TTS engine
The shim is a sine-wave stub; `shim.py`'s own comments say Phase 2 delegates to
`app/`. Make the sidecar a **router over two backends**: `qwen3-tts` (instruct,
clone, design — the CJK/emotion workhorse) and `edge-tts` (free, Vietnamese, flat
delivery). Both speak the existing `/tts/speak` contract, so no .NET changes.
This is the largest effort here but the difference between "stub tone" and "product".

### P5. Per-chunk A/B audition workflow (UI)
For a selected chunk: generate 2–4 takes (different seeds, intensity variants, or
provider variants), play inline, "keep this take" writes the chosen wav path to the
chunk row; renderer reuses kept wavs and skips re-render (the `status != "done"` skip
logic already exists — extend it to `take` selection). Spend control: auditions are
capped per chunk (e.g. 3 takes × N flagged chunks only, never auto-run on whole books).

### P6. Vietnamese lane: edge-tts + cross-lingual fallback ⭐ the differentiator
No open emotion model does Vietnamese natively. Pragmatic answer:
- **vi chunks → edge-tts `vi-VN` voices** (free, correct tones/prosody, flat emotion),
  with P1 numeric knobs adding modest expressiveness.
- **Optional pro mode:** vi text → ElevenLabs multilingual (verify Vietnamese support
  per model in-app; docs are SSO-gated so mark as TODO-verify, not fact).
- **CJK books:** Qwen3-TTS/CosyVoice handle ja/ko/zh natively with full emotion —
  this is where local rendering will *beat* cloud.
Label the per-language capability honestly in the UI ("emotion: full / numeric-only /
voice-only") so users aren't surprised.

### P7. Language-aware render routing (`RenderRouter`, Gateway)
Rule: `language × emotion intensity × budget tier → provider`. Low intensity + vi →
edge-tts. High intensity + zh/ja/ko → Qwen3-TTS. Cloud tier → ElevenLabs everywhere.
Per-project budget cap (see sibling `brainstorm-cost-control.md`). Modest effort once
P1–P4 exist; it's what keeps cloud spend off narration that only needs a flat voice.

### P8. Voice-design-to-clone pipeline for characters without clips
`PersonaService` already writes descriptions. Chain: description → ElevenLabs Voice
Design (wired) or Qwen3-TTS VoiceDesign (sidecar) → freeze resulting wav as the
character's `ReferenceWavPath` → cloning backend for all lines. "Design a voice once,
then clone it cheaply forever." Rejected as a *training* idea (see below), embraced
as a prompting idea.

### P9. Emotion arc continuity (later)
ElevenLabs supports `previous_text`/`previous_request_ids` continuity params; batch
renderer processes chunks in order, so adjacent-same-speaker chunks can chain for
smoother scene transitions. Nice polish, provider-locked, do last.

### P10. LoRA per-character fine-tuning — **reject**
`LoraGateway`/`/lora/train` exist but: training data collection UX is heavy, quality
gains over 3s zero-shot cloning are marginal for audiobook use, and it's a support
nightmare (VRAM, epochs, failed jobs). The 0.6B/1.7B open models moved the floor so
high that fine-tuning stopped paying rent. Keep the endpoints dormant; don't invest.

**Also rejected:** SSML-style inline markup in novel text (annotation LLM already
produces structured emotion — freeform markup doubles the parsing surface); custom
XTTS-v2 backend (aging, Coqui licensing mess, Qwen3-TTS beats it on the same niche);
Kokoro as an *emotion* engine (it's a cheap flat engine at best — usable only as a
budget narrator tier, and edge-tts already covers free + more languages).

## 4. Architecture sketch (mapped to existing projects)

```
Core (pure, testable)
├─ EmotionProsodyMapper      ← NEW: (emotion, intensity, language) → RenderDirective
│                               {Style, Exaggeration, Stability, Speed, PitchShift,
│                                InstructTemplate, NumericKnobs}
├─ Emotion.cs / ScriptChunk  ← unchanged (Intensity finally gets used)
└─ CharacterVoiceProfile     ← + optional fields: VoiceSettingsJson, TakeWavPath

Gateway
├─ TtsGateway                ← ElevenLabs path consumes RenderDirective (no more
│                               hard-coded voice_settings); sidecar path POSTs
│                               prosody block + composed instruct
├─ RenderRouter (NEW, later) ← language × intensity × budget → provider selection
├─ BatchRenderer             ← unchanged core; audition takes = RenderJob with
│                               takeIndex + seed list; kept wavs skip re-render
└─ engine/shim.py (sidecar)  ← Phase 2: backend router
    ├─ /tts/speak            → qwen3 backend (instruct + clone + reuse prompts)
    │                         → edge backend (vi + free fallback, rate/pitch knobs)
    └─ /tts/voice-design     → qwen3 VoiceDesign → wav becomes reference for clone

Infrastructure
└─ NovelDbContext            ← ScriptRows: + TakeWavPath/TakeSeed; Characters:
                               + per-character voice settings blob

UI (Uno)
├─ Character casting page    ← per character: voice picker / clip upload (3s+) /
│                               design-from-description; "test in 3 emotions" button
├─ Chunk inspector           ← A/B audition strip (P5): play takes, keep one
└─ Language capability hints ← per-line badge: emotion full / numeric / voice-only
```

Contract discipline: the sidecar `/tts/speak` JSON gains **optional** fields
(`prosody`, `take_seed`, `language`) — additive, so the stub and the real engine can
coexist during migration. TtsGateway stays provider-switched; RenderRouter sits above
`SpeakAsync`, never inside it.

## 5. Dependencies & risks

- **Vietnamese support claims:** ElevenLabs docs are SSO-gated; Vietnamese is commonly
  listed for multilingual models but must be verified per model id in-app before we
  promise it. Edge-tts vi-VN voices are certain (public voice list). Treat "cloud vi"
  as *verify-then-ship*.
- **Hardware:** Qwen3-TTS 0.6B runs on 6–8 GB VRAM; 1.7B wants more. Detect at sidecar
  startup, degrade to edge backend on weak GPUs. Windows + CUDA setup is the usual
  support burden of any local path — ship a one-command installer, not a README.
- **Cost:** ElevenLabs v3/v4 tiers cost real money per M chars; a 200-chapter book can
  be a $50–200 cloud run. P7 routing + audition caps are the mitigation; see the
  sibling cost-control brainstorm.
- **Emotion over-acting:** instruct-driven TTS at intensity 1.0 can get theatrical.
  Default intensity → style curve should cap mid-range (0.4–0.6) and let users push.
- **Licensing:** Kokoro is Apache but trained partly on CC BY audio (model card);
  Qwen3-TTS weights license should be checked before shipping in a commercial app;
  edge-tts uses Microsoft's service (fine for personal use, gray for commercial
  redistribution — same risk the app already has).
- **Engine drift:** Qwen3-TTS shipped Jan 2026; APIs move fast. Pin versions in the
  sidecar; the additive JSON contract isolates .NET from sidecar churn.
- **Scope collision:** sibling threads own bug fixes and other modules; this doc
  proposes additive changes only (new Core module, optional sidecar fields, UI pages).

## 6. Recommended scope

**v1 (the smallest thing that makes renders dramatically better):**
1. P1 EmotionProsodyMapper (Core, pure, unit-testable)
2. P2 ElevenLabs style/exaggeration/stability wiring
3. P3 cloning via existing `ReferenceWavPath` plumbing (sidecar: qwen3 clone or F5)
4. P4 shim Phase-2 with qwen3 + edge backends (this also delivers P6's vi lane)
5. P8 design-to-clone for characters without clips (thin wrapper on existing endpoints)

**v1.5:** P5 A/B audition takes (UI), language capability badges.

**Later:** P7 render router with budget tiers, P9 continuity chaining.

**Never:** P10 LoRA training, custom SSML markup, Kokoro-as-emotion-engine.

## Sources

- [hexgrad/Kokoro-82M model card — HF](https://huggingface.co/hexgrad/Kokoro-82M): 8 languages, no instruct control, pricing.
- [QwenLM/Qwen3-TTS README — GitHub](https://github.com/QwenLM/Qwen3-TTS): 10 languages (no Vietnamese), instruct control, 3s voice clone, voice design, 0.6B/1.7B, streaming.
- [FunAudioLLM/CosyVoice README — GitHub](https://github.com/FunAudioLLM/CosyVoice): 9 languages + 18 zh dialects (no Vietnamese), instruct emotions/speed/volume, zero-shot cloning.
- [rany2/edge-tts README — GitHub](https://github.com/rany2/edge-tts): no custom SSML, rate/volume/pitch only, voice list incl. locales.
- [ElevenLabs blog](https://elevenlabs.io/blog): Eleven v4 "most emotive model" (Sep 28, 2026); Eleven v3 GA (Mar 31, 2026).
- [ElevenLabs TTS API reference](https://elevenlabs.io/docs/api-reference/text-to-speech/convert): request-level `seed`, `previous_text`/`next_request_ids` continuity, voice_settings override, per-request language hint.