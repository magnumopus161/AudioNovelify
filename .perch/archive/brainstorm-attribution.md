# Brainstorm: deterministic novel-to-dialogue parser (`NovelScriptParser`)

Date: 2026-12-21. Brainstorm thread — read-only investigation, no code touched.
Companion doc: `.perch/analysis-annotation.md` (chunked scene pipeline design).

## 1. Goal and target user story

**Goal.** A pure, deterministic (zero-LLM, zero-IO) parser in Core that turns raw
novel text into speaker-attributed `ScriptChunk` lines — quotation segmentation,
narration/dialogue split, dialogue-tag extraction, speaker-name resolution against
the character cast — so the LLM stops being a *hard dependency* of annotation.

**Why now.** Today `ScriptComponent.GenerateAsync`
(src/AudioNovelify.Uno/Components/ScriptComponent.cs:90-104) sends the **entire book**
to `LlmScriptAnnotator` in one prompt. `.perch/analysis-annotation.md` §2 shows this
breaks on context-window overflow, output-token ceilings, quality decay, and
all-or-nothing failures. Meanwhile the *speaker attribution* half of that task is
mechanical: novels mark speech with quotation punctuation, and speakers are named in
adjacent text. Only *emotion/intensity/instruct* genuinely need a model.

**Target user story.** As a user annotating a 200-chapter Vietnamese web novel:
I click *Generate Annotated Script*; the app parses locally in ~2 seconds and produces
`NARRATOR` prose lines plus dialogue lines attributed to cast members ("Lan", "Minh")
with `Status="pending"` and confidence; only the low-confidence lines are escalated to
the LLM (batched, per-section, cheap); emotion annotation then decorates an already
correct skeleton instead of inventing one. If I'm offline or broke, the deterministic
script still renders — a neutral-voice audiobook beats a failed job.

## 2. Feature proposals (ranked by value/effort)

### P1 — Quote-span segmentation across VN/JA/ZH/EN quote systems [value: very high / effort: low]
A quote-pair scanner that walks the text and extracts every balanced quoted span with
its kind. Quote systems to support (this is where "support CJK" actually lives):

| Script | Open | Close | Notes |
|---|---|---|---|
| EN straight | `"` | `"` | ambiguous by position: open when previous char is start/whitespace/open-punct |
| EN curly | `“` (U+201C) | `”` (U+201D) | unambiguous |
| EN single | `‘`/`'` | `’`/`'` | **nested** dialogue inside double quotes |
| JA | `「」` | `『』` | `『』` = nested inside `「」` |
| ZH simplified | `“”` | `‘’` | `‘’` nested |
| ZH traditional | `「」` | `『』` | same as JA |
| VN | `"` straight or curly | same | straight-quote disambiguation by adjacency: `“` when preceded by start/whitespace/`([{—`, `”` otherwise |
| RU/Guillemets (bonus) | `«` | `»` | cheap to add, same pairing machinery |

Implementation: a small stack machine, not regex — regex can't balance nesting or
handle the straight-quote ambiguity. Rules: (a) a closer closes the innermost still-open
quote of the same kind; (b) `『』` always nests one deeper than `「」`; (c) unpaired
openers get closed at paragraph end and the span flagged low-confidence. Deterministic,
unit-testable, no libraries. Core has zero package dependencies today — keep it that way.

### P2 — Dialogue-tag extraction with per-locale pattern tables [value: very high / effort: medium]
Given a quote span, decide *who said it* from the tag adjacent to the quote
(before, after, or both). Pattern tables (each entry: regex + capture group + position):

- **EN**: `([A-Z][\w']+(?:\s+[A-Z][\w']+)*) (said|asked|replied|answered|whispered|shouted|murmured|groaned|sighed|muttered|exclaimed|snapped|continued|added) ` / trailing `, he said`, `she said`, `they said`, and pronoun-only tags (`, he said` / `, she said` / `he asked`).
- **VI**: leading `"…",` + `[Name] (nói|bảo| questioning|hỏi|rất lớn tiếng nói|thì thầm|la lên|hét|thú nhận|trả lời)`; also `[Name]: "…"` and `[Name] – "…"`. Vietnamese tag verbs are the analog of said-verbs; ~20 verbs cover 95% of web novels.
- **JA**: `[Name]は(「…|(「…と)?(言|呼|呟|答|尋|笑)った` — the classic `X「text」とYは言った` and `「text」とXは言った` patterns; pronoun `彼/彼女/私` only for single-speaker scenes.
- **ZH**: `X说[:：,]?“…”`, `“…”，X道`, `X问道`, plus `道/喊道/问道/笑道/答道` as the said-verb class (note ZH web novels often *omit* the tag entirely — see P5 for the fallback).

Output per quote: `{ speakerGuess, tagKind: named|pronoun|colon|none, tagSpan (char range) }`.
The tag span is later trimmed from the spoken text — a tag left inside the TTS line
("... I'm leaving.", he said.) is an instant giveaway of pipeline quality.

### P3 — Speaker resolution against the cast with alias chaining [value: high / effort: low]
Reuse what already exists: `CharacterVoiceProfile` (Core/CharacterVoiceResolver.cs:3-7)
already carries `AliasOf`, and `VoiceMap` (Core/VoiceMap.cs) already walks alias chains
with cycle protection. Add a thin `CastMatcher`:
- exact match (OrdinalIgnoreCase, like the resolver) → confidence 0.95;
- match after `VoiceMap.ResolveTarget` alias resolution → 0.90, emit the *canonical* name so downstream rows are stable;
- near match (edit distance ≤ 1 for names ≥ 4 chars; diacritic-folded comparison for VN, e.g. "Nguyễŋ" → "Nguyễn") → 0.7, flagged for review;
- pronoun tag (`he/she/nói/hắn/cô ấy/彼/她/他`) → resolve from scene-level "last active speaker" + speaker-count heuristics; confidence ≤ 0.5.
Unknown-but-capitalized speakers are kept verbatim (they may be minor characters the user hasn't profiled yet) with confidence 0.6 and `Status="pending"` so they surface in the editor for one manual fix, then optionally get added to the cast as an alias.

### P4 — Confidence scoring + LLM escalation contract [value: high / effort: medium]
Every parsed line carries `Confidence` (0-1). Scoring ingredients, deterministic:
quote balance (+), named tag with known cast member (+), alias-resolved (+), pronoun-only
tag (−), no tag in a multi-speaker section (−), unmatched quotes at paragraph end (−),
script is not EN and no named tag found anywhere in the section (−).
`Status` values: `pending` (never touched by any LLM), `needs-llm` (confidence below
threshold — this is the escalation set), and whatever the existing annotation/render
flow sets later. Escalation sends **only** the flagged quotes plus ±1 paragraph of
context to the LLM, per section, instead of the whole book — this is the single biggest
cost/latency win in the whole design. A section with zero low-confidence lines never
calls the LLM at all for attribution (emotion pass can still run on it, optionally).

### P5 — Single-voice scene compression [value: medium-high / effort: low]
Light novels and first-person web novels are 70-90% one speaker. When a section has one
confident named speaker (or a dominant pronoun), attribute *everything* — quotes and
unquoted paragraphs alike — to that speaker. This turns entire chapters into
zero-LLM work. Guard: only when the section's named-speaker evidence never contradicts
(one conflicting named tag vetoes it).

### P6 — Narration vs dialogue line typing + paragraph cohesion [value: medium / effort: low]
Produce typed lines: `Narration`, `Dialogue`, `DialogueWithAction` (narration sentence +
quote in one paragraph), `Thought` (quotes with `'…'`/`『…』` or verbs like "thought",
"suy nghĩ", " nghĩ ", "心想"). Paragraph cohesion: join a trailing narration fragment
with the following same-speaker dialogue when separated by a single `\n` but not a
blank line — matches how dialogue is actually spoken. Emit `PauseAfterMs` seeds for
paragraph breaks so `Timeline.ComputeStarts` and `PunctuationPauser` (AnnotationStudio)
have honest input instead of defaults.

### P7 — Emotion lexicon pre-tag (deterministic first pass) [value: medium / effort: medium]
A small per-locale verb/exclamation lexicon (`shouted→angry`, `la lên→angry`, `怒道→angry`,
`呟いた→tender/tense`, `!`/`!?\?`→surprise) mapped onto the existing 13-emotion
taxonomy in Core (`Emotion.IsValid`). Sets `Emotion` + a rough `Intensity` for dialogue
lines. It won't match LLM quality; its job is to make the emotion LLM pass *cheaper and
more anchored* ("here's the lexicon guess, adjust only if wrong"), not to replace it.
Keep the lexicon small (~50 entries per language) — resist the urge to make it smart.

### P8 — Book-wide speaker-consistency repair (graph pass) [value: medium / effort: medium-high]
After parsing, build a name-cooccurrence graph: two names appearing in the same
dialogue-tag position across the book are likely the same person ("Minh" vs "Minh Trần")
or the same scene pair. Propose merges to the user via the existing alias mechanism
(`CharacterVoiceProfile.AliasOf`) rather than auto-merging — wrong merges are worse than
dupes because two voices collapse into one. This is a *feature of the editor*, not of
the parser; park it until v2.

### Rejected ideas (with reasons)
- **ML/NER model for speaker extraction.** Core is dependency-free .NET 10 with zero
  packages; adding ONNX runtime + a model for what is 85% punctuation and regex wins a
  losing battle against maintenance cost. The confidence gate already routes the hard
  15% to the LLM, which is a better "model" than any we could ship.
- **Full sentence-level parser (spaCy/Stanza port).** No .NET port is trustworthy
  offline, and dialogue attribution doesn't need syntactic parsing — quote structure is
  the signal, not grammar.
- **Auto-applying alias merges.** See P8; require human confirmation.
- **Reimplementing section splitting.** `NovelSectionSplitter` (AnnotationStudio)
  already does chapter/paragraph/token-budget splitting for EN/VI/ZH. Reuse, don't fork.
  (Note the layering wrinkle: it lives in AnnotationStudio, not Core — see P3/R2.)
- **Emotion inference from punctuation density alone.** Exclamation marks are a terrible
  emotion signal in serialized web fiction. Keep it inside P7's lexicon, bounded.

## 3. Architecture sketch

**New files in `src/AudioNovelify.Core`** (zero dependencies, pure functions — matches
the project's existing Core style):

```
Core/NovelScriptParser.cs        // orchestrator: text -> ParsedLine[]
Core/QuoteScanner.cs             // P1 quote-pair stack machine + per-locale tables
Core/DialogueTagger.cs           // P2 tag regex tables (EN/VI/JA/ZH)
Core/CastMatcher.cs              // P3 cast + alias resolution (wraps VoiceMap)
Core/LexiconEmotionTagger.cs     // P7 small lexicon
Core/ParsedLine.cs               // record: Text, Kind, Speaker, Confidence,
                                 //   TagSpan, SourceSpan, PauseAfterMs
```

**Core API shape (opinionated):**

```csharp
public static class NovelScriptParser
{
    public static IReadOnlyList<ParsedLine> Parse(
        string text,
        ScriptLocale locale = ScriptLocale.Auto,   // detection from char ranges
        CastDirectory? cast = null);               // names + AliasOf entries
}
```

`ParsedLine → ScriptChunk` mapping is trivial (`Emotion="neutral"`, `Intensity=0.5`,
`Instruct=""`, `Status = Confidence < threshold ? "needs-llm" : "pending"`), so the
parser never needs to know about `ScriptChunk`'s LLM-facing fields.

**Layer placement:**

- **Core**: everything above. Deterministic, unit-testable, no I/O. Tests go in
  `tests/AudioNovelify.Core.Tests` with per-locale fixture texts (a paragraph per
  language, including the nasty cases: nested JA `『』`, VN straight quotes, tag-less ZH).
- **Gateway**: a `LlmAttributionEscalator` (or extend the AnnotationStudio loop) that
  takes `ParsedLine`s with `Status="needs-llm"` + context windows and asks the LLM only
  "who said this, and what emotion" — the prompt already exists in spirit at
  `AnnotationPromptBuilder.BuildUserPrompt`; it gains a `deterministic draft` field.
- **AnnotationStudio**: becomes the *orchestrator* — call `NovelScriptParser.Parse` on
  each `NovelSection` first, route low-confidence lines to the LLM, feed confident lines
  straight through. `SceneSummaryAccumulator.KnownCharacters` (its rolling name union)
  is exactly the input the `CastMatcher` wants; wire it in.
- **UI (Uno)**: `ScriptComponent` gets a mode toggle: *Deterministic (offline)* /
  *LLM annotation* / *Hybrid*. Status badge shows "N lines need review". `EditorComponent`
  rows surface `Confidence` as a warning color; the existing row-edit path is the review
  UI — no new screens needed for v1.
- **Infrastructure**: nothing required for v1. (Optional later: persist per-line
  confidence in `NovelDbContext`.)

## 4. Dependencies and risks

- **R1 — Quote ambiguity in straight-quote text (HIGH).** OCR'd and fan-translated
  novels are full of unbalanced `"` (missing closers, quote-per-paragraph styles).
  Mitigation: paragraph-end auto-close + low-confidence flag, never crash; measure on
  real user books, not synthetic fixtures.
- **R2 — Layer placement: `NovelSectionSplitter` is in AnnotationStudio, parser wants Core.**
  Options: (a) parser lives in AnnotationStudio too (pragmatic, ships v1); (b) move the
  splitter to Core later. Brainstorm verdict: build v1 in AnnotationStudio next to its
  sibling utilities, and propose the move to Core only when Gateway actually needs it —
  avoids a cross-thread file move while sibling threads are editing these projects.
- **R3 — Per-locale false positives.** VN "nói" also means "to speak of"; EN "said" in
  citations. Mitigation: tags must be *adjacent* to a quote boundary (within the same
  paragraph, ≤ N chars from the quote edge), never mid-paragraph.
- **R4 — Japanese/ZH light-novel style variety.** `〜ちゃんと`-style formatting, line-per-
  clause dialogue, no punctuation at all in some web novels. Deterministic parsing simply
  *will not work* on those; the confidence gate must degrade to "all lines → needs-llm",
  which is the current behavior — never worse than today.
- **R5 — Scope creep into emotion.** The parser's contract is *speaker attribution*.
  Emotion is P7's bounded lexicon and the LLM's job. If P7 starts growing dictionaries,
  stop.
- **R6 — Do-not-regress on siblings.** AnnotationStudio/ImageStudio/VisualExport threads
  are live; new files only, no edits to shared components until this lands as its own PR.

## 5. Recommended v1 vs later

**v1 (ships the "no hard LLM dependency" claim):**
- P1 quote segmentation (EN straight+curly, VI, JA, ZH, `«»`) — P1 is the moat; everything else builds on it.
- P2 tag extraction for **EN + VI only** (JA/ZH tag tables in v1.1 — the pattern research is the long pole and the two languages the app's current users write in first).
- P3 cast matching via existing `VoiceMap`/alias machinery.
- P4 confidence + `needs-llm` status + escalation payload builder (the Gateway prompt change is small).
- P6 line typing + tag trimming.
- Fixtures + unit tests per locale, including the unbalanced-quote zoo.

**v1.1 / later:**
- P2 JA/ZH tag tables; P5 single-voice compression (cheap, but needs a "dominant speaker" signal validated on real books); P7 lexicon emotion; P8 name-graph merge suggestions; UI confidence badge polish.

**Success metric:** for a typical dialogue-heavy EN/VI novel, ≥ 70% of lines come out
`pending` (no LLM attribution call needed), and total annotation LLM tokens drop by ≥ 50%
versus whole-book prompting — while speaker accuracy on the deterministic 70% is ≥ the
LLM's own, because punctuation doesn't hallucinate.

---
*Top 3 picks: P1 (quote-span segmentation — the foundation), P2 (per-locale dialogue-tag
tables — where attribution accuracy comes from), P4 (confidence-gated LLM escalation — the
actual cost/dependency win). Rejected: ML/NER models and auto-alias-merging.*