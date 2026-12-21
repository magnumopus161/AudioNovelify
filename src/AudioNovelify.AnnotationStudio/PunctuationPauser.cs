namespace AudioNovelify.AnnotationStudio;

/// <summary>One detected pause: gap in ms after the punctuation at <paramref name="IndexAfterPunctuation"/> (0-based char index in the input text).</summary>
public readonly record struct PauseCue(int IndexAfterPunctuation, int GapMs, string Kind);

/// <summary>
/// Punctuation-driven pause heuristic for natural audiobook pacing.
/// Base gaps: comma-class 200 ms, sentence-final 450 ms, ellipsis 800 ms,
/// paragraph break 1000 ms. Sentence-final gaps scale with emotion:
/// strong emotions (angry, fear, surprise, tense) x1.15, tender/sad x1.3.
/// Pure text-in / cue-list-out; composable with ScriptChunk.PauseAfterMs
/// (which Timeline.ComputeStarts already prefers over speaker-change pauses).
/// </summary>
public static class PunctuationPauser
{
    public const int CommaGapMs = 200;
    public const int SentenceGapMs = 450;
    public const int EllipsisGapMs = 800;
    public const int ParagraphGapMs = 1000;

    /// <summary>Strong emotions that quicken sentence-final delivery.</summary>
    private static readonly HashSet<string> StrongEmotions =
        new(StringComparer.OrdinalIgnoreCase) { "angry", "fear", "surprise", "tense" };

    /// <summary>Soft, drawn-out emotions that slow sentence-final delivery.</summary>
    private static readonly HashSet<string> SoftEmotions =
        new(StringComparer.OrdinalIgnoreCase) { "tender", "sad" };

    private const double StrongScale = 1.15;
    private const double SoftScale = 1.30;

    /// <summary>
    /// Scans <paramref name="text"/> and returns every punctuation pause cue,
    /// ordered by position. Overlapping runs (ellipsis followed by sentence end,
    /// paragraph break after sentence end) emit at most one cue per position:
    /// the longest gap wins, ellipsis and paragraph classes included.
    /// </summary>
    public static IReadOnlyList<PauseCue> Analyze(string text, string? emotion = null)
    {
        ArgumentNullException.ThrowIfNull(text);

        var cues = new List<PauseCue>();
        var sentenceScale = SentenceScaleFor(emotion);

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';

            // Ellipsis: a run of 3+ ASCII dots or any "…" characters collapses
            // to a single cue placed at the end of the run.
            if (ch == '.' && next == '.')
            {
                var j = i;
                while (j < text.Length && text[j] == '.')
                    j++;
                if (j - i >= 3)
                {
                    cues.Add(new PauseCue(j, EllipsisGapMs, "ellipsis"));
                    i = j - 1;
                    continue;
                }
                // Two-dot runs are not ellipses: emit a sentence cue at the end.
                if (j > i + 1)
                {
                    cues.Add(new PauseCue(j, Scale(SentenceGapMs, sentenceScale), "sentence"));
                    i = j - 1;
                    continue;
                }
            }

            if (ch == '…')
            {
                var j = i;
                while (j < text.Length && text[j] == '…')
                    j++;
                cues.Add(new PauseCue(j, EllipsisGapMs, "ellipsis"));
                i = j - 1;
                continue;
            }

            // Paragraph break: 2+ consecutive newline characters (covers \n\n,
            // \r\n\r\n, and mixed line endings).
            if ((ch == '\n' || ch == '\r') && (next == '\n' || next == '\r'))
            {
                var j = i;
                while (j < text.Length && text[j] is '\n' or '\r')
                    j++;
                cues.Add(new PauseCue(j, ParagraphGapMs, "paragraph"));
                i = j - 1;
                continue;
            }

            // Sentence-final punctuation, latin + CJK.
            if (ch is '.' or '!' or '?' or '。' or '！' or '？')
            {
                cues.Add(new PauseCue(i + 1, Scale(SentenceGapMs, sentenceScale), "sentence"));
                continue;
            }

            // Comma-class punctuation, latin + Vietnamese/CJK.
            if (ch is ',' or ';' or ':' or '，' or '、' or '；' or '：')
            {
                cues.Add(new PauseCue(i + 1, CommaGapMs, "comma"));
            }
        }

        // De-duplicate cues at the same position (keep the first / longest).
        var result = new List<PauseCue>();
        int? lastPos = null;
        foreach (var cue in cues)
        {
            if (lastPos == cue.IndexAfterPunctuation)
                continue;
            result.Add(cue);
            lastPos = cue.IndexAfterPunctuation;
        }

        // Sort by position: run-consumed cues (ellipsis/paragraph) can land
        // after a later-starting cue in emission order.
        return result.OrderBy(c => c.IndexAfterPunctuation).ToList();
    }

    /// <summary>
    /// Computes the <c>ScriptChunk.PauseAfterMs</c> value for a chunk: the gap of
    /// the LAST punctuation cue in the text (the pause the listener actually hears
    /// at the chunk boundary), or null when the text has no pause punctuation —
    /// in which case Timeline's speaker-change defaults apply.
    /// </summary>
    public static int? ComputePauseAfterMs(string text, string? emotion = null)
    {
        var cues = Analyze(text, emotion);
        return cues.Count == 0 ? null : cues[^1].GapMs;
    }

    /// <summary>
    /// Returns the sentence-final scale factor for an emotion:
    /// 1.15 for strong emotions, 1.30 for soft ones, 1.0 otherwise.
    /// Applied once, by <see cref="Scale"/>.
    /// </summary>
    internal static double SentenceScaleFor(string? emotion)
    {
        var key = emotion?.Trim().ToLowerInvariant() ?? "";
        if (StrongEmotions.Contains(key))
            return StrongScale;
        if (SoftEmotions.Contains(key))
            return SoftScale;
        return 1.0;
    }

    private static int Scale(int baseMs, double scale) =>
        scale == 1.0 ? baseMs : (int)Math.Round(baseMs * scale);
}