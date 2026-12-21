using AudioNovelify.VisualExport;
using Xunit;

namespace AudioNovelify.VisualExport.Tests;

public class TextBubbleRendererTests
{
    [Fact]
    public void Plain_text_passes_through()
    {
        Assert.Equal("Hello world", TextBubbleRenderer.EscapeForDrawText("Hello world"));
    }

    [Fact]
    public void Backslash_is_escaped_first()
    {
        Assert.Equal("\\\\", TextBubbleRenderer.EscapeForDrawText("\\"));
    }

    [Fact]
    public void Colon_is_escaped()
    {
        Assert.Equal(@"Aoi\: hello", TextBubbleRenderer.EscapeForDrawText("Aoi: hello"));
    }

    [Fact]
    public void Apostrophe_closes_and_reopens_quote()
    {
        Assert.Equal(@"it'\''s fine", TextBubbleRenderer.EscapeForDrawText("it's fine"));
    }

    [Fact]
    public void Newline_becomes_literal_backslash_n()
    {
        Assert.Equal(@"one\ntwo", TextBubbleRenderer.EscapeForDrawText("one\ntwo"));
    }

    [Fact]
    public void Carriage_return_is_swallowed()
    {
        Assert.Equal("one\ntwo", TextBubbleRenderer.EscapeForDrawText("one\r\ntwo").Replace("\\n", "\n"));
    }

    [Fact]
    public void Combined_nasty_input()
    {
        var escaped = TextBubbleRenderer.EscapeForDrawText(@"said: it's a ""test""\n done");
        // backslash escaped, colon escaped, apostrophe quote-reopened
        Assert.StartsWith(@"said\:", escaped);
        Assert.Contains(@"it'\''s", escaped);
    }

    [Fact]
    public void Speaker_prefix_formatting()
    {
        Assert.Equal("Aoi\nHello", TextBubbleRenderer.FormatBubbleText("Aoi", "Hello"));
        Assert.Equal("Hello", TextBubbleRenderer.FormatBubbleText(null, "Hello"));
        Assert.Equal("Hello", TextBubbleRenderer.FormatBubbleText("  ", "Hello"));
    }

    [Fact]
    public void Drawtext_filter_is_bottom_centered_with_box()
    {
        var f = TextBubbleRenderer.BuildDrawTextFilter(@"C:\Fonts\Noto.ttf", "Aoi", "Hi: there");
        Assert.StartsWith("drawtext=fontfile='C:/Fonts/Noto.ttf'", f);
        Assert.Contains("text='Aoi\\nHi\\: there'", f);
        Assert.Contains("box=1", f);
        Assert.Contains("boxcolor=black@0.55", f);
        Assert.Contains("x=(w-text_w)/2", f);
        Assert.Contains("y=h-th-40", f);
    }

    [Fact]
    public void Drawtext_filter_requires_font()
    {
        Assert.Throws<ArgumentException>(() => TextBubbleRenderer.BuildDrawTextFilter("", null, "x"));
    }
}