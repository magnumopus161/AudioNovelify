# Annotation Analysis: current pipeline and scene-aware chunked design

Date: 2026-12-21. Files inspected on `master` at working-tree state (note: sibling threads
have uncommitted edits in `src/AudioNovelify.Core|Gateway|Infrastructure|UI|Uno`; this
analysis reflects the files as they currently read).

## 1. Current pipeline

### Call path

`ScriptComponent.GenerateAsync` (src/AudioNovelify.Uno/Components/ScriptComponent.cs:82-104):

1. Resolves prompts via `PromptService.Resolve(cfg.AnnotatePromptPath, DefaultAnnotateSystem, DefaultAnnotateUser)`.
2. **The entire book text is concatenated into a single user prompt**:
   `userPromptTemplate + "\n\n" + bookText` (LlmScriptAnnotator.cs:26) and sent in ONE
   `ILlmCompletionClient.CompleteAsync` call at temperature 0.7.
3. Default prompts (ScriptComponent.cs:15-17):
   - System: `"Split book text into JSON chunks with speaker, text, emotion, intensity, instruct."`
   - User: `"Annotate this book text as a JSON array:"`
   - A user-supplied prompt file (via `AnnotatePromptPath`, `---SEPARATOR---` format, PromptFiles.cs) can override these.
4. Response is cleaned by `LlmJsonHelper.ExtractJsonArray` (balanced-bracket scan, strips code fences), parsed, and each element becomes a `ScriptChunk`.

### JSON output contract (current)

Array of objects, each: `{ "speaker": string, "text": string, "emotion": string, "intensity": number, "instruct": string }`.

Parsing is defensive (`LlmScriptAnnotator.cs:46-65`):
- `emotion`: validated against `Emotion.IsValid` (Core taxonomy: neutral, happy, sad, angry, fear, surprise, disgust, shame, hope, tense, tender, mocking); invalid/missing → `"neutral"`.
- `speaker`: missing/whitespace → `"NARRATOR"`.
- `text`: missing/whitespace → element skipped.
- `intensity`: missing/non-number → 0.5.
- `instruct`: missing → `""`.
- `Status` is hard-coded `"pending"`. Whole failure mode: if the JSON is unparseable, `InvalidOperationException` with a 200-char raw snippet.

`ScriptChunk` (src/AudioNovelify.Core/ScriptChunk.cs): `(Id, Speaker, Text, Emotion, Intensity, Instruct, Status, PauseAfterMs = null)`.

### Downstream consumption

- `Timeline.ComputeStarts` (Core/Timeline.cs): gap = chunk[i-1].PauseAfterMs if set, else 500 ms speaker-change / 250 ms same-speaker. So `PauseAfterMs` already has a slot as an explicit inter-chunk pause override.
- `BatchRenderer` (Gateway/BatchRenderer.cs:110-121) passes `PauseAfterMs` through to `TtsGateway.SpeakAsync`; `TtsGateway` uses it (instruct/sidecar path), and Infrastructure merges wavs using Timeline starts.
- `SmartChunker.GroupLines/SplitOverlong` (Core/SmartChunker.cs) merges/splits annotated lines post-hoc at a 500-char cap, preserving PauseAfterMs on the last piece only.

## 2. What breaks for long books

1. **Context-window overflow.** The whole book goes into one prompt. A 200k-word novel
   (~300k tokens) cannot fit any current model; the request either errors or is silently
   truncated by the provider. There is no size check, no chunking, no batching.
2. **Output-token ceiling.** Even if the input fits, models cap output tokens (typically
   4k-16k). The annotator asks the model to echo the whole book back as JSON, which is
   2-3x the input size with escaping. Long books get truncated JSON → `ExtractJsonArray`
   returns the last balanced array or the raw text → `JsonDocument.Parse` throws, or the
   tail of the book is silently never annotated.
3. **Quality decay.** Instruction-following degrades over long outputs: speakers get
   merged, emotion drifts to neutral in the middle, JSON quoting errors accumulate the
   longer the array is. One malformed element near the end loses text (elements without
   `text` are skipped).
4. **All-or-nothing.** A single failure discards the entire annotation; there is no
   resume-per-chapter.
5. **CLI providers are worse.** For Codex/OpenCode/Antigravity CLI paths the combined
   prompt goes through stdin/arg limits (`InlineArgCharLimit = 6000` in LlmGateway; the
   Antigravity path switches to stdin above that, Codex passes stdin anyway) — workable,
   but timeouts and CLI output caps make single-shot whole-book calls unreliable.

## 3. Design: scene-aware chunked annotation

Built in **new project `src/AudioNovelify.AnnotationStudio`** (does not touch Gateway files;
a sibling thread is fixing those). Components: `NovelSectionSplitter`,
`AnnotationPromptBuilder`, `SceneSummaryAccumulator`, `PunctuationPauser`, `SceneCue`.

### 3.1 Splitting

- **Chapter/section detection**: regex headers — `Chương N` (Vietnamese),
  `Chapter N`, `Episode N`, `第N章/节/回/话` (Chinese), `Article N`, plus short-line +
  blank-line heuristics for unmarked prose.
- **Token-budget chunking** within each section: estimated tokens
  (`latin ≈ chars/4`, CJK/Vietnamese-diacritic ≈ chars×1 token), default budget ~3,000
  tokens, split at sentence/paragraph boundaries. Oversize single sections are split
  recursively; no line is dropped.

### 3.2 Per-chunk LLM contract

Each chunk is annotated by a separate `CompleteAsync` call with:

```jsonc
{
  // ...existing chunk fields (speaker/text/emotion/intensity/instruct) ...
  "pause_ms": 450,            // hint only; PunctuationPauser is authoritative
  "scene": {
    "mood": "tense",          // free text, ≤ 60 chars
    "ambience": "rain, night traffic",
    "location": "school rooftop",
    "characters": ["Minh", "Lan"],
    "image_prompt": "..."     // optional art hint
  },
  "summary": "2-3 sentences recapping what happened in this scene"
}
```

The system prompt asks for a JSON object (chunk wrapper) exactly as above; the parser
(`AnnotationPromptBuilder.TryParseAnnotation`) validates with `TryGetProperty` everywhere
and falls back to defaults per field, matching current `LlmScriptAnnotator` tolerance.

### 3.3 Cross-chunk summary contract (sliding window)

`SceneSummaryAccumulator` keeps:
- `PreviousSceneSummary` (string, ≤ ~800 chars): fed into the NEXT chunk's user prompt under
  a `PREVIOUS SCENE SUMMARY` block.
- `StorySoFar` (rolling, updated each scene): the model's `summary` field is appended/condensed.
- `KnownCharacters` (HashSet, union of `scene.characters`): injected so the annotator keeps
  speaker names stable across chunks (fixes the name-drift problem long books have today).

Contract: each chunk's response MUST include `summary`. If absent, the accumulator
synthesizes one from the first/last sentences of the chunk text so the window never
breaks. Summaries are never fed back verbatim beyond the character cap (truncated with
marker), bounding prompt growth to O(1) per chunk.

### 3.4 Pause heuristic (PunctuationPauser)

Punctuation → gap-after-ms, computed per annotated chunk text; positions returned as
`(charIndexAfterPunctuation, gapMs)`:

| Signal | Base gap |
|---|---|
| `,` `;` `:` and Vietnamese/CJK commas `，、；：` | 200 ms |
| `.` `!` `?` `。` `！ ？` | 450 ms |
| `...` / `…` (ellipsis, counted as one unit) | 800 ms |
| paragraph break (`\n\n+`) | 1000 ms |
| sentence-final with strong emotion | ×1.25 (angry/fear/surprise/tense: ×1.15; tender/sad: ×1.3) |

Composition rules:
- Within one chunk, `ScriptChunk.PauseAfterMs` is a single `int?` consumed by
  `Timeline.ComputeStarts` AFTER the whole chunk is synthesized; it cannot express
  mid-chunk pauses. So `PunctuationPauser` output is meant for a future sub-chunk split
  (or SSML/break-tag path): for now, `ComputePauseAfterMs(text, emotion)` returns the
  LARGEST punctuation gap at the end of the chunk text as `PauseAfterMs`, and
  `PauseProfile` gives the full list for the TTS pre-fill described in integration-notes.
- Speaker-change pauses (500 ms, Timeline) remain the default when `PauseAfterMs` is null;
  an explicit punctuation gap always wins (Timeline already prefers PauseAfterMs).
- Ellipsis runs (`....`) are normalized before matching so 4 dots is one ellipsis, not
  ellipsis + period.

### 3.5 SceneCue

`SceneCue(SectionIndex, Mood, Ambience, Location, Characters[], ImagePromptHint)` —
inference stub maps the `scene` object of the annotation JSON onto it. Assumed shape for
the future SoundStage feature is recorded in integration-notes.md.

## 4. Build result

See `src/AudioNovelify.AnnotationStudio/integration-notes.md` for the exact replacement
plan, function signatures, and call-site wiring for `LlmScriptAnnotator` /
`ScriptComponent` / TTS pre-fill.