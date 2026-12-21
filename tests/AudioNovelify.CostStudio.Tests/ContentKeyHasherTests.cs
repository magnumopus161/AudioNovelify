using AudioNovelify.CostStudio;
using Xunit;

namespace AudioNovelify.CostStudio.Tests;

public class ContentKeyHasherTests
{
    private static ContentKeySpec Spec(
        string text = "hello world",
        string? speaker = "narrator",
        string? emotion = "calm",
        IReadOnlyDictionary<string, string>? parameters = null) =>
        new(text, speaker, emotion, parameters);

    [Fact]
    public void SameInputs_ProduceSameHash()
    {
        var a = ContentKeyHasher.ComputeHash(Spec());
        var b = ContentKeyHasher.ComputeHash(Spec());
        Assert.Equal(a, b);
        Assert.Equal(64, a.Length); // SHA-256 hex
        Assert.Matches("^[0-9a-f]{64}$", a);
    }

    [Fact]
    public void HashIsStableAcrossInstancesAndCalls()
    {
        var hasher1 = ContentKeyHasher.ComputeHash(Spec("text", "s", "e",
            ContentKeyParams.Of(("model", "m1"), ("seed", "42"))));
        var hasher2 = ContentKeyHasher.ComputeHash(Spec("text", "s", "e",
            ContentKeyParams.Of(("model", "m1"), ("seed", "42"))));
        Assert.Equal(hasher1, hasher2);
    }

    [Fact]
    public void ParameterOrder_DoesNotChangeHash()
    {
        var a = ContentKeyHasher.ComputeHash(Spec(parameters:
            ContentKeyParams.Of(("model", "m1"), ("seed", "7"), ("speed", "1.0"))));
        var b = ContentKeyHasher.ComputeHash(Spec(parameters:
            ContentKeyParams.Of(("speed", "1.0"), ("seed", "7"), ("model", "m1"))));
        Assert.Equal(a, b);
    }

    [Fact]
    public void TextChange_ChangesHash()
    {
        var a = ContentKeyHasher.ComputeHash(Spec(text: "one"));
        var b = ContentKeyHasher.ComputeHash(Spec(text: "two"));
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void SpeakerChange_ChangesHash()
    {
        var a = ContentKeyHasher.ComputeHash(Spec(speaker: "alice"));
        var b = ContentKeyHasher.ComputeHash(Spec(speaker: "bob"));
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void EmotionChange_ChangesHash()
    {
        var a = ContentKeyHasher.ComputeHash(Spec(emotion: "angry"));
        var b = ContentKeyHasher.ComputeHash(Spec(emotion: "sad"));
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void ParameterChange_ChangesHash()
    {
        var a = ContentKeyHasher.ComputeHash(Spec(parameters: ContentKeyParams.Of(("model", "m1"))));
        var b = ContentKeyHasher.ComputeHash(Spec(parameters: ContentKeyParams.Of(("model", "m2"))));
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void NullAndEmptySpeaker_AreEquivalent()
    {
        var a = ContentKeyHasher.ComputeHash(Spec(speaker: null));
        var b = ContentKeyHasher.ComputeHash(Spec(speaker: ""));
        Assert.Equal(a, b);
    }

    [Fact]
    public void ConcatenationAmbiguity_IsAvoidedByLengthPrefixes()
    {
        // "ab" + "c" as speaker/text vs "a" + "bc": length prefixes keep these distinct.
        var a = ContentKeyHasher.ComputeHash(Spec(text: "ab", speaker: "c"));
        var b = ContentKeyHasher.ComputeHash(Spec(text: "a", speaker: "bc"));
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void EmptySpec_HashesDeterministically()
    {
        var a = ContentKeyHasher.ComputeHash(new ContentKeySpec(""));
        var b = ContentKeyHasher.ComputeHash(new ContentKeySpec(""));
        Assert.Equal(a, b);
    }

    [Fact]
    public void NullSpec_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => ContentKeyHasher.ComputeHash(null!));
    }

    [Fact]
    public void CanonicalString_ExposesSchemaPrefix()
    {
        var canonical = ContentKeyHasher.BuildCanonicalString(Spec());
        Assert.StartsWith(ContentKeyHasher.SchemaPrefix + "|", canonical);
    }
}