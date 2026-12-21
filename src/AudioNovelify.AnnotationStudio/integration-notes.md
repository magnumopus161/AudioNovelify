# Integration notes: AnnotationStudio wiring plan

Built as a NEW project (`src/AudioNovelify.AnnotationStudio`) plus
`tests/AudioNovelify.AnnotationStudio.Tests`. Both added to `AudioNovelify.sln`
via `dotnet sln add`. No existing files were edited. Analysis of the current
pipeline: `.perch/analysis-annotation.md`.

## 1. Replacement plan for `LlmScriptAnnotator`

Current shape (Gateway/LlmScriptAnnotator.cs):

```csharp
public sealed class LlmScriptAnnotator(ILlmCompletionClient client, string systemPrompt, string userPromptTemplate)
{
    public async Task<IReadOnlyList<ScriptChunk>> AnnotateAsync(string bookText, CancellationToken ct = default)
}
```

Recommended replacement (keep the same public surface so call sites do not change;
Gateway file edits land with the sibling thread that owns `LlmScriptAnnotator.cs`):

```csharp
public async Task<IReadOnlyList<ScriptChunk>> AnnotateAsync(string bookText, CancellationToken ct = default)
{
    var sections = NovelSectionSplitter.Split(bookText);          // ~3k-token sections
    var acc = new SceneSummaryAccumulator();
    var chunks = new List<ScriptChunk>();
    var id = 0;

    foreach (var section in sections)
    {
        var userPrompt = AnnotationPromptBuilder.BuildUserPrompt(
            section.Text,
            previousSceneSummary: acc.PreviousSceneSummary,
            storySoFar: acc.StorySoFar,
            knownCharacters: acc.KnownCharacters);

        var raw = await client.CompleteAsync(
            AnnotationPromptBuilder.DefaultSystemPrompt, userPrompt, 0.7, ct);

        SceneAnnotation ann;
        try { ann = AnnotationPromptBuilder.TryParse(raw, section.Index); }
        catch (InvalidOperationException)
        {
            // Per-section resilience: retry once, then fall back to a single
            // unannotated chunk so the rest of the book survives one bad scene.
            ann = FallbackAnnotation(section); // one NARRATOR/neutral chunk, summary ""
        }

        acc.Absorb(ann, sceneTextFallback: section.Text);

        foreach (var c in ann.Chunks)
        {
            chunks.Add(new ScriptChunk(
                id++,
                c.Speaker,
                c.Text,
                Emotion.IsValid(c.Emotion) ? Emotion.Normalize(c.Emotion)! : "neutral",
                c.Intensity,
                c.Instruct,
                "pending",
                c.PauseMs ?? PunctuationPauser.ComputePauseAfterMs(c.Text, c.Emotion)));
        }
    }
    return chunks;
}
```

Notes:
- `Emotion.Normalize` exists in Core; prefer it over the ad-hoc lowercase the current
  annotator does, and keep the existing fallback semantics (invalid -> "neutral").
- `ScriptChunk` records already carry `PauseAfterMs` (Core/ScriptChunk.cs), so no schema
  change is needed for pause hints.
- Scene metadata (`SceneMeta`/`SceneCue`) is currently dropped on the floor when
  converting to `ScriptChunk`. If persistence is wanted later, it belongs on the
  project store (`ProjectStore`/`NovelDbContext`), not on `ScriptChunk` — flag for
  whoever owns Infrastructure.

### Call site (Uno/Components/ScriptComponent.cs, GenerateAsync)

No signature change required: `new LlmScriptAnnotator(services.Llm, sysPrompt, usrPrompt)`
and `annotator.AnnotateAsync(bookText)` keep working. Two adjustments when wiring:

- The user's custom prompt template (`cfg.AnnotatePromptPath`) currently overrides the
  whole user prompt. With chunking, treat the custom template as a preamble prepended to
  each per-scene prompt (pass it into `BuildUserPrompt` as an extra optional parameter,
  or wrap `DefaultSystemPrompt`), not as a replacement for the JSON contract — the
  contract must stay because the parser validates it.
- Progress: `AnnotateAsync` could take an `IProgress<(int Done, int Total)>` so the UI
  shows "Scene 4 of 32" instead of a single busy state. Optional; add an overload, keep
  the existing one.

## 2. Pre-filling `PauseAfterMs` from `PunctuationPauser` before TTS

`Timeline.ComputeStarts` already prefers `PauseAfterMs` over the 500/250 ms speaker
defaults, and `BatchRenderer` passes it into `TtsGateway.SpeakAsync` unchanged. So the
integration point is annotation time (plan above) — no Timeline or BatchRenderer change
needed.

Rule applied per chunk:

```csharp
int? pauseAfter = modelPauseMs                     // explicit pause_ms from the LLM (hint)
    ?? PunctuationPauser.ComputePauseAfterMs(text, emotion); // punctuation-derived gap, or null
```

`ComputePauseAfterMs` returns the LAST cue's gap in the chunk text (the gap the listener
hears at the chunk boundary) or null when there is no pause punctuation, in which case
speaker-change defaults apply. Full cue lists (`Analyze`) are available for a future
sub-chunk split or SSML `<break>` path; the current `ScriptChunk.PauseAfterMs` is a
single int per chunk, so mid-chunk pauses need that follow-up work.

Emotion scaling: sentence-final gaps x1.15 for angry/fear/surprise/tense, x1.30 for
tender/sad; comma 200 ms, sentence 450 ms, ellipsis 800 ms, paragraph 1000 ms.

## 3. SoundStage assumption (SceneCue)

`SceneCueInference.FromAnnotation` maps `SceneAnnotation.Scene` -> `SceneCue`:

| SceneMeta field | SceneCue field | Expected SoundStage use |
|---|---|---|
| Mood | Mood | music bed / intensity selection |
| Ambience | Ambience | ambience bed lookup (rain, crowd, night...) |
| Location | Location | art/illustration hint, scene grouping |
| Characters | Characters | voice/character awareness for sound cues |
| ImagePromptHint | ImagePromptHint | cover/art generation prompt |

ASSUMPTION: SoundStage does not exist yet; `SceneCue` here is the expected input shape,
matching its scene-level inputs 1:1. If SoundStage defines a different record (e.g.
with timings relative to chunk start, or typed enum moods), adapt `SceneCue` or add a
mapper — keep `SceneMeta` (parse layer) and `SceneCue` (feature contract) separate so
the LLM contract does not leak into SoundStage.

## 4. Build/test status

- `dotnet build src\AudioNovelify.AnnotationStudio\AudioNovelify.AnnotationStudio.csproj`: 0 warnings, 0 errors.
- `dotnet test tests\AudioNovelify.AnnotationStudio.Tests\...csproj`: 56 passed, 0 failed.
- Only these two projects were built/tested (shared-rule compliance; solution-wide builds
  avoided while sibling threads have uncommitted edits).
- The test project references only AnnotationStudio (which references Core). It does NOT
  reference Gateway, so it is unaffected by sibling edits there.
- Not committed, per instructions.

## 5. Deterministic parser (M1) — wiring plan for ScriptComponent (M0-B thread)

Added 2026-12-21 as NEW files only, under
`src\AudioNovelify.AnnotationStudio\Parsing\`:

| File | Role |
|---|---|
| `ParsedLine.cs` | `ParsedLine` record + `LineKind`/`TagKind`/`ScriptLocale` enums |
| `QuoteSpanScanner.cs` | quote-stack machine: EN straight/curly, VI, JA `「」『』`, ZH `“”‘’「」`, `«»`; nesting; unclosed-quote auto-close at paragraph end (confidence 0.6, never throws) |
| `SpeakerTagger.cs` | EN/VI/JA/ZH dialogue-tag tables (named/pronoun/colon), 40-char adjacency window (R3), JA particle strip, ZH trailing-verb trim, thought-verb detection |
| `CastResolver.cs` | cast + alias resolution on Core `VoiceMap` semantics (case-insensitive): exact 0.95, alias 0.90, diacritic-folded/edit-distance-1 near match 0.7, unknown verbatim 0.6, pronoun via last-speaker ≤ 0.5 |
| `LineTyper.cs` | orchestrator: text → typed `ParsedLine[]` (narration/dialogue/thought), `ToChunk` maps to Core `ScriptChunk` (`Status` = `pending` / `needs-llm`) |
| `EscalationGate.cs` | `Split` (threshold 0.7 default) + `BuildPayload` (escalated lines with ±1 paragraph context) |

Tests: `tests\AudioNovelify.AnnotationStudio.Tests\Parsing\` — 99 new tests
(table-driven per language, quote variants, unbalanced-quote zoo, alias resolution,
ambiguity, escalation counts). Project total: 147 passed, 0 failed.

### Where the deterministic pass goes (ScriptComponent, M0-B owns that file)

In `ScriptComponent.GenerateAsync` (and the per-section loop sketched in §1 above),
call the parser BEFORE the LLM pass, per section:

```csharp
var typer = new LineTyper(new CastResolver(
    castNames: acc.KnownCharacters,          // SceneSummaryAccumulator rolling name union
    aliasOf: profileDict));                  // CharacterVoiceProfile.AliasOf entries

var parsed  = typer.Parse(section.Text);     // deterministic, ~ms, zero LLM
var gate    = EscalationGate.Split(parsed);  // needs-llm vs pending split

// 1. Confident lines: straight to ScriptChunk via typer.ToChunk(line, id++, 0.7).
// 2. Escalated lines: EscalationGate.BuildPayload(parsed, section.Text) — send ONLY
//    these (+context) to the LLM for speaker/emotion, instead of the whole section.
// 3. ZeroEscalations sections: skip the attribution LLM call entirely.
```

Contract notes for the LLM pass (Gateway owner):
- The escalation prompt should include the deterministic draft
  (`speakerGuess`, `confidence`, `tagKind`) so the model corrects rather than invents.
- `ParsedLine.RawSpeakerName` carries the un-resolved tag text; keep it out of TTS.
- `ParsedLine.PauseAfterMs` (1000 ms paragraph cue) flows into `ScriptChunk.PauseAfterMs`
  untouched — §2's rule applies unchanged.
- Emotion stays the LLM's job for now; the parser emits `neutral`/0.5 by contract.

### Known v1 boundaries (deliberate)
- JA/ZH tag tables ship (smaller verb classes than the brainstorm's v1.1 list);
  single-voice compression (P5) and lexicon emotion (P7) are not implemented.
- `ScriptLocale` exists but auto-detection is not wired; the tagger runs all locale
  tables and lets the patterns decide (cheap, deterministic).