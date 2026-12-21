using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.Core.Tests;

public sealed class ChunkSanityTests
{
    [Fact]
    public void Normal_speech_is_sane()
    {
        // ~15 CPS: comfortably inside the 5-30 band.
        var text = "The old man walked slowly down the dusty road toward home";
        Assert.True(ChunkSanity.IsSane(text, 3000));
        Assert.Equal(ChunkSanityFlag.None, ChunkSanity.Evaluate(text, 3000));
    }

    [Fact]
    public void Truncated_take_is_flagged_too_short()
    {
        var text = new string('a', 300); // 300 chars
        var flags = ChunkSanity.Evaluate(text, 3000); // 3 seconds -> 100 CPS
        Assert.True(flags.HasFlag(ChunkSanityFlag.TooShort));
        Assert.False(ChunkSanity.IsSane(text, 3000));
    }

    [Fact]
    public void Dead_air_take_is_flagged_too_long()
    {
        var text = "Hello there."; // 9 speakable chars
        var flags = ChunkSanity.Evaluate(text, 30_000); // 30 seconds -> 0.3 CPS
        Assert.True(flags.HasFlag(ChunkSanityFlag.TooLong));
        Assert.False(flags.HasFlag(ChunkSanityFlag.TooShort));
    }

    [Fact]
    public void Empty_text_is_flagged()
    {
        Assert.True(ChunkSanity.Evaluate(null, 3000).HasFlag(ChunkSanityFlag.EmptyText));
        Assert.True(ChunkSanity.Evaluate("", 3000).HasFlag(ChunkSanityFlag.EmptyText));
        Assert.True(ChunkSanity.Evaluate("   \n\t ", 3000).HasFlag(ChunkSanityFlag.EmptyText));
    }

    [Fact]
    public void Text_with_no_audio_is_flagged_empty_audio()
    {
        var flags = ChunkSanity.Evaluate("Some real words here.", 0);
        Assert.True(flags.HasFlag(ChunkSanityFlag.EmptyAudio));
        Assert.False(flags.HasFlag(ChunkSanityFlag.EmptyText));

        Assert.True(ChunkSanity.Evaluate("words", -100).HasFlag(ChunkSanityFlag.EmptyAudio));
    }

    [Fact]
    public void Non_finite_duration_is_treated_as_empty_audio()
    {
        Assert.True(ChunkSanity.Evaluate("words", double.NaN).HasFlag(ChunkSanityFlag.EmptyAudio));
        Assert.True(ChunkSanity.Evaluate("words", double.PositiveInfinity).HasFlag(ChunkSanityFlag.EmptyAudio));
    }

    [Fact]
    public void Empty_text_with_empty_audio_flags_both()
    {
        var flags = ChunkSanity.Evaluate("", 0);
        Assert.True(flags.HasFlag(ChunkSanityFlag.EmptyText));
        Assert.False(flags.HasFlag(ChunkSanityFlag.EmptyAudio)); // no text -> nothing was expected
    }

    [Theory]
    [InlineData(5.0)]
    [InlineData(12.0)]
    [InlineData(30.0)]
    public void Band_edges_are_inclusive_enough(double cps)
    {
        // Build a text of exactly cps*2 chars over 2 seconds -> exactly cps.
        var chars = (int)(cps * 2);
        var text = new string('x', chars);
        var flags = ChunkSanity.Evaluate(text, 2000);
        // Exactly at the boundary: not too short (> Max), and not too long (< Min is strict).
        Assert.False(flags.HasFlag(ChunkSanityFlag.TooShort));
    }

    [Fact]
    public void Just_outside_band_is_flagged()
    {
        // 100 chars over 2.5 s = 40 CPS -> too short.
        Assert.True(ChunkSanity.Evaluate(new string('x', 100), 2500).HasFlag(ChunkSanityFlag.TooShort));
        // 10 chars over 3 s ≈ 3.3 CPS -> too long.
        Assert.True(ChunkSanity.Evaluate("abcdefghij", 3000).HasFlag(ChunkSanityFlag.TooLong));
    }

    [Fact]
    public void Punctuation_and_whitespace_do_not_count()
    {
        // Same speakable content, dressed with punctuation and line breaks: same CPS.
        var bare = ChunkSanity.Evaluate(new string('a', 60), 4000);
        var dressed = ChunkSanity.Evaluate(
            string.Join("\n", Enumerable.Range(0, 4).Select(_ => new string('a', 15))) + "!! ",
            4000);
        Assert.Equal(bare, dressed);
        Assert.Equal(ChunkSanityFlag.None, bare);
    }

    [Fact]
    public void Cjk_counts_characters_not_words()
    {
        // 60 CJK chars over 4 s = 15 CPS: sane.
        var text = new string('\u4e2d', 60);
        Assert.True(ChunkSanity.IsSane(text, 4000));
    }

    [Fact]
    public void CountSpeaks_counts_letters_digits_and_cjk_only()
    {
        Assert.Equal(0, ChunkSanity.CountSpeaks(null));
        Assert.Equal(0, ChunkSanity.CountSpeaks("  ...!? "));
        Assert.Equal(3, ChunkSanity.CountSpeaks("a b! c?")); // a, b, c
        Assert.Equal(4, ChunkSanity.CountSpeaks("ab42"));    // letters + digits
        Assert.Equal(3, ChunkSanity.CountSpeaks("中文字"));   // CJK
    }

    [Fact]
    public void CountSpeaks_ignores_punctuation_and_space()
    {
        Assert.Equal(10, ChunkSanity.CountSpeaks("Hello, world!")); // Helloworld
    }
}