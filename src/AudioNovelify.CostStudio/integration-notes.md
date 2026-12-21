# AudioNovelify.CostStudio — Integration Notes

Built: 2026-12-21. Self-contained project: **no references to any other AudioNovelify project**,
so it cannot conflict with the sibling M0 threads editing Gateway, Infrastructure, or Uno.
Nothing here is committed. Both projects were added to `AudioNovelify.sln` via `dotnet sln add`.

| File | Purpose |
|---|---|
| `src\AudioNovelify.CostStudio\ContentKeyHasher.cs` | `ContentKeySpec` (text + speaker + emotion + params), `ContentKeyHasher.ComputeHash` — stable SHA-256, `anv-content-v1` schema prefix, length-prefixed canonical encoding so separator characters and parameter order cannot shift the hash |
| `src\AudioNovelify.CostStudio\BlobCache.cs` | `BlobCache` — file-backed content-addressed cache, `{root}/{category}/{key}.{ext}`, Get/Set/Exists/GetOrSetAsync, **never overwrites** (first writer wins, atomic temp-file move), size + entry accounting, `TrimToSize` LRU-ish eviction. Categories: `annotation`, `tts`, `image` |
| `src\AudioNovelify.CostStudio\CostLedger.cs` | `CostLedger` — append-only JSONL (timestamp, category, provider, model, usage, estimatedCost, projectId?, contentKey?); per-run / per-month / per-project aggregation; `WouldExceedAsync` cap check returning **Allow / Warn / Deny for the caller to act on — never enforced silently**; `ProviderPriceTable` — static estimate prices with immutable `WithOverride` hook (all built-ins marked `IsEstimate = true`) |
| `tests\AudioNovelify.CostStudio.Tests\*` | 52 tests, all passing, no network, temp-dir only |

---

## 1. AnnotationStudio — caching annotation JSON (M1)

The deterministic annotation pass emits JSON per scene/chunk. Route it through the cache:

```csharp
var cache = new BlobCache(Path.Combine(dataDir, "cache"));
var spec = new ContentKeySpec(
    Text: chunk.Text,
    Speaker: chunk.Speaker,
    Emotion: chunk.Emotion,
    Parameters: ContentKeyParams.Of(
        ("model", annotationModel),
        ("promptVersion", "v1")));          // bump when the annotation prompt/parser changes
var key = ContentKeyHasher.ComputeHash(spec);

if (cache.TryGet(BlobCacheCategory.Annotation, key, out var json))
    return JsonSerializer.Deserialize<AnnotationResult>(json);   // $0 re-annotation

var result = await annotator.AnnotateAsync(chunk);
cache.Set(BlobCacheCategory.Annotation, key,
    JsonSerializer.SerializeToUtf8Bytes(result));
```

Notes:
- `promptVersion` in params is deliberate: when the M1 deterministic parser changes output shape,
  the key changes and stale cache entries are simply missed, never overwritten. Old entries can be
  purged with `TrimToSize`.
- Include the novel text hash, not just chunk text, if annotation context spans chunks — pass the
  surrounding-window hash as an extra parameter.

## 2. TTS render — caching chunk wavs (M1)

Same pattern, category `tts`, extension `wav`:

```csharp
var spec = new ContentKeySpec(
    Text: chunk.Text,
    Speaker: chunk.Speaker,        // voice identity
    Emotion: chunk.Emotion,
    Parameters: ContentKeyParams.Of(
        ("voice", voiceId),
        ("model", ttsModel),
        ("speed", chunk.Speed.ToString(CultureInfo.InvariantCulture))));
var key = ContentKeyHasher.ComputeHash(spec);
var path = cache.GetPath(BlobCacheCategory.Tts, key, "wav");

if (cache.TryGet(BlobCacheCategory.Tts, key, out var wav)) { /* skip TTS call: $0 */ }
else { wav = await ttsProvider.SynthesizeAsync(chunk); cache.Set(BlobCacheCategory.Tts, key, wav); }
```

- The cache is the resume mechanism the roadmap wants for non-destructive re-render: a chunk whose
  content+voice+model is unchanged hits the cache even after `ClearProjectWavs`-style operations on
  the *output* side, because cache lives under its own root.
- Content hash includes emotion, so re-annotating with a different emotion label correctly
  invalidates just that chunk's audio.

## 3. ImageStudio — routing `ImageCacheStore` spend through the ledger (M2)

`ImageCacheStore` already has the right never-overwrite semantics; it needs **ledger wiring, not
replacement**. Two options, in preference order:

**Option A (recommended, zero edits to ImageStudio):** wrap the provider.

```csharp
var ledger = new CostLedger(Path.Combine(dataDir, "costs", "ledger.jsonl"));
var prices = ProviderPriceTable.Default;   // or .WithOverride(...) from user settings

var logging = new LedgeredImageProvider(innerProvider, ledger, prices, projectId);

// then exactly as today:
var outcome = await cache.GetOrGenerateAsync(logging, request);
```

`LedgeredImageProvider` (to be written in the M2 thread — it needs the ImageStudio types, which are
off-limits here) implements `IImageProvider`, and on a cache MISS does:

```csharp
var estimate = prices.Estimate("google", result.ModelTag, new CostUsage("image", 1));
ledger.Append(new CostEntry {
    Timestamp = DateTimeOffset.UtcNow,
    Category = CostCategories.Image,
    Provider = inner.Name,
    Model = modelTag,
    Usage = new CostUsage("image", 1),
    EstimatedCost = estimate ?? 0,
    ProjectId = projectId,
    ContentKey = ImageCacheStore.ComputeKey(request, inner.Name), // reuse existing key
});
```

Cache hits never append ledger lines — the take is free, which is the whole point.

**Option B:** call `ledger.Append` directly at the `ImageCacheStore.GetOrGenerateAsync` call site
(the UI/pipeline layer), using `FromCache == false` on the returned `CachedImageOutcome` as the
"was a real generation" signal. No new code in ImageStudio at all, slightly easier to miss.

**Cap gate before generation** (caller decides — the ledger never blocks):

```csharp
var cap = await ledger.WouldExceedAsync(monthlyCapUsd, estimatedImageCost);
if (cap.Decision == CapDecision.Deny)
    throw new SpendingCapException(...);           // or surface a dialog
if (cap.Decision == CapDecision.Warn)
    logger.LogWarning("Image spend {Projected} exceeds monthly cap {Cap}", cap.ProjectedTotal, cap.MonthlyCap);
```

## 4. PipelineRunner — where cost gets recorded (M0-A thread owns the file)

Recommended insertion points, all append-only and failure-tolerant (a ledger write failure must
never kill a render):

1. **Annotation stage** — after a cache-miss annotation completes: append one entry
   (category `annotation`, provider/model from the annotation config, usage in tokens if the
   provider reports them, else characters). `ContentKey` = the annotation cache key.
2. **TTS stage** — per chunk on cache miss: category `tts`, usage = character count,
   `ContentKey` = the chunk key. A full novel is hundreds of lines; that is fine for JSONL and
   keeps per-chunk resume accounting exact.
3. **Image stage (M2, optional)** — as in §3 above.
4. **End of run** — compute `CostLedger.AggregateForRun(entries, runStart, runEnd)` once and log
   the run total; optionally store it on the run record (Infrastructure `JobStore`/`RunStore` —
   Infrastructure thread's file, so wire via an interface or leave as a log line for now).

Ownership note: the ledger file and its path belong to whoever owns pipeline config
(`%APPDATA%\AudioNovelify\costs\ledger.jsonl` is the suggested default). `CostLedger` creates
parent directories on first append, so no bootstrap step is needed.

## 5. Price table caveats

- Every built-in price is a **rough public-list estimate** as of 2026-12, exposed via
  `ProviderPrice.IsEstimate = true`. They exist so the pipeline has a cost signal before real
  billing data arrives; do not treat them as quotes.
- Overrides are immutable (`WithOverride` returns a new table), so config can load user prices at
  startup without mutating the shared default.
- Unknown provider/model ⇒ `Estimate` returns `null`. Recommended caller behavior: record the line
  with `EstimatedCost = 0` and a provider tag that makes it grep-able, or skip pricing entirely —
  but decide once, in one place.

## 6. Follow-ups (outside this thread's scope)

- [ ] M0-A (PipelineRunner): wire ledger appends at the stage boundaries in §4.
- [ ] M1 (annotation rework): add `promptVersion`/parser-version parameter so parser changes
      invalidate cache keys (§1).
- [ ] M1 (Gateway/BatchRenderer): use the tts cache for resume; cache lives outside the wav output
      dir so re-render fixes survive (§2).
- [ ] M2 (ImageStudio/UI): choose Option A or B from §3 and add the cap gate UI.
- [ ] Infra/config: decide the canonical cache root + ledger path and expose them in settings
      (`Cache:Root`, `Costs:LedgerPath`, `Costs:MonthlyCapUsd`).