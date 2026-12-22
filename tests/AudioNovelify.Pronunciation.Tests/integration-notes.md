# Pronunciation Dictionary — Integration Notes

Status: complete as new files only; nothing existing was edited, nothing committed.
Baseline: 53343d6, branch master, .NET 10.

## What landed

### Core (new files, referenced by nothing yet)
- `src\AudioNovelify.Core\PronunciationDictionary.cs`
  - `PronunciationEntry(Surface, Phonetic, Language, Priority)` record.
  - Immutable dictionary: case-insensitive lookup, lang-aware pools (same surface may
    exist per language with different phonetics), duplicate surface+language rejected,
    empty phonetic/surface rejected, priority tie-break within equal candidates.
  - `Merge(base, overrides)` — the inheritance rule: series = base, project = overrides,
    overrides win per (language, surface).
  - JSON persistence: `{"entries":[...]}` via `ToJson`/`FromJson`/`FromFile`/`Save`;
    missing file = empty dictionary; corrupt JSON throws (never silently discarded).
- `src\AudioNovelify.Core\PronunciationTextPreprocessor.cs`
  - `PronunciationTextPreprocessor.Apply(text, dict, markup)` — replaces surfaces with
    phonetics, longest match first, word-boundary check (letters/digits/`_`/`'`),
    case-insensitive. Empty/null dictionary or no match returns the ORIGINAL string
    instance (zero-cost path; callers can `ReferenceEquals` to detect no-op).
    `PronunciationMarkup.Bracketed` wraps replacements in `[...]` (see follow-ups).
  - No provider markup seam exists in TtsGateway/TtsOptions today (text goes out as
    `chunk.Text` for all provider kinds), so the default markup is plain replacement.
- `src\AudioNovelify.Core\PronunciationDictionaryStore.cs`
  - File-backed store (DatasetProjectStore pattern, lock-guarded): per-series
    `series\series_{id}.pronunciation.json`, per-project
    `projects\project_{id}.pronunciation.json`, path-escape validation.
  - `LoadEffective(projectId, seriesId)` merges series base + project overrides;
    `Preprocess(text, projectId, seriesId, markup)` is the one-call render seam.
  - Note: the M3-A `VoiceJson` "pronunciation" slot in `SeriesStore`
    (`SeriesStore.MergePronunciation` / `ExtractPronunciationJson`) is per-CHARACTER;
    this store is the script-wide per-SERIES/per-PROJECT dictionary. They coexist.

### Gateway (new file; TtsOptions NOT touched)
- `src\AudioNovelify.Gateway\PronunciationHints.cs`
  - `ApplyToChunk(chunk, dict, markup)` — returns the original chunk instance when
    nothing matches (keeps seed hints/QA hashes stable); otherwise a `with`-clone with
    replaced `Text`.
  - `ProviderSupportsMarkup(provider)` — false for every kind today; explicit decision
    point for when provider markup lands.

### Tests (new project, 37/37 green)
- `tests\AudioNovelify.Pronunciation.Tests\` (xunit, net10.0)
  - `PronunciationDictionaryTests` — lookup case/lang/agnostic-fallback/priority,
    validation, JSON + file round-trips, merge inheritance order.
  - `PronunciationTextPreprocessorTests` — empty-dict passthrough (same instance),
    longest match ("Anna" vs "Ann"), word boundaries, idempotence, bracketed markup.
  - `PronunciationStoreAndHintsTests` — store round-trip, effective merge order,
    Preprocess, deletes, id validation.
  - `PronunciationHintsTests` — CURRENTLY A CORE-ONLY MIRROR of the Gateway hint logic.
    See "Test project references" below.

## Wiring steps (do these when sibling threads land)

1. **Render pipeline — apply hints before TTS** (owning thread: whoever owns
   `BatchRenderer` / `PipelineStageImpls`):
   - Construct one `PronunciationDictionaryStore` at app scope (root e.g. under the
     app data dir).
   - In the per-chunk render path, before `TtsGateway.SpeakAsync(chunk, options)`:
     `chunk = PronunciationHints.ApplyToChunk(chunk, store.LoadEffective(projectId, seriesId));`
     or call `store.Preprocess` upstream if you prefer text-level.
   - `TtsOptions` needs no change: it is a frozen record and no provider seam exists;
     if a hint channel is later wanted, add an additive optional parameter
     (`PronunciationDictionary? Dictionary = null`) — safe because all current call
     sites use positional args up to the last optional.
2. **UI** (owning thread: whatever owns project/series screens):
   - Offer dictionary editing per project and per series, save through
     `PronunciationDictionaryStore.SaveProject/SaveSeries`.
   - Series characters already carry per-character pronunciation in
     `SeriesCharacterRow.VoiceJson` under the reserved "pronunciation" key
     (`SeriesStore.ExtractPronunciationJson`). A useful bridge: when saving a series
     character dictionary, also fold it into the series-level dictionary store so the
     render path sees one merged source.
3. **Solution file**: add `tests\AudioNovelify.Pronunciation.Tests\AudioNovelify.Pronunciation.Tests.csproj`
   to `AudioNovelify.sln` (or move these tests into `AudioNovelify.Core.Tests`, which
   already references Core).
4. **Provider markup follow-up** (future work):
   - ElevenLabs v3 lane: alias/SSML spelling or `apply_text_normalization` per name.
   - OpenAI-compatible: `instructions` channel exists (`SupportsOpenAiInstructions`) —
     pronunciation could ride instruct text instead of text replacement.
   - Flip `PronunciationHints.ProviderSupportsMarkup` and branch markup per provider.

## Test project references (blocker note)
`AudioNovelify.Pronunciation.Tests.csproj` intentionally references ONLY Core right
now. Gateway transitively pulls Infrastructure + AnnotationStudio, and at build time
sibling threads had those mid-edit (AnnotationStudio `RowDeduper.cs` missing-using
error; Infrastructure `TemplateStore.cs` string-vs-path errors). Once those builds are
green: restore the `<ProjectReference Include="..\..\src\AudioNovelify.Gateway\AudioNovelify.Gateway.csproj" />`
line in the csproj and swap `PronunciationHintsTests`'s local mirror for real
`PronunciationHints.ApplyToChunk` calls plus a `ProviderSupportsMarkup` enum test.
Core itself builds clean with the new files (0 warnings, 0 errors).

## Not done (by design)
- No commits, no edits to any existing file, no solution changes.
- `TtsOptions` untouched (frozen record, sibling-thread territory).