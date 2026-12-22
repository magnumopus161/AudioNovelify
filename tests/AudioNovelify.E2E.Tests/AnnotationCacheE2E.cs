using AudioNovelify.AnnotationStudio;
using AudioNovelify.AnnotationStudio.Parsing;
using Xunit;
using Xunit.Abstractions;

namespace AudioNovelify.E2E.Tests;

/// <summary>
/// Annotation caching end-to-end: a cache hit skips the annotation delegate
/// entirely, and the dedupe pass merges exact duplicates while flagging
/// near-duplicates for human review. Pure product code, no I/O.
/// </summary>
public sealed class AnnotationCacheE2E(ITestOutputHelper output)
{
    [Fact]
    public void CacheHit_SkipsDelegate_DedupeMergesNearDuplicates()
    {
        var cache = new AnnotationCache();
        var delegateCalls = 0;

        // Simulated annotation loop: the delegate is only invoked on a cache miss.
        string Annotate(string sectionText, int sectionIndex, string modelId)
        {
            var key = new AnnotationCacheKey(sectionText, sectionIndex, modelId);
            if (cache.TryGet(key, out var cached))
                return cached;

            delegateCalls++;
            var json = $$"""{"section":{{sectionIndex}},"chunks":[{"text":"{{sectionText}}"}]}""";
            cache.Set(key, json);
            return json;
        }

        const string model = "test-model-v1";
        var sectionA = "Rain hammered the rooftop while Minh counted the locks of door after door.";
        var sectionB = "Dawn broke over the harbor, and the boats came home one by one.";

        // First pass: misses, delegate runs.
        var firstA = Annotate(sectionA, 0, model);
        var firstB = Annotate(sectionB, 1, model);
        Assert.Equal(2, delegateCalls);
        Assert.Equal(2, cache.Count);

        // Second pass: identical inputs hit the cache; delegate must NOT run.
        var secondA = Annotate(sectionA, 0, model);
        var secondB = Annotate(sectionB, 1, model);
        Assert.Equal(2, delegateCalls); // unchanged: cache skipped the delegate
        Assert.Equal(firstA, secondA);
        Assert.Equal(firstB, secondB);

        // A model swap invalidates keys: same text, different model = miss.
        Annotate(sectionA, 0, "test-model-v2");
        Assert.Equal(3, delegateCalls);

        // A different section index for the same text is a different key.
        Annotate(sectionA, 1, model);
        Assert.Equal(4, delegateCalls);
        Assert.Equal(4, cache.Count);

        // Content-addressed determinism: same inputs, same key.
        var k1 = AnnotationCache.ComputeKey(new AnnotationCacheKey(sectionA, 0, model));
        var k2 = AnnotationCache.ComputeKey(new AnnotationCacheKey(sectionA, 0, model));
        Assert.Equal(k1, k2);
        Assert.Equal(64, k1.Length);

        // ---- Dedupe: exact duplicates merge, near-duplicates flag ----
        var deduper = new RowDeduper();
        ParsedLine Line(string text) => new()
        {
            Text = text,
            Kind = LineKind.Narration,
            Speaker = "NARRATOR",
            Confidence = 1.0,
            TagKind = TagKind.None,
            SourceStart = 0,
            SourceLength = text.Length,
            QuoteKind = default,
        };

        var lines = new[]
        {
            Line("The harbor lights flickered once and then went dark."),   // kept
            Line("the   harbor lights flickered ONCE and then went DARK."), // exact dup (case/whitespace) -> merged
            // Near but under threshold (Dice < 0.95): kept, unflagged.
            Line("The harbor lights flickered once, then went dark..."),
            // True near-dup of line 0 (final period -> exclamation, Dice 0.98 > 0.95):
            // kept + flagged for human review.
            Line("The harbor lights flickered once and then went dark!"),
            Line("A entirely different sentence about the morning tide."),  // kept
        };

        var result = deduper.Dedupe(lines);
        Assert.Equal(4, result.Kept.Count);
        Assert.Single(result.Merged);
        Assert.Equal(lines[0].Text, result.Kept[0].Text); // first of run survives
        Assert.Single(result.Flagged);
        Assert.Equal(lines[3].Text, result.Flagged[0].Text);

        output.WriteLine(
            $"Cache: delegate ran {delegateCalls} times for 6 requests (2 hits, skips verified). " +
            $"Dedupe: kept {result.Kept.Count}, merged {result.Merged.Count}, flagged {result.Flagged.Count}.");
    }
}