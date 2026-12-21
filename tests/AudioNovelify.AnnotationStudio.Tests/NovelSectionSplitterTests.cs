using Xunit;

namespace AudioNovelify.AnnotationStudio.Tests;

public class NovelSectionSplitterTests
{
    [Fact]
    public void Splits_English_Chapter_Headers()
    {
        var text = """
            Chapter 1 The Beginning
            It was a dark and stormy night. Minh walked home alone.

            Chapter 2 The Meeting
            In the morning, Lan arrived early and waited by the gate.
            """;

        var sections = NovelSectionSplitter.Split(text, tokenBudget: 3000);

        Assert.Equal(2, sections.Count);
        Assert.Equal("Chapter 1 The Beginning", sections[0].Title);
        Assert.Equal("Chapter 2 The Meeting", sections[1].Title);
        Assert.Contains("Minh", sections[0].Text);
        Assert.Contains("Lan", sections[1].Text);
    }

    [Fact]
    public void Splits_Vietnamese_Chuong_Headers()
    {
        var text = """
            Chương 1: Khởi Đầu
            Trời đổ mưa. Minh đi bộ một mình về nhà.

            Chương 2: Cuộc Gặp
            Sáng hôm sau, Lan đến sớm và chờ ở cổng trường.
            """;

        var sections = NovelSectionSplitter.Split(text, tokenBudget: 3000);

        Assert.Equal(2, sections.Count);
        Assert.Contains("Chương", sections[0].Title!);
        Assert.Contains("Chương", sections[1].Title!);
    }

    [Fact]
    public void Splits_Chinese_Di_Header()
    {
        var text = """
            第一章 开始
            天上下着雨。明一个人走回家。

            第2节 相遇
            第二天早上，兰很早就到了校门口等着。
            """;

        var sections = NovelSectionSplitter.Split(text, tokenBudget: 3000);

        Assert.Equal(2, sections.Count);
        Assert.Contains("第一章", sections[0].Title!);
        Assert.Contains("第2节", sections[1].Title!);
    }

    [Fact]
    public void Splits_Episode_Header()
    {
        var text = """
            Episode 12
            The final battle began at dawn.

            Epilogue
            Years later, she remembered.
            """;

        var sections = NovelSectionSplitter.Split(text, tokenBudget: 3000);

        Assert.Equal(2, sections.Count);
        Assert.Equal("Episode 12", sections[0].Title);
        Assert.Equal("Epilogue", sections[1].Title);
    }

    [Fact]
    public void Header_Detection_Rejects_Sentence_Lines()
    {
        Assert.False(NovelSectionSplitter.IsHeaderLine("The chapter closed with rain on the roof."));
        Assert.False(NovelSectionSplitter.IsHeaderLine(""));
        Assert.False(NovelSectionSplitter.IsHeaderLine(null));
        Assert.True(NovelSectionSplitter.IsHeaderLine("Chapter 3"));
        Assert.True(NovelSectionSplitter.IsHeaderLine("Chương mười hai"));
        Assert.True(NovelSectionSplitter.IsHeaderLine("第3回"));
    }

    [Fact]
    public void No_Headers_Yields_Single_Section_For_Short_Text()
    {
        var sections = NovelSectionSplitter.Split("Just some prose. Nothing special here.");
        Assert.Single(sections);
        Assert.Null(sections[0].Title);
    }

    [Fact]
    public void Oversize_Section_Is_Split_Under_Budget()
    {
        // ~40 paragraphs of ~120 chars each => ~1200 tokens, budget 200 tokens.
        var para = new string('x', 100) + ". The rain kept falling on the tin roof all night long.";
        var text = string.Join("\n\n", Enumerable.Repeat(para, 40));

        var sections = NovelSectionSplitter.Split(text, tokenBudget: 200);

        Assert.True(sections.Count > 1);
        Assert.All(sections, s => Assert.True(
            s.TokenEstimate <= 260, // budget plus small paragraph overshoot tolerance
            $"Section {s.Index} estimate {s.TokenEstimate} exceeds budget+tolerance"));

        // No text lost: joined text length matches original (modulo join separators).
        var totalChars = sections.Sum(s => s.Text.Length);
        Assert.InRange(totalChars, text.Length - 50, text.Length + 50);
    }

    [Fact]
    public void Oversize_Cjk_Section_Splits_Without_Loss()
    {
        var para = new string('雨', 500);
        var text = string.Join("\n\n", Enumerable.Repeat(para, 10));

        var sections = NovelSectionSplitter.Split(text, tokenBudget: 600);

        Assert.True(sections.Count >= 10);
        var total = sections.Sum(s => s.Text.Replace("\n", "").Length);
        Assert.Equal(text.Replace("\n", "").Length, total);
    }

    [Fact]
    public void Token_Estimate_Handles_Latin_And_Cjk()
    {
        Assert.Equal(0, NovelSectionSplitter.EstimateTokens(""));
        Assert.Equal(1, NovelSectionSplitter.EstimateTokens("a"));
        Assert.Equal(1, NovelSectionSplitter.EstimateTokens("雨"));
        Assert.True(NovelSectionSplitter.EstimateTokens(new string('a', 400)) >= 100);
    }

    [Fact]
    public void Budget_Must_Be_Positive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => NovelSectionSplitter.Split("text", tokenBudget: 0));
    }

    [Fact]
    public void Sections_Are_Indexed_In_Order()
    {
        var text = string.Join("\n",
            Enumerable.Range(1, 5).Select(i => $"Chapter {i}\nBody text {i}."));
        var sections = NovelSectionSplitter.Split(text, tokenBudget: 3000);
        Assert.Equal([0, 1, 2, 3, 4], sections.Select(s => s.Index));
    }
}