namespace AudioNovelify.Core;

public static class SmartChunker
{
    // Sentence-ending punctuation for split boundaries. CJK ideographic full stop
    // (U+3002) plus latin/ASCII terminators.
    private static readonly char[] SentenceEnders =
    {
        '\u3002', '!', '?', '.',
    };

    public static IReadOnlyList<ScriptChunk> GroupLines(IEnumerable<ScriptChunk> lines, int maxChars = 500)
    {
        var result = new List<ScriptChunk>();
        foreach (var line in lines)
        {
            var pieces = SplitOverlong(line, maxChars);
            foreach (var piece in pieces)
            {
                var prev = result.Count > 0 ? result[result.Count - 1] : null;
                if (prev is not null
                    && SameSpeaker(prev.Speaker, piece.Speaker)
                    && prev.Text.Length + piece.Text.Length <= maxChars)
                {
                    result[^1] = Merge(prev, piece);
                }
                else
                {
                    result.Add(piece);
                }
            }
        }
        return result;
    }

    private static bool SameSpeaker(string? a, string? b) =>
        string.Equals((a ?? string.Empty).Trim(), (b ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase);

    private static ScriptChunk Merge(ScriptChunk first, ScriptChunk second)
    {
        // Emotion: keep the first non-neutral; when both are non-neutral or both
        // neutral, keep the one with the highest intensity.
        var emotion = first.Emotion;
        var intensity = first.Intensity;
        if (IsNeutral(first.Emotion) && !IsNeutral(second.Emotion))
        {
            emotion = second.Emotion;
            intensity = second.Intensity;
        }
        else if (!IsNeutral(first.Emotion) && !IsNeutral(second.Emotion)
            && second.Intensity > first.Intensity)
        {
            emotion = second.Emotion;
            intensity = second.Intensity;
        }

        var instruct = !string.IsNullOrWhiteSpace(first.Instruct) ? first.Instruct : second.Instruct;

        var pause = (first.PauseAfterMs ?? 0) + (second.PauseAfterMs ?? 0);
        var hasPause = first.PauseAfterMs.HasValue || second.PauseAfterMs.HasValue;

        return first with
        {
            Text = first.Text + second.Text,
            Emotion = emotion,
            Intensity = intensity,
            Instruct = instruct,
            PauseAfterMs = hasPause ? pause : null,
        };
    }

    private static bool IsNeutral(string? emotion) =>
        string.IsNullOrWhiteSpace(emotion)
        || string.Equals(emotion.Trim(), "neutral", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Splits a single line longer than maxChars at sentence boundaries,
    /// preserving metadata on every piece and PauseAfterMs on the last one only.
    /// Short lines pass through unchanged.
    /// </summary>
    public static IReadOnlyList<ScriptChunk> SplitOverlong(ScriptChunk line, int maxChars)
    {
        ArgumentNullException.ThrowIfNull(line);
        var text = line.Text ?? string.Empty;
        if (text.Length <= maxChars || maxChars <= 0)
            return new[] { line };

        var pieces = new List<string>();
        var start = 0;
        while (text.Length - start > maxChars)
        {
            var window = text.Substring(start, maxChars);
            var cut = -1;
            for (var i = window.Length - 1; i >= 0; i--)
            {
                if (SentenceEnders.Contains(window[i]))
                {
                    cut = start + i + 1; // keep the terminator with the current piece
                    break;
                }
            }
            if (cut <= start)
                cut = start + maxChars; // no sentence boundary in the window: hard split
            pieces.Add(text.Substring(start, cut - start));
            start = cut;
        }
        pieces.Add(text.Substring(start));

        var result = new List<ScriptChunk>(pieces.Count);
        for (var i = 0; i < pieces.Count; i++)
        {
            result.Add(line with
            {
                Text = pieces[i],
                PauseAfterMs = i == pieces.Count - 1 ? line.PauseAfterMs : null,
            });
        }
        return result;
    }
}