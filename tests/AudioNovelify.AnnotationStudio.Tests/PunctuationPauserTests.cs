using Xunit;

namespace AudioNovelify.AnnotationStudio.Tests;

public class PunctuationPauserTests
{
    [Fact]
    public void Comma_Produces_200ms_Cue()
    {
        var cues = PunctuationPauser.Analyze("Wait, okay.");
        var comma = Assert.Single(cues, c => c.Kind == "comma");
        Assert.Equal(PunctuationPauser.CommaGapMs, comma.GapMs);
        Assert.Equal(5, comma.IndexAfterPunctuation); // after "Wait,"
    }

    [Fact]
    public void Period_Produces_450ms_Cue()
    {
        var cues = PunctuationPauser.Analyze("It ends here.");
        var sentence = Assert.Single(cues, c => c.Kind == "sentence");
        Assert.Equal(PunctuationPauser.SentenceGapMs, sentence.GapMs);
        Assert.Equal(13, sentence.IndexAfterPunctuation); // after "It ends here."
    }

    [Fact]
    public void Ellipsis_Produces_800ms_Cue()
    {
        var cues = PunctuationPauser.Analyze("But where... oh well.");
        var ellipsis = Assert.Single(cues, c => c.Kind == "ellipsis");
        Assert.Equal(PunctuationPauser.EllipsisGapMs, ellipsis.GapMs);
    }

    [Fact]
    public void Unicode_Ellipsis_Produces_800ms_Cue()
    {
        var cues = PunctuationPauser.Analyze("Um… I don't know.");
        Assert.Single(cues, c => c.Kind == "ellipsis");
    }

    [Fact]
    public void Four_Dots_Collapse_To_One_Ellipsis_Cue()
    {
        var cues = PunctuationPauser.Analyze("Wait.... what?");
        Assert.Single(cues, c => c.Kind == "ellipsis");
        Assert.Equal(1, cues.Count(c => c.Kind == "sentence")); // the "?"
    }

    [Fact]
    public void Paragraph_Break_Produces_1000ms_Cue()
    {
        var cues = PunctuationPauser.Analyze("First line.\n\nSecond line.");
        var paragraph = Assert.Single(cues, c => c.Kind == "paragraph");
        Assert.Equal(PunctuationPauser.ParagraphGapMs, paragraph.GapMs);
    }

    [Fact]
    public void Crlf_Crlf_Paragraph_Break_Detected()
    {
        var cues = PunctuationPauser.Analyze("Line one.\r\n\r\nLine two.");
        Assert.Contains(cues, c => c.Kind == "paragraph");
    }

    [Fact]
    public void Single_Newline_Is_Not_A_Pause_Cue()
    {
        var cues = PunctuationPauser.Analyze("Line one\nLine two.");
        Assert.DoesNotContain(cues, c => c.Kind == "paragraph");
    }

    [Fact]
    public void Cjk_Punctuation_Detected()
    {
        var cues = PunctuationPauser.Analyze("你好，世界。真的吗？");
        Assert.Contains(cues, c => c.Kind == "comma");   // ，
        Assert.Contains(cues, c => c.Kind == "sentence"); // 。 and ？
        Assert.Equal(2, cues.Count(c => c.Kind == "sentence"));
    }

    [Fact]
    public void Vietnamese_Comma_Detected()
    {
        var cues = PunctuationPauser.Analyze("Chào, bạn nhé.");
        Assert.Contains(cues, c => c.Kind == "comma");
    }

    [Theory]
    [InlineData(null, 450)]
    [InlineData("neutral", 450)]
    [InlineData("happy", 450)]
    [InlineData("angry", 518)]   // 450 * 1.15
    [InlineData("fear", 518)]
    [InlineData("tense", 518)]
    [InlineData("tender", 585)]  // 450 * 1.30
    [InlineData("sad", 585)]
    public void Sentence_Gap_Scales_With_Emotion(string? emotion, int expected)
    {
        var cues = PunctuationPauser.Analyze("Done.", emotion);
        var sentence = Assert.Single(cues, c => c.Kind == "sentence");
        Assert.Equal(expected, sentence.GapMs);
    }

    [Fact]
    public void ComputePauseAfterMs_Returns_Last_Cue()
    {
        Assert.Equal(PunctuationPauser.SentenceGapMs, PunctuationPauser.ComputePauseAfterMs("Hi there. How are you?"));
        // Last cue is the final period (450 ms); the paragraph gap is mid-text.
        Assert.Equal(PunctuationPauser.SentenceGapMs, PunctuationPauser.ComputePauseAfterMs("Bye.\n\nThe end."));
        Assert.Equal(PunctuationPauser.ParagraphGapMs, PunctuationPauser.ComputePauseAfterMs("Bye.\n\n"));
        Assert.Null(PunctuationPauser.ComputePauseAfterMs("no punctuation at all"));
    }

    [Fact]
    public void Analyze_Handles_Empty_And_Null()
    {
        Assert.Empty(PunctuationPauser.Analyze(""));
        Assert.Throws<ArgumentNullException>(() => PunctuationPauser.Analyze(null!));
    }

    [Fact]
    public void Cues_Are_Ordered_By_Position()
    {
        var cues = PunctuationPauser.Analyze("One, two. Three!\n\nFour?");
        var positions = cues.Select(c => c.IndexAfterPunctuation).ToList();
        Assert.Equal(positions.OrderBy(p => p), positions);
    }
}