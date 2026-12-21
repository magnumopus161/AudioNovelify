using AudioNovelify.AnnotationStudio.Parsing;
using Xunit;

namespace AudioNovelify.AnnotationStudio.Tests.Parsing;

public class SpeakerTaggerTests
{
    private static QuoteSpan Span(string text, int start) =>
        new(QuoteKind.CurlyDouble, start, 10, text.Substring(start, Math.Min(10, text.Length - start)),
            Nested: false, Unclosed: false, Confidence: 1.0);

    // ---------- EN table ----------

    [Theory]
    [InlineData("\"Stop it.\", John said firmly.", "John", TagKind.Named)]
    [InlineData("Mary asked, \"Where is it?\"", "Mary", TagKind.Named)]
    [InlineData("\"Fine.\", he replied.", "he", TagKind.Pronoun)]
    public void En_TagsTableDriven(string text, string expectedName, TagKind expectedKind)
    {
        var span = new QuoteSpan(QuoteKind.CurlyDouble, text.IndexOf('\u201C') >= 0 ? text.IndexOf('\u201C') : text.IndexOf('"'),
            0, "", false, false, 1.0);
        // Rebuild the span over the actual quote in the fixture.
        span = BuildSpanForQuotes(text);
        var tags = SpeakerTagger.ExtractTags(text, span);
        Assert.Contains(tags, t => t.Name == expectedName && t.Kind == expectedKind);
    }

    [Fact]
    public void En_PronounOnlyTag_LowerBaseConfidenceThanNamed()
    {
        Assert.True(SpeakerTagger.BaseConfidence(TagKind.Pronoun)
            < SpeakerTagger.BaseConfidence(TagKind.Named));
    }

    [Fact]
    public void En_ThoughtVerb_IsDetected()
    {
        Assert.True(SpeakerTagger.HasThoughtVerb("he thought about it"));
        Assert.False(SpeakerTagger.HasThoughtVerb("he said about it"));
    }

    // ---------- VI table ----------

    [Theory]
    [InlineData("Minh n\u00f3i: \"\u0110i th\u00f4i!\"", "Minh", TagKind.Named, "n\u00f3i")]
    [InlineData("Lan th\u00ec th\u1ea7m: \"\u0110\u1eebng \u0111\u00e2u...\"", "Lan", TagKind.Named, "th\u00ec th\u1ea7m")]
    [InlineData("\"C\u1ea9n th\u1eadt.\", H\u00f9ng la l\u00ean.", "H\u00f9ng", TagKind.Named, "la l\u00ean")]
    public void Vi_TagsTableDriven(string text, string expectedName, TagKind expectedKind, string expectedVerb)
    {
        var span = BuildSpanForQuotes(text);
        var tags = SpeakerTagger.ExtractTags(text, span);
        var match = Assert.Single(tags, t => t.Kind == expectedKind && t.Name == expectedName);
        Assert.Equal(expectedVerb, match.Verb);
    }

    [Fact]
    public void Vi_PronounTag_Recognized()
    {
        var text = "\"\u0110\u00e2y l\u00e0.\" h\u1ea5n th\u00fa nh\u1eadn.";
        var span = BuildSpanForQuotes(text);
        var tags = SpeakerTagger.ExtractTags(text, span);
        Assert.Contains(tags, t => t.Kind == TagKind.Pronoun);
    }

    // ---------- JA table ----------

    [Fact]
    public void Ja_TailTag_NameExtracted()
    {
        // 「こんにちは」と太郎は言った。
        var text = "\u300c\u3053\u3093\u306b\u3061\u306f\u300d\u3068\u592a\u90ce\u306f\u8a00\u3063\u305f\u3002";
        var span = BuildSpanForQuotes(text);
        var tags = SpeakerTagger.ExtractTags(text, span);
        Assert.Contains(tags, t => t.Name == "\u592a\u90ce" && t.Kind == TagKind.Named);
    }

    [Fact]
    public void Ja_LeadingTag_NameExtracted()
    {
        // 太郎は「こんにちは」と言った。
        var text = "\u592a\u90ce\u306f\u300c\u3053\u3093\u306b\u3061\u306f\u300d\u3068\u8a00\u3063\u305f\u3002";
        var span = BuildSpanForQuotes(text);
        var tags = SpeakerTagger.ExtractTags(text, span);
        Assert.Contains(tags, t => t.Name == "\u592a\u90ce");
    }

    // ---------- ZH table ----------

    [Fact]
    public void Zh_BeforeTag_NameExtracted()
    {
        // 小明说：“你好。” — the ZH before-tag pattern requires the quote char right
        // after the verb+optional separator; with a fullwidth colon AND a space-free
        // join it must yield the name as Named (colon fallback is the degraded path).
        var text = "\u5c0f\u660e\u8bf4\uff1a\u201c\u4f60\u597d\u3002\u201d";
        var span = BuildSpanForQuotes(text);
        var tags = SpeakerTagger.ExtractTags(text, span);
        Assert.Contains(tags, t => t.Name == "\u5c0f\u660e");
        // Whatever the kind (Named or the colon fallback), the emitted speaker must be
        // the bare name, never name+verb.
        Assert.All(tags.Where(t => t.Name.Contains("\u5c0f\u660e")), t =>
            Assert.Equal("\u5c0f\u660e", t.Name));
    }

    [Fact]
    public void Zh_AfterTag_NameExtracted()
    {
        // “你好”，小红道。
        var text = "\u201c\u4f60\u597d\u3002\u201d\uff0c\u5c0f\u7ea2\u9053\u3002";
        var span = BuildSpanForQuotes(text);
        var tags = SpeakerTagger.ExtractTags(text, span);
        Assert.Contains(tags, t => t.Name == "\u5c0f\u7ea2");
    }

    // ---------- Colon style ----------

    [Fact]
    public void ColonPrefix_ColonStyleSpeaker()
    {
        var text = "Lan: \u201C\u0110i th\u00f4i!\u201D";
        var span = BuildSpanForQuotes(text);
        var tags = SpeakerTagger.ExtractTags(text, span);
        Assert.Contains(tags, t => t.Kind == TagKind.Colon && t.Name == "Lan");
    }

    // ---------- Ambiguity / adjacency ----------

    [Fact]
    public void TagFarFromQuote_NotMatched_AdjacencyWindowRespected()
    {
        // Tag verb buried >MaxAdjacencyChars from the quote edge: no match (R3).
        var filler = new string('x', SpeakerTagger.MaxAdjacencyChars + 10);
        var text = "John said " + filler + " \u201Chello\u201D";
        var span = BuildSpanForQuotes(text);
        var tags = SpeakerTagger.ExtractTags(text, span);
        Assert.DoesNotContain(tags, t => t.Name == "John");
    }

    [Fact]
    public void NoTags_EmptyListNotThrow()
    {
        var text = "Plain text with \u201Cno tags anywhere near\u201D and nothing else.";
        var span = BuildSpanForQuotes(text);
        var tags = SpeakerTagger.ExtractTags(text, span);
        Assert.Empty(tags);
    }

    [Fact]
    public void PronounNames_NeverBecomeNamedSpeakers()
    {
        var text = "\"Go away.\", he said.";
        var span = BuildSpanForQuotes(text);
        var tags = SpeakerTagger.ExtractTags(text, span);
        Assert.DoesNotContain(tags, t => t.Kind == TagKind.Named);
    }

    // helper: locate the quoted span in a fixture (curly double preferred, then straight)
    private static QuoteSpan BuildSpanForQuotes(string text)
    {
        int open = text.IndexOf('\u201C');
        if (open >= 0)
        {
            int close = text.IndexOf('\u201D', open);
            if (close > open)
                return new QuoteSpan(QuoteKind.CurlyDouble, open, close - open + 1,
                    text[open..(close + 1)], false, false, 1.0);
        }
        open = text.IndexOf('"');
        if (open >= 0)
        {
            int close = text.IndexOf('"', open + 1);
            if (close > open)
                return new QuoteSpan(QuoteKind.StraightDouble, open, close - open + 1,
                    text[open..(close + 1)], false, false, 1.0);
        }
        open = text.IndexOf('\u300C');
        if (open >= 0)
        {
            int close = text.IndexOf('\u300D', open);
            if (close > open)
                return new QuoteSpan(QuoteKind.Corner, open, close - open + 1,
                    text[open..(close + 1)], false, false, 1.0);
        }
        throw new InvalidOperationException("fixture has no quote span: " + text);
    }
}