namespace AudioNovelify.Core;

/// <summary>Sanity flags for one rendered chunk, from duration-vs-text math only (no audio IO).</summary>
[Flags]
public enum ChunkSanityFlag
{
    None = 0,

    /// <summary>Chunk text is null/whitespace: nothing should have been rendered.</summary>
    EmptyText = 1,

    /// <summary>Measured audio is empty/near-zero length; almost certainly a failed take.</summary>
    EmptyAudio = 2,

    /// <summary>Text implies far more speech than the audio contains (truncated/clipped take).</summary>
    TooShort = 4,

    /// <summary>Audio is far longer than the text implies (dead air, stutter, or wrong file).</summary>
    TooLong = 8,
}

/// <summary>
/// Duration-vs-text heuristic for per-chunk QA (roadmap M1 ChunkInspector, math half).
/// Speaks in characters per second (CPS): normal speech sits in a wide band
/// (~5-30 CPS for CJK/Latin narration). Outside the band by more than the
/// tolerance, the take is flagged. Pure math; measuring audio lives elsewhere.
/// </summary>
public static class ChunkSanity
{
    public const double MinCharsPerSecond = 5.0;
    public const double MaxCharsPerSecond = 30.0;

    /// <summary>
    /// Evaluates one chunk. <paramref name="durationMs"/> may be negative/zero
    /// (flagged as empty audio). Returns the union of applicable flags.
    /// </summary>
    public static ChunkSanityFlag Evaluate(string? text, double durationMs)
    {
        var flags = ChunkSanityFlag.None;

        var chars = CountSpeaks(text);
        if (chars == 0)
            flags |= ChunkSanityFlag.EmptyText;

        if (!double.IsFinite(durationMs) || durationMs <= 0)
        {
            // A dead chunk is suspicious on its own even if it has text.
            if (chars > 0)
                flags |= ChunkSanityFlag.EmptyAudio;
            return flags;
        }

        if (chars == 0)
            return flags; // empty text with audio: already flagged EmptyText; duration tells us nothing.

        var seconds = durationMs / 1_000.0;
        var cps = chars / seconds;

        // Band with generous margins so fast talkers and slow narrations both pass.
        // Below the band: audio shorter than the text needs -> truncated.
        if (cps > MaxCharsPerSecond)
            flags |= ChunkSanityFlag.TooShort;
        else if (cps < MinCharsPerSecond)
            flags |= ChunkSanityFlag.TooLong;

        return flags;
    }

    /// <summary>
    /// Convenience: evaluates and says whether the chunk looks healthy
    /// (no flags other than the harmless combinations).
    /// </summary>
    public static bool IsSane(string? text, double durationMs) =>
        Evaluate(text, durationMs) == ChunkSanityFlag.None;

    /// <summary>
    /// Counts characters that can plausibly be spoken: letters, digits, CJK and
    /// other non-space, non-punctuation characters. Whitespace and punctuation
    /// are excluded so cue punctuation doesn't skew the CPS band.
    /// </summary>
    public static int CountSpeaks(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        var count = 0;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
                continue;
            if (char.IsPunctuation(c) || char.IsSymbol(c))
                continue;
            count++;
        }
        return count;
    }
}