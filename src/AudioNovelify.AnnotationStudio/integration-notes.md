# Annotation Cache & Row Deduper — Integration Notes

New files (this thread; no existing files were modified):

| File | What it is |
|---|---|
| `src\AudioNovelify.AnnotationStudio\AnnotationCache.cs` | Content-addressed cache. `AnnotationCacheKey(text, sectionIndex, modelId)` -> lower-case hex SHA-256 via length-prefixed canonical encoding (`anv-annotation-v1\|len\|text\|index\|len\|model`). Get/Set/Remove/Clear. TTL-agnostic (content-addressed). Mirrors `CostStudio.ContentKeyHasher` semantics with a LOCAL copy of the encoding: AnnotationStudio does not reference CostStudio and adding the reference is a release-coupling decision for the owner; the canonical encoding shape (schema prefix + length prefixes) is identical in spirit so keys are unambiguous and field-order-safe. |
| `src\AudioNovelify.AnnotationStudio\RowDeduper.cs` | Pure near-duplicate pass over `ParsedLine` lists. Exact pass (NFC + case fold + whitespace collapse) merges later duplicates; fuzzy pass (character-bigram Dice ≥ 0.95, `MinFuzzyLength = 8`) keeps-but-flags near matches. False-positive guard: short normalized strings (< 8 chars) are exact-merge only — "he left" vs "we left" will not flag. Returns `DedupeResult { Kept, Merged, Flagged }`. |
| `src\AudioNovelify.AnnotationStudio\SectionAnnotationCache.cs` | Thin wrapper around the LLM call path. Takes `Func<AnnotationCacheKey, CancellationToken, Task<string?>>` (the actual annotate call) — no Gateway dependency. Cache hit returns the stored raw annotation JSON and skips the delegate; miss invokes it and caches only non-empty successes (null/empty/throws are never cached). Tracks `HitCount` / `MissCount`. |
| `tests\AudioNovelify.AnnotationStudio.Cache.Tests\` | New test project (xunit, references AnnotationStudio only). 23 tests, all green. |

## Wiring Step 1 — SectionAnnotationRunner (one line, owner's call)

File: `src\AudioNovelify.Uno\Services\SectionAnnotationRunner.cs` (NOT edited by this thread).

The runner builds a user prompt per section then calls
`_client.CompleteAsync(systemPrompt, userPrompt, temperature: 0.7, ct)`
(two call sites: `AnnotateSectionFullLlmAsync` ~line 236 and
`AnnotateSectionAttributionFirstAsync` ~line 288).

Minimum-change wiring — wrap the LLM call once, before the loop:

```csharp
using AudioNovelify.AnnotationStudio;

// in AnnotateAsync(...) before the section loop:
var sectionCache = new SectionAnnotationCache(
    new AnnotationCache(),
    modelId: _client.ModelId,          // or the configured model name
    annotate: (key, ct) => _client.CompleteAsync(
        systemPrompt,
        AnnotationPromptBuilder.BuildUserPrompt(key.Text), // or the escalation prompt
        temperature: 0.7, ct));
```

Then at each call site, replace the direct `CompleteAsync` with
`await sectionCache.AnnotateAsync(section.Text, section.Index, ct)` for the
full-LLM path. NOTE: the attribution-first path builds its prompt from the
escalated subset, not raw section text, so its cache key should be the
ESCALATION prompt payload, not the section text — for v1 the safe scope is
caching only the full-LLM path (`useFullLlm: true`), which is a clean
one-line swap; the attribution path already skips the LLM entirely on
zero-escalation sections.

Key detail: the cached value is the RAW model JSON string. Both call sites
already run `AnnotationPromptBuilder.TryParse(raw, ...)` on it, so the hit
path behaves identically to the miss path with no parse changes.

Also add a project reference if wiring from Uno is not already there — Uno
already references AnnotationStudio (it uses `AnnotationPromptBuilder`), so
no csproj change is needed.

## Wiring Step 2 — Row dedupe after deterministic parse (optional)

File: `SectionAnnotationRunner.cs`, in the attribution-first branch right
after `var parsed = Parser(section);` (~line 172):

```csharp
var deduped = new RowDeduper().Dedupe(parsed);
// use deduped.Kept for the gate; log deduped.Merged.Count / Flagged.Count
```

Recommendation: apply to `gate` input only, and treat `Flagged` as
informational (log/telemetry) rather than destructive — a repeated line in
dialogue can be a legitimate beat.

## What was NOT done (by design)

- No edits to `SectionAnnotationRunner.cs`, any Gateway/Uno/Infrastructure
  file, or any existing csproj — five sibling threads are editing the repo;
  this thread only added new files and one new test project.
- The test project is NOT added to the solution file (avoiding a shared-file
  edit); run it directly with:
  `dotnet test tests\AudioNovelify.AnnotationStudio.Cache.Tests` — the owner
  can add it to the .sln at merge time.
- No commit made, per instructions.

## Test result

`dotnet test tests\AudioNovelify.AnnotationStudio.Cache.Tests` —
**Passed: 23, Failed: 0** (build of the test project + AnnotationStudio
dependency: 0 warnings, 0 errors).

Covered: cache hit skips delegate, miss fallthrough, hash stability and
field-order/boundary safety, separator-char safety, model-id invalidation,
section-index keying, null/empty result never cached, exception propagates
and is not cached, cancellation token passthrough, exact dedupe merge,
run-of-identical merge, near-dup flag, short-line false-positive guard,
normalizer semantics, Dice similarity bounds.