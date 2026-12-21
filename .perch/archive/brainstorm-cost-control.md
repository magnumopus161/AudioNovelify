# Brainstorm: Making AudioNovelify Cheap to Run — Cloud Cost Management + Local-First Option

*Brainstorm thread output, 2026-12-21. Read-only research: no existing files were modified.*

---

## 1. Goal and Target User Story

**Goal:** A user should be able to turn a 300k-word novel into a multi-voice audiobook without a bill-shaped surprise, and — for privacy purists or power users on slow metered connections — without paying anything at all.

**User story:**

> "As a hobbyist producing long light-novel audiobooks, I want AudioNovelify to tell me what each render will cost *before* I start, respect a spend cap I set once, and never re-pay for text I've already annotated or spoken. If I own a decent GPU, I want a 'free mode' where annotation, TTS, and cover images all run locally and the app just works."

**Where the money actually goes today** (grounded in the code):

| Cost center | Code path | Notes |
|---|---|---|
| LLM annotation | `LlmScriptAnnotator.AnnotateAsync` via `LlmGateway.CompleteAsync` | One call per `NovelSection` (~3k tokens each, `NovelSectionSplitter.DefaultTokenBudget = 3000`). A 300k-word book ≈ 80–100 sections ≈ 300k+ input tokens. **No cache — re-annotating after any edit re-pays everything.** |
| LLM review / persona generation | `LlmScriptReviewer`, `PersonaService` | Secondary, but same unbounded pattern. |
| Cloud TTS | `TtsGateway` (OpenAI-compatible `gpt-4o-mini-tts` default, or ElevenLabs `eleven_multilingual_v2`) | Charged **per character** on ElevenLabs (~$0.10–0.30/1k chars depending on tier) and per minute on OpenAI. A full novel is easily 500k–1M characters. **This is the biggest line item by far.** No chunk cache — `BatchRenderer` re-synthesizes any chunk whose status isn't done, but a failed re-render or provider switch re-pays. |
| Image generation (ImageStudio sibling thread) | Planned; LoraGateway already hits a local sidecar | ComfyUI local is free; cloud image APIs are per-image. Needs a hash cache from day one. |
| CLI providers | Codex / OpenCode / Antigravity via `LlmGateway` | Already near-zero marginal cost if the user has subscriptions — an underused cost lever. |

**Key insight:** the app already has a "free mode" skeleton — `ConfigurationStore` defaults the LLM endpoint to `http://localhost:1234/v1` (LM Studio/Ollama-compatible), and TTS already supports `LocalSidecar` at `127.0.0.1:4200`. What's missing is (a) knowing what things cost, (b) refusing to re-pay, and (c) making the local path a first-class, tested option instead of an accident of defaults.

---

## 2. Feature Proposals (ranked by value/effort)

### P1 — Content-addressed caches for everything repeatable ⭐ WINNER
**Effort: M · Value: Very high.** The single biggest cost lever: the marginal cost of a re-render should be *zero* for unchanged content.
- **Annotation cache:** key = SHA-256(normalized section text + prompt file hash + model id + temperature). Store `List<ScriptChunk>` JSON in a `cache/annotations/` folder beside the project, indexed in a new `AnnotationCacheEntry` EF table. A re-annotate of a 300k-word book after editing chapter 40 re-pays 1 section instead of 100.
- **TTS chunk cache:** key = SHA-256(chunk text + speaker + emotion + intensity + instruct + voice + provider + model + speed). Store the WAV path in a new `TtsCacheEntry` table; `BatchRenderer` links/copies instead of calling `TtsGateway.SpeakAsync`. `ScriptRow.Status` already tracks done/pending — this generalizes it to cross-project, cross-render reuse.
- **Image hash cache:** when the ImageStudio/VisualExport threads land, key = SHA-256(prompt + character descriptor + seed + model). Same pattern.
- Rejected alternative: caching inside the DB blobs. Files + metadata table is cheaper to inspect, prune, and share across projects.

### P2 — Pre-render cost estimator ⭐ WINNER
**Effort: S · Value: Very high.** All inputs already exist: `NovelSectionSplitter.EstimateTokens` (already handles Latin/Vietnamese/CJK), `ScriptRow.Text` lengths, and the voice map.
- Before "Annotate" and before "Render": compute sections × est. tokens in/out for the selected model's price sheet, and total TTS characters × provider price-per-char/minute. Show a one-line estimate: *"~2.4M tokens ≈ $1.80 · ~780k TTS chars ≈ $4.30 (ElevenLabs) or ≈ $2.30 (OpenAI TTS) · or $0 local."*
- Ship a small built-in price table (`PricingTable.cs`: model/provider → $/1M in, $/1M out, $/1k chars) plus a user-editable override JSON. Mark estimates as estimates — the splitter's heuristic tokenizer is ±20%.
- Capture **actual** usage from OpenAI-compatible responses (`usage.prompt_tokens`/`completion_tokens` are returned by any Ollama/LM Studio/vLLM server too) and show estimated-vs-actual per project. This is the feedback loop that makes P3's caps meaningful.

### P3 — Spend caps and budget warnings ⭐ WINNER
**Effort: S · Value: High (trust).** Cheap to build once P2 exists.
- `BudgetSettings` in `ConfigurationStore` (already DPAPI-safe and JSON-serialized): `MonthlyCapUsd`, `WarnAtPercent` (default 80%), `BlockAtCap` (bool).
- A `SpendLedger` EF table (timestamp, provider, model, kind=annotation/tts/image, est-or-actual tokens/chars, cost). Every gateway call records an entry; the estimator sums the current month against the cap.
- Behavior: warn banner in the Uno UI at threshold; at cap, either block (cloud providers) or offer one-click "switch to local for the remainder" (P4). **Never silently spend** — a silent cap is worse than no cap.
- Rejected: per-project caps as v1. Monthly global cap covers the actual fear ("my API bill"); per-project can wait until the ledger exists.

### P4 — One-click "Free Mode" (local-first pipeline profile) ⭐ WINNER
**Effort: M · Value: Very high for the target user; the headline feature.**
- A named provider profile system: `PipelineProfile { Name, LlmSettings, TtsSettings, ImageSettings }` with built-ins **Cloud**, **Hybrid** (cloud LLM annotation, local TTS sidecar — already the cheapest sane mix), and **Full-Local** (Ollama-compatible `http://localhost:11434/v1` + sidecar TTS + ComfyUI images).
- `ConfigurationStore` already speaks `openai` + `localhost:1234/v1`; generalize it to store profile selections. Setup UI gets a "Cost profile" dropdown with the quality/cost matrix shown inline (below).
- Preflight check per profile: Ollama reachable? model pulled? sidecar `/health` OK? ComfyUI `/prompt` reachable? Fail with a *specific* fix ("run `ollama pull qwen2.5:14b`") instead of a timeout.

**Quality/cost matrix (ship this in the Setup UI):**

| Profile | Annotation quality | TTS quality | Marginal cost / book | Hardware needed |
|---|---|---|---|---|
| Cloud (gpt-4o-class + ElevenLabs) | Excellent | Excellent | ~$10–40 | None |
| Cloud-lite (gpt-4o-mini + OpenAI TTS) | Good | Good | ~$2–5 | None |
| Hybrid (cheap/local LLM + ElevenLabs) | Good | Excellent | ~$5–15 | None |
| **Full-local (Ollama 14B+ + sidecar + ComfyUI)** | Acceptable→Good | Good | **$0** | 12–16GB VRAM, ~30 min setup |
| Full-local CPU-only | Acceptable, slow | OK | $0 + days | Any machine, patience |

### P5 — Annotation pipeline cost-shapers
**Effort: M · Value: High.** Annotation is the token hog; make the token count a feature.
- **Cheap-model-first ladder:** annotate with a cheap/fast model (local 7–14B, or gpt-4o-mini-class), then run the existing `LlmScriptReviewer` as the quality gate and only escalate flagged sections to the expensive model. Review-then-escalate typically re-pays 5–15% of sections at premium prices.
- **Prompt-shrink pass:** the annotator currently re-sends `userPromptTemplate + bookText` wholesale. Audit the prompt files (`PromptFiles.cs`) for verbosity; system prompts should be short and the scene-summary accumulator (`SceneSummaryAccumulator`) should carry context instead of raw re-quoting.
- **Cache-aware resume:** annotation walks sections; skip cached ones (falls out of P1). Show "62/100 sections cached — est. $0.35 remaining."

### P6 — Batch rendering windows
**Effort: S · Value: Medium.**
- A "Render window" setting (e.g. start daily at 02:00, or only when on AC + unmetered network flag). `RenderQueue`/`BatchRenderer` already consume jobs; gate the dequeue on the window.
- Honest caveat: **this is not a discount today.** No major TTS API has an off-peak batch tier; the value is (a) not burning the user's daytime attention, (b) fitting overnight windows into flat-rate local runs, (c) future-proofing for a batch API. Ship it as a scheduler, not as a cost claim. Rejected: "batch = cheaper tier" as a headline — it would be a fabricated feature.

### P7 — GPU/CPU fallback and graceful degradation
**Effort: M · Value: Medium-high (robustness).**
- Detection: `nvidia-smi` probe (or CUDA availability via the sidecar) at startup; cache the result.
- Rules: local LLM profile on a CPU-only box → auto-suggest a smaller model tier (14B → 7B → 3B) with an explicit quality warning; sidecar TTS on CPU → reduce worker count in `BatchRenderer` (`maxWorkers` parameter already exists) and warn about RTF > 1; cloud TTS unreachable → offer cached-WAV reuse and queue-resume instead of failing the render (ties into P1: a failed 90% render resumes from cache for free).
- Never auto-switch profiles behind the user's back; propose the switch, one click to accept (ties into P3/P4).

### P8 — Per-project cost report / ledger view
**Effort: S · Value: Medium.** A tab in the Uno UI showing the `SpendLedger` grouped by project/provider/month with cache-hit savings ("this render reused 812 cached chunks — saved ≈ $2.90"). Cheap to build on P1+P3, and it's the visible proof the cost story works. Good marketing screenshot.

### P9 — Rejected ideas (with reasons)
- **Local Whisper-style alignment / forced alignment to cut TTS retries:** out of scope; retries are a small fraction of spend and the annotator/reviewer already covers quality.
- **Streaming LLM responses for cost:** no cost effect, big plumbing change. Rejected.
- **User-supplied arbitrary price scrapers:** pricing pages change and break silently; a static table + manual override is honest and maintainable. Rejected auto-scraping.
- **Auto-downgrade mid-render when the cap is hit:** silent quality changes during a render produce half-cloud, half-local audiobooks with mismatched voices. Warn and pause instead. Rejected.
- **Prompt caching via provider features (Anthropic/OpenAI prefix caching):** provider-specific, small win versus P1's content cache which works everywhere including Ollama. Defer.

---

## 3. Architecture Sketch (mapped onto existing projects)

```
┌─ AudioNovelify.Core ─────────────────────────────────────────────┐
│ PricingTable.cs (NEW)      model/provider → $/token, $/char       │
│ CostEstimate.cs (NEW)      record: tokensIn/Out, chars, usd, tier │
│ CostKind enum (NEW)        Annotation | Tts | Image | Review      │
└───────────────────────────────────────────────────────────────────┘
┌─ AudioNovelify.Gateway ───────────────────────────────────────────┐
│ LlmGateway: after each CompleteAsync → capture usage from         │
│   response (OpenAI-compatible `usage` field; est. fallback for    │
│   CLI providers) → raise UsageRecorded event.                     │
│ TtsGateway: same for chars; content-hash cache lookup before the │
│   HTTP call (SpeakAsync becomes cache-aware wrapper).             │
│ AnnotationCache.cs (NEW)   section-hash → cached ScriptChunk JSON │
│ PipelineProfile.cs (NEW)   Cloud/Hybrid/FullLocal named profiles  │
│ LocalProbe.cs (NEW)        Ollama /v1/models, sidecar /health,    │
│   ComfyUI reachability, nvidia-smi GPU detect                     │
└───────────────────────────────────────────────────────────────────┘
┌─ AudioNovelify.Infrastructure ────────────────────────────────────┐
│ NovelDbContext (EXTEND): + SpendLedgerRow, TtsCacheEntryRow,      │
│   AnnotationCacheEntryRow  (new tables; no schema conflicts with  │
│   sibling threads if added via a separate DbContext or migration  │
│   guarded by NovelDbInitializer)                                  │
│ CostStore.cs (NEW)         ledger append/sum/prune                │
└───────────────────────────────────────────────────────────────────┘
┌─ AudioNovelify.UI ────────────────────────────────────────────────┐
│ ConfigurationStore (EXTEND): BudgetSettings + ProfileName fields  │
│ SpendGuard.cs (NEW)        cap check → Warn/Block/LocalFallback   │
│ PromptService (EXTEND):    show estimate before Annotate/Render   │
└───────────────────────────────────────────────────────────────────┘
┌─ AudioNovelify.Uno ───────────────────────────────────────────────┐
│ SetupComponent: cost-profile dropdown + quality/cost matrix       │
│ ProjectsComponent: spend banner, cache-hit stats, render window  │
└───────────────────────────────────────────────────────────────────┘
```

**Integration notes:**
- The cache lookup belongs *inside* `TtsGateway`/the annotator call sites, not in `BatchRenderer`, so every consumer (batch render, single-chunk preview, voice-design) benefits.
- `ScriptRow.Status` already models done/pending; the TTS cache generalizes it to "done *somewhere*" — keep `ScriptRow` as project truth, cache as a content-addressed side table.
- The sibling ImageStudio/VisualExport threads should adopt the same `SpendLedger` + hash-cache contract; specify it as a shared interface in Core so their threads can implement against it without touching Gateway internals.
- DB migrations: sibling threads are actively fixing bugs — add cost tables in a **separate** `CostDbContext` (same SQLite file, `SqliteStorageHelper` already exists) to avoid migration collisions.

---

## 4. Dependencies and Risks

1. **Price-table rot.** Model prices change quarterly. *Mitigation:* static table versioned in-repo, manual-override JSON, and actual-usage capture so estimates self-correct per call. Never present stale prices as exact.
2. **Tokenizer estimation drift.** `EstimateTokens` is a heuristic (±20%). *Mitigation:* label estimates as estimates; prefer actual `usage` fields once available; Ollama/LM Studio/vLLM all return usage, so local mode is more accurate than cloud mode. Funny but true.
3. **Cache invalidation correctness.** A wrong cache key (e.g. ignoring `intensity` or the voice mapping) silently serves stale audio. *Mitigation:* include every influencing field in the hash; version the hash schema (`cache-v1:`); add a "invalidate project cache" button.
4. **EF migration collisions with sibling threads.** Four threads are touching this solution. *Mitigation:* separate `CostDbContext` + new tables only; coordinate table names (`cost_*`, `cache_*`) before landing.
5. **Local-model quality gap.** Small local models mangle JSON (the annotator hard-fails on bad JSON today — `LlmScriptAnnotator` throws). *Mitigation:* structured-output/JSON-mode where supported, retry-with-repair loop (already partially covered by `LlmJsonHelper`), and the reviewer-escalation path from P5.
6. **Sidecar/ComfyUI availability.** GPU driver issues, port conflicts, half-installed Ollama. *Mitigation:* `LocalProbe` preflight with actionable messages; profiles fail loudly at setup, not mid-render.
7. **Cap enforcement honesty.** Estimator-based caps can be exceeded by in-flight jobs. Document it: the cap is a gate on *new* calls, and the ledger shows actuals. Overpromising a hard dollar cap would be a lie.
8. **Scope creep into ImageStudio.** Image cost work belongs to that thread; this brainstorm only defines the shared ledger/cache contract.

---

## 5. Recommended v1 Scope vs Later

**v1 (the "no surprises" release):**
1. **P1 caches** — annotation cache + TTS chunk cache (the money saver).
2. **P2 estimator** — pre-render cost line + price table + actual-usage capture.
3. **P3 caps** — monthly budget, warn at 80%, block-or-offer-local at cap.
4. **P4 Free Mode profile** — Cloud/Hybrid/FullLocal dropdown + preflight probe + quality/cost matrix in Setup.

These four compose cleanly: estimator feeds caps, caps trigger the local profile, caches make local mode instant on re-runs.

**Later (v2+):**
- P5 review-then-escalate ladder and prompt-shrink pass (needs v1's usage data to tune).
- P7 GPU/CPU auto-suggestion with model-tier fallback.
- P6 render-window scheduler (value is convenience, not dollars — schedule it when users ask).
- P8 cost report tab (trivial once the ledger exists; polish item).
- Provider-native prompt caching; per-project budgets; ComfyUI-specific image cost tuning with the ImageStudio thread.

**Opinionated bottom line:** TTS is the budget item, annotation is the token item, and *re-payment* is the enemy. Cache first, estimate second, cap third, local fourth — in that order, and the app is cheap to run whether the user has a GPU or a credit card.