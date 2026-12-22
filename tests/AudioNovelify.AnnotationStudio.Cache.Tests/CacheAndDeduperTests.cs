using AudioNovelify.AnnotationStudio;
using AudioNovelify.AnnotationStudio.Parsing;
using Xunit;

namespace AudioNovelify.AnnotationStudio.Cache.Tests;

public class AnnotationCacheTests
{
    private static AnnotationCacheKey Key(
        string text = "The rain fell.", int sectionIndex = 3, string model = "model-x") =>
        new(text, sectionIndex, model);

    [Fact]
    public void Set_then_TryGet_returns_stored_json()
    {
        var cache = new AnnotationCache();
        var key = Key();
        cache.Set(key, "{\"chunks\":[]}");

        Assert.True(cache.TryGet(key, out var json));
        Assert.Equal("{\"chunks\":[]}", json);
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public void TryGet_miss_returns_false()
    {
        var cache = new AnnotationCache();
        Assert.False(cache.TryGet(Key(), out _));
    }

    [Fact]
    public void Hash_is_stable_across_call_and_instance()
    {
        var a = AnnotationCache.ComputeKey(Key());
        var b = new AnnotationCache().GetType() is not null
            ? AnnotationCache.ComputeKey(Key())
            : throw new InvalidOperationException();
        Assert.Equal(a, b);
        Assert.Equal(64, a.Length);
        Assert.Matches("^[0-9a-f]{64}$", a);
    }

    [Fact]
    public void Hash_is_field_order_and_boundary_safe()
    {
        // Length-prefixing: shifting characters between fields must not collide.
        var a = AnnotationCache.ComputeKey(new AnnotationCacheKey("ab", 12, "c"));
        var b = AnnotationCache.ComputeKey(new AnnotationCacheKey("a", 12, "bc"));
        Assert.NotEqual(a, b);

        // Different section index or model changes the key.
        Assert.NotEqual(
            AnnotationCache.ComputeKey(Key(sectionIndex: 1)),
            AnnotationCache.ComputeKey(Key(sectionIndex: 2)));
        Assert.NotEqual(
            AnnotationCache.ComputeKey(Key(model: "m1")),
            AnnotationCache.ComputeKey(Key(model: "m2")));
    }

    [Fact]
    public void Separator_characters_in_text_cannot_shift_the_hash()
    {
        // Text containing pipes and length markers is length-prefixed, so no reparse ambiguity.
        var x = AnnotationCache.ComputeKey(new AnnotationCacheKey("a|5|hello", 0, "m"));
        var y = AnnotationCache.ComputeKey(new AnnotationCacheKey("a|5|hello", 0, "m"));
        Assert.Equal(x, y);
        Assert.NotEqual(
            AnnotationCache.ComputeKey(new AnnotationCacheKey("a|5|hello", 0, "m")),
            AnnotationCache.ComputeKey(new AnnotationCacheKey("a|5|hellO", 0, "m")));
    }

    [Fact]
    public void Remove_and_Clear_work()
    {
        var cache = new AnnotationCache();
        cache.Set(Key(), "v1");
        Assert.True(cache.Remove(Key()));
        Assert.False(cache.Remove(Key()));
        cache.Set(Key(), "v2");
        cache.Clear();
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void Canonical_string_exposes_the_wire_format()
    {
        var s = AnnotationCache.BuildCanonicalString(new AnnotationCacheKey("hi", 2, "m"));
        Assert.Equal("anv-annotation-v1|2|hi|2|1|m", s);
    }
}

public class RowDeduperTests
{
    private static ParsedLine Line(string text, string speaker = "NARRATOR") =>
        new() { Text = text, Kind = LineKind.Narration, Speaker = speaker, Confidence = 0.9 };

    private readonly RowDeduper _deduper = new();

    [Fact]
    public void Exact_duplicate_after_whitespace_and_case_folding_is_merged()
    {
        var result = _deduper.Dedupe([
            Line("The rain fell."),
            Line("the   rain FELL."),   // same after normalize
            Line("Something else."),
        ]);

        Assert.Equal(2, result.Kept.Count);
        Assert.Single(result.Merged);
        Assert.Equal("the   rain FELL.", result.Merged[0].Text);
        Assert.Empty(result.Flagged);
    }

    [Fact]
    public void Run_of_identical_lines_keeps_first_merges_rest()
    {
        var result = _deduper.Dedupe([Line("Same line."), Line("Same line."), Line("Same line.")]);
        Assert.Single(result.Kept);
        Assert.Equal(2, result.Merged.Count);
        Assert.Equal("Same line.", result.Kept[0].Text);
    }

    [Fact]
    public void Near_duplicate_is_kept_and_flagged()
    {
        var result = _deduper.Dedupe([
            Line("The old clock ticked past midnight again."),
            Line("The old clock ticked past midnight again!"),  // one char different
        ]);

        Assert.Equal(2, result.Kept.Count);
        Assert.Empty(result.Merged);
        Assert.Single(result.Flagged);
        Assert.Equal("The old clock ticked past midnight again!", result.Flagged[0].Text);
    }

    [Fact]
    public void Short_lines_are_exempt_from_fuzzy_matching()
    {
        // False-positive guard: "No." vs "No!" normalize equal-ish but short; and
        // "he left" vs "we left" would fuzzy-match on bigrams — neither should merge
        // or flag purely on fuzzy evidence.
        var result = _deduper.Dedupe([
            Line("No."),
            Line("No!"),
            Line("he left"),
            Line("we left"),
        ]);

        Assert.Equal(4, result.Kept.Count);
        Assert.Empty(result.Merged);
        Assert.Empty(result.Flagged);
    }

    [Fact]
    public void Short_lines_still_exact_merge()
    {
        var result = _deduper.Dedupe([Line("No."), Line("no.  ")]);
        Assert.Single(result.Kept);
        Assert.Single(result.Merged);
    }

    [Fact]
    public void Clearly_different_lines_pass_through()
    {
        var result = _deduper.Dedupe([
            Line("The city slept under a thin coat of snow."),
            Line("Somewhere a dog barked twice and fell silent."),
        ]);
        Assert.Equal(2, result.Kept.Count);
        Assert.Empty(result.Merged);
        Assert.Empty(result.Flagged);
    }

    [Fact]
    public void Empty_input_returns_empty_result()
    {
        var result = _deduper.Dedupe([]);
        Assert.Empty(result.Kept);
        Assert.Empty(result.Merged);
        Assert.Empty(result.Flagged);
    }

    [Fact]
    public void Normalizer_folds_case_and_whitespace_only()
    {
        Assert.Equal("hello world", RowDeduper.Normalize("  HeLLo \t WORLD "));
        Assert.Equal(string.Empty, RowDeduper.Normalize("   "));
        Assert.Equal(string.Empty, RowDeduper.Normalize(null));
    }

    [Fact]
    public void Bigram_similarity_bounds()
    {
        Assert.Equal(1.0, RowDeduper.BigramSimilarity("abc", "abc"));
        Assert.Equal(0.0, RowDeduper.BigramSimilarity("abcdef", "uvwxyz"));
        Assert.Equal(0.0, RowDeduper.BigramSimilarity("a", "b"));
        Assert.Equal(1.0, RowDeduper.BigramSimilarity("", ""));
        // "abcd" vs "abce": bigrams ab,bc,cd vs ab,bc,ce -> shared 2 -> 2*2/(3+3) = 2/3
        Assert.Equal(2.0 / 3.0, RowDeduper.BigramSimilarity("abcd", "abce"), 6);
    }
}

public class SectionAnnotationCacheTests
{
    private const string Model = "test-model";
    private const string Json = "{\"chunks\":[{\"speaker\":\"LAN\",\"text\":\"hi\"}]}";

    [Fact]
    public async Task Cache_hit_skips_delegate()
    {
        var calls = 0;
        var wrapper = new SectionAnnotationCache(
            new AnnotationCache(), Model, (_, _) =>
            {
                calls++;
                return Task.FromResult<string?>(Json);
            });

        var first = await wrapper.AnnotateAsync("scene text", 0);
        var second = await wrapper.AnnotateAsync("scene text", 0);

        Assert.Equal(Json, first);
        Assert.Equal(Json, second);
        Assert.Equal(1, calls);
        Assert.Equal(1, wrapper.MissCount);
        Assert.Equal(1, wrapper.HitCount);
    }

    [Fact]
    public async Task Cache_miss_falls_through_to_delegate()
    {
        var wrapper = new SectionAnnotationCache(
            new AnnotationCache(), Model, (_, _) => Task.FromResult<string?>(Json));

        var result = await wrapper.AnnotateAsync("different scene", 0);
        Assert.Equal(Json, result);
        Assert.Equal(1, wrapper.MissCount);
        Assert.Equal(0, wrapper.HitCount);
    }

    [Fact]
    public async Task Different_section_index_is_a_different_key()
    {
        var seen = new List<int>();
        var wrapper = new SectionAnnotationCache(
            new AnnotationCache(), Model, (key, _) =>
            {
                seen.Add(key.SectionIndex);
                return Task.FromResult<string?>(Json);
            });

        await wrapper.AnnotateAsync("same text", 0);
        await wrapper.AnnotateAsync("same text", 1);
        Assert.Equal([0, 1], seen);
    }

    [Fact]
    public async Task Different_model_id_invalidates()
    {
        var cache = new AnnotationCache();
        var v1 = new SectionAnnotationCache(cache, "model-a", (_, _) => Task.FromResult<string?>("A"));
        var v2 = new SectionAnnotationCache(cache, "model-b", (_, _) => Task.FromResult<string?>("B"));

        Assert.Equal("A", await v1.AnnotateAsync("text", 0));
        Assert.Equal("B", await v2.AnnotateAsync("text", 0)); // must NOT return "A"
    }

    [Fact]
    public async Task Null_or_empty_delegate_result_is_not_cached()
    {
        var calls = 0;
        var wrapper = new SectionAnnotationCache(
            new AnnotationCache(), Model, (_, _) =>
            {
                calls++;
                return Task.FromResult<string?>(null);
            });

        await wrapper.AnnotateAsync("text", 0);
        await wrapper.AnnotateAsync("text", 0);
        Assert.Equal(2, calls); // degraded answer must not be frozen
        Assert.Equal(0, wrapper.HitCount);
    }

    [Fact]
    public async Task Delegate_exception_propagates_and_is_not_cached()
    {
        var calls = 0;
        var wrapper = new SectionAnnotationCache(
            new AnnotationCache(), Model, (_, _) =>
            {
                calls++;
                throw new InvalidOperationException("transport");
            });

        await Assert.ThrowsAsync<InvalidOperationException>(() => wrapper.AnnotateAsync("text", 0));
        await Assert.ThrowsAsync<InvalidOperationException>(() => wrapper.AnnotateAsync("text", 0));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Cancellation_token_reaches_delegate()
    {
        using var cts = new CancellationTokenSource();
        bool canBeCanceled = false;
        var wrapper = new SectionAnnotationCache(
            new AnnotationCache(), Model, (_, ct) =>
            {
                canBeCanceled = ct.CanBeCanceled;
                return Task.FromResult<string?>(Json);
            });

        await wrapper.AnnotateAsync("text", 0, cts.Token);
        Assert.True(canBeCanceled);
    }
}