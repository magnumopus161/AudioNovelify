using AudioNovelify.AnnotationStudio.Parsing;
using Xunit;

namespace AudioNovelify.AnnotationStudio.Tests.Parsing;

public class CastResolverTests
{
    // Cast: Lan, Minh, "Nguyen Van A" (all precomposed, written with \u escapes so this
    // file stays pure ASCII and immune to encoding round-trips).
    private static readonly string NguyenVanA =
        "N" + "\u0047" + "uy" + "\u1ec5" + "n V\u0103n A"; // Nguyễn Văn A

    private static CastResolver BuildCast() => new(
        castNames: new[] { "Lan", "Minh", NguyenVanA },
        aliasOf: new Dictionary<string, string>
        {
            ["Minh T\u1ea5n"] = "Minh",
            ["l\u00e2n"] = "Lan",
        });

    [Theory]
    [InlineData("Lan", 0.95)]
    [InlineData("LAN", 0.95)]
    [InlineData("lan", 0.95)]
    [InlineData("minh", 0.95)]
    public void ExactMatch_CaseInsensitive_HighConfidence(string name, double expected)
    {
        var result = BuildCast().Resolve(name, TagKind.Named);
        Assert.True(result.Known);
        Assert.Equal(expected, result.Confidence);
    }

    [Fact]
    public void AliasChain_ResolvesToCanonical_EmitsCanonicalName()
    {
        var result = BuildCast().Resolve("Minh T\u1ea5n", TagKind.Named);
        Assert.True(result.Known);
        Assert.True(result.ViaAlias);
        Assert.Equal("Minh", result.Speaker);
        Assert.Equal(0.90, result.Confidence);
    }

    [Fact]
    public void AliasChain_CaseInsensitive()
    {
        var result = BuildCast().Resolve("MINH t\u1ea5n", TagKind.Named);
        Assert.Equal("Minh", result.Speaker);
    }

    [Fact]
    public void UnknownName_KeptVerbatim_MediumConfidence()
    {
        var result = BuildCast().Resolve("B\u1eafng", TagKind.Named);
        Assert.False(result.Known);
        Assert.Equal("B\u1eafng", result.Speaker);
        Assert.Equal(0.6, result.Confidence);
    }

    [Fact]
    public void NearMatch_EditDistanceOne_KnownLowerConfidence()
    {
        // "Minhh" vs "Minh": one insertion on a 4+ char name -> near match at 0.7.
        var result = BuildCast().Resolve("Minhh", TagKind.Named);
        Assert.True(result.Known);
        Assert.Equal("Minh", result.Speaker);
        Assert.Equal(0.7, result.Confidence);
    }

    [Fact]
    public void NearMatch_DiacriticFolded_Vietnamese()
    {
        // Decomposed form: cast name with e+combining-acute should fold-match "Nguyen Van A".
        var decomposedName = "Nguy" + "e\u0301" + "n V\u0103n A"; // e + combining acute
        var result = BuildCast().Resolve(decomposedName, TagKind.Named);
        Assert.True(result.Known);
        Assert.Equal(NguyenVanA, result.Speaker);
        Assert.Equal(0.7, result.Confidence);
    }

    [Fact]
    public void PronounTag_UsesLastSpeakerHint_CappedConfidence()
    {
        var result = BuildCast().Resolve("he", TagKind.Pronoun, lastSpeakerHint: "Lan");
        Assert.Equal("Lan", result.Speaker);
        Assert.True(result.Confidence <= 0.5);
    }

    [Fact]
    public void PronounTag_NoHint_Narrator()
    {
        var result = BuildCast().Resolve("he", TagKind.Pronoun);
        Assert.Equal("NARRATOR", result.Speaker);
    }

    [Fact]
    public void EmptyResolver_KeepsNamesVerbatim()
    {
        var result = CastResolver.Empty.Resolve("Whoever", TagKind.Named);
        Assert.False(result.Known);
        Assert.Equal("Whoever", result.Speaker);
    }

    [Fact]
    public void NullInputs_NeverThrow()
    {
        var resolver = BuildCast();
        Assert.NotNull(resolver.Resolve(null, TagKind.Named));
        Assert.NotNull(resolver.Resolve("  ", TagKind.None));
        Assert.NotNull(new CastResolver(null, null));
    }

    [Theory]
    [InlineData("Lan", "Lan", true)]
    [InlineData("Lan", "Lon", true)]          // substitution
    [InlineData("Lan", "Lann", true)]         // insertion
    [InlineData("Lan", "lan", true)]          // deletion (case-insensitive)
    [InlineData("Lan", "al", false)]          // two deletions
    [InlineData("Minh", "Minhh", true)]       // insertion
    [InlineData("Minh", "Min", true)]         // deletion
    [InlineData("Minh", "Ninh", true)]        // single substitution
    [InlineData("Minh", "Minh", true)]        // identical
    [InlineData("abc", "abd", true)]
    [InlineData("abc", "xyz", false)]
    public void EditDistance_TableDriven(string a, string b, bool expected)
    {
        Assert.Equal(expected, CastResolver.EditDistanceAtMostOne(a, b));
    }

    [Fact]
    public void NearMatch_ShortName_EdistanceOneNotAccepted()
    {
        // Near-match rule requires names >= 4 chars; "Lan" (3) does not qualify.
        var result = BuildCast().Resolve("Lann", TagKind.Named);
        Assert.False(result.Known);
        Assert.Equal("Lann", result.Speaker);
    }

    [Fact]
    public void FoldDiacritics_RemovesCombiningMarks()
    {
        // "e" + combining acute folds to plain "e" under mark stripping.
        Assert.Equal("Nguyen", CastResolver.FoldDiacritics("Nguy" + "e\u0301" + "n"));
        Assert.Equal(string.Empty, CastResolver.FoldDiacritics(null!));
    }
}