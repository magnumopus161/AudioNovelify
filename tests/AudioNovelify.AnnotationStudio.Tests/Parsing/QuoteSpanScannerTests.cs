using AudioNovelify.AnnotationStudio.Parsing;
using Xunit;

namespace AudioNovelify.AnnotationStudio.Tests.Parsing;

public class QuoteSpanScannerTests
{
    // ---------- EN ----------

    [Fact]
    public void StraightQuotes_PairedInOpenContext_AreSpans()
    {
        var result = QuoteSpanScanner.Scan("She said \"hello there\" and left.");
        var span = Assert.Single(result.Spans);
        Assert.Equal(QuoteKind.StraightDouble, span.Kind);
        Assert.Equal("hello there", span.Content.Trim('"'));
        Assert.False(span.Unclosed);
        Assert.Equal(1.0, span.Confidence);
    }

    // A straight single quote immediately after a word char is a possessive/contraction
    // mark, never an opener. (Quote-after-whitespace still opens, covered above.)
    [Fact]
    public void StraightQuote_ApostropheAfterWordChar_IsStrayNotOpener()
    {
        var result = QuoteSpanScanner.Scan("the boys' ball dropped");
        Assert.Empty(result.Spans);
        Assert.Equal(1, result.StrayQuotes);
    }

    [Fact]
    public void StraightQuote_ContractionAfterWordChar_IsStrayNotOpener()
    {
        var result = QuoteSpanScanner.Scan("don't panic\"");
        Assert.Empty(result.Spans); // the lone trailing \" is a stray too
        Assert.Equal(2, result.StrayQuotes);
    }

    [Fact]
    public void StraightDouble_AfterWordChar_IsStrayNotOpener()
    {
        // OCR'd/fan-translated style: a double quote after a word char is not an opener.
        var result = QuoteSpanScanner.Scan("the word" + "\"" + " then more");
        Assert.Empty(result.Spans);
        Assert.Equal(1, result.StrayQuotes);
    }

    [Fact]
    public void CurlyDouble_EN_PairsCleanly()
    {
        var result = QuoteSpanScanner.Scan("He said \u201Chello world\u201D softly.");
        var span = Assert.Single(result.Spans);
        Assert.Equal(QuoteKind.CurlyDouble, span.Kind);
        Assert.False(span.Unclosed);
    }

    [Fact]
    public void NestedSingleInsideDouble_IsMarkedNested()
    {
        var result = QuoteSpanScanner.Scan("She said \u201Cwell \u2018hi\u2019 there\u201D loudly.");
        var outer = result.Spans.Single(s => s.Kind == QuoteKind.CurlyDouble);
        var inner = result.Spans.Single(s => s.Kind == QuoteKind.CurlySingle);
        Assert.False(outer.Nested);
        Assert.True(inner.Nested);
        Assert.True(inner.Start > outer.Start && inner.Start + inner.Length <= outer.Start + outer.Length);
    }

    [Fact]
    public void StraightDoubleNestedInsideStraightDouble_NestingPassHandlesIt()
    {
        // "outer 'inner' end" — single quotes inside straight doubles are CurlySingle spans.
        var result = QuoteSpanScanner.Scan("\"outer 'inner' end\"");
        var outer = result.Spans.Single(s => s.Kind == QuoteKind.StraightDouble);
        var inner = result.Spans.Single(s => s.Kind == QuoteKind.CurlySingle);
        Assert.True(inner.Nested);
    }

    [Fact]
    public void UnclosedQuote_ClosesAtEof_WithLowConfidence()
    {
        var result = QuoteSpanScanner.Scan("She said \"hello there and never closed");
        var span = Assert.Single(result.Spans);
        Assert.True(span.Unclosed);
        Assert.Equal(0.6, span.Confidence);
    }

    [Fact]
    public void UnclosedQuote_ClosesAtBlankLine()
    {
        var result = QuoteSpanScanner.Scan("She said \"hello\n\nNext paragraph here.");
        var span = Assert.Single(result.Spans);
        Assert.True(span.Unclosed);
        Assert.DoesNotContain("Next paragraph", span.Content);
    }

    // ---------- JA ----------

    [Fact]
    public void JaCornerBrackets_PairCleanly()
    {
        var result = QuoteSpanScanner.Scan("\u300C\u3053\u3093\u306B\u3061\u306F\u300D\u5f7c\u306f\u8a00\u3063\u305f\u3002");
        var span = Assert.Single(result.Spans);
        Assert.Equal(QuoteKind.Corner, span.Kind);
        Assert.Equal(1.0, span.Confidence);
    }

    [Fact]
    public void JaDoubleCornerNestsInsideCorner()
    {
        var result = QuoteSpanScanner.Scan("\u300C\u300E\u5185\u56DE\u308A\u300F\u3068\u8a00\u3063\u305f\u300D");
        var outer = result.Spans.Single(s => s.Kind == QuoteKind.Corner);
        var inner = result.Spans.Single(s => s.Kind == QuoteKind.DoubleCorner);
        Assert.True(inner.Nested);
    }

    [Fact]
    public void JaDoubleCornerAlone_IsSpan()
    {
        var result = QuoteSpanScanner.Scan("\u300E\u4e8c\u91cd\u5854\u300F");
        var span = Assert.Single(result.Spans);
        Assert.Equal(QuoteKind.DoubleCorner, span.Kind);
    }

    [Fact]
    public void JaCloseWithoutOpen_IsStrayNotThrow()
    {
        var result = QuoteSpanScanner.Scan("\u305d\u308c\u306f\u300D\u304a\u304b\u3057\u3044\u3002");
        Assert.Empty(result.Spans);
        Assert.Equal(1, result.StrayQuotes);
    }

    // ---------- VI ----------

    [Fact]
    public void ViStraightQuotes_ViaOpenContext()
    {
        var result = QuoteSpanScanner.Scan("Minh n\u00f3i: \"\u0110i th\u00f4i!\" r\u1ed3i b\u1ed1t \u0111i.");
        var span = Assert.Single(result.Spans);
        Assert.Equal(QuoteKind.StraightDouble, span.Kind);
        Assert.Equal(1.0, span.Confidence);
    }

    [Fact]
    public void ViCurlyQuotes_PairCleanly()
    {
        var result = QuoteSpanScanner.Scan("Lan k\u1ec3: \u201CM\u00ecnh \u0103n c\u01a1m ch\u01b0a?\u201D");
        var span = Assert.Single(result.Spans);
        Assert.Equal(QuoteKind.CurlyDouble, span.Kind);
    }

    // ---------- ZH ----------

    [Fact]
    public void ZhCurlyDoublePairs_CurlySingleNests()
    {
        var result = QuoteSpanScanner.Scan("\u4ed6\u8bf4\uff1a\u201c\u4f60\u597d\u2018\u5c0f\u660e\u2019\u554a\u201d\u3002");
        var outer = result.Spans.Single(s => s.Kind == QuoteKind.CurlyDouble);
        // ZH nested singles reuse the curly single chars; the scanner labels them CurlySingle
        // inside a double, or Single at top level. Accept either, require nesting.
        var inner = result.Spans.Single(s => s.Kind is QuoteKind.CurlySingle or QuoteKind.Single);
        Assert.True(inner.Nested);
        // The inner span's content must be strictly inside the outer span's content.
        Assert.True(inner.Start > outer.Start && inner.Start + inner.Length <= outer.Start + outer.Length);
    }

    [Fact]
    public void ZhCornerBrackets_PairCleanly()
    {
        var result = QuoteSpanScanner.Scan("\u5979\u8bf4\uff1a\u300c\u4f60\u597d\u300d\u3002");
        var span = Assert.Single(result.Spans);
        Assert.Equal(QuoteKind.Corner, span.Kind);
    }

    // ---------- Guillemets / misc ----------

    [Fact]
    public void Guillemets_PairCleanly()
    {
        var result = QuoteSpanScanner.Scan("Il dit \u00abbonjour\u00bb et part.");
        var span = Assert.Single(result.Spans);
        Assert.Equal(QuoteKind.Guillemet, span.Kind);
    }

    [Fact]
    public void EmptyOrNullInput_ReturnsEmptyNeverThrows()
    {
        Assert.Empty(QuoteSpanScanner.Scan(null).Spans);
        Assert.Empty(QuoteSpanScanner.Scan(string.Empty).Spans);
        Assert.Empty(QuoteSpanScanner.Scan("no quotes here").Spans);
    }

    [Fact]
    public void GarbageInput_NeverThrows()
    {
        // Every quote char unpaired, mixed, contradictory.
        var result = QuoteSpanScanner.Scan("\u201D\u201D\u300F\u00BB\"'\"'\u300D\u300F\u00ab\u300D\u2018\u2019'");
        // Whatever it finds must not throw and confidence must stay in range.
        Assert.All(result.Spans, s => Assert.InRange(s.Confidence, 0.0, 1.0));
    }

    [Fact]
    public void ParagraphStart_IsTrackedPerSpan()
    {
        var result = QuoteSpanScanner.Scan("First para \"one\".\n\nSecond para \"two\" here.");
        Assert.Equal(2, result.Spans.Count);
        Assert.Equal(0, result.Spans[0].ParagraphStart);
        Assert.True(result.Spans[1].ParagraphStart > 0);
    }

    [Fact]
    public void AverageConfidence_ReflectsUnclosedSpans()
    {
        var result = QuoteSpanScanner.Scan("\"clean\" and \"unclosed at eof");
        Assert.Equal(2, result.Spans.Count);
        Assert.True(result.AverageConfidence < 1.0);
        Assert.True(result.AverageConfidence > 0.0);
    }

    [Fact]
    public void SpanSourceRange_MatchesTextSlice()
    {
        const string text = "A \"quoted bit\" B";
        var result = QuoteSpanScanner.Scan(text);
        var span = Assert.Single(result.Spans);
        Assert.Equal(text.Substring(span.Start, span.Length), span.Content);
    }
}