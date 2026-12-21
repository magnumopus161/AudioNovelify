namespace AudioNovelify.AnnotationStudio.Parsing;

/// <summary>Character-level quote kinds the scanner understands.</summary>
public enum QuoteKind
{
    /// <summary>Straight ASCII double quote — open/close decided by adjacency.</summary>
    StraightDouble,
    /// <summary>Curly double “ … ” (also used by ZH and VN translations).</summary>
    CurlyDouble,
    /// <summary>Single quotes — '…', ‘…', ’ — often nested speech or thought.</summary>
    Single,
    /// <summary>JA/ZH-T corner brackets 「 … 」 (speech in JA, speech in ZH-T).</summary>
    Corner,
    /// <summary>JA double corners 『 … 』 nested inside 「 … 」.</summary>
    DoubleCorner,
    /// <summary>French/Russian guillemets « … ».</summary>
    Guillemet,
    /// <summary>ZH simplified curly single ‘ … ’ — nested inside “ ”.</summary>
    CurlySingle,
}

/// <summary>One balanced (or auto-closed) quoted span found in the text.</summary>
public sealed record QuoteSpan(
    QuoteKind Kind,
    int Start,
    int Length,
    /// <summary>Quote text including the quote characters (faithful to the source).</summary>
    string Content,
    /// <summary>True when this span sits inside another quoted span.</summary>
    bool Nested,
    /// <summary>True when no closing quote was found and the span was auto-closed at paragraph end.</summary>
    bool Unclosed,
    /// <summary>Scan confidence for this span (1.0 for balanced, lower for repaired/ambiguous spans).</summary>
    double Confidence,
    /// <summary>Offset where the paragraph containing this span begins.</summary>
    int ParagraphStart = 0);

/// <summary>Result of scanning a full document.</summary>
public sealed record ScanResult(
    IReadOnlyList<QuoteSpan> Spans,
    /// <summary>Number of quote characters that could not be paired (strays).</summary>
    int StrayQuotes)
{
    public double AverageConfidence =>
        Spans.Count == 0 ? 1.0 : Spans.Sum(s => s.Confidence) / Spans.Count;
}

/// <summary>
/// Deterministic quote-span scanner: walks the text with a stack machine and extracts every
/// quoted span with its kind. Handles nesting (『』 inside 「」, ‘ ’ inside “ ”), straight-quote
/// adjacency ambiguity, and unclosed quotes (auto-closed at paragraph end with a confidence
/// penalty). Never throws on malformed input — bad input yields lower confidence, not exceptions.
/// </summary>
public static class QuoteSpanScanner
{
    /// <summary>
    /// A `"` opens only when preceded by start-of-text, whitespace, or open punct (([{—–) —
    /// brainstorm-attribution P1 / R1 straight-quote disambiguation.
    /// </summary>
    private static bool IsOpenContext(char prev) =>
        char.IsWhiteSpace(prev) || prev is '(' or '[' or '{' or '\u2014' or '\u2013';

    private static bool IsBreak(char c) => c == '\n' || c == '\r';

    /// <summary>
    /// Scan <paramref name="text"/> for quoted spans. A blank line (two consecutive breaks)
    /// or EOF force-closes still-open spans as <see cref="QuoteSpan.Unclosed"/>.
    /// </summary>
    public static ScanResult Scan(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return new ScanResult(Array.Empty<QuoteSpan>(), 0);

        var spans = new List<QuoteSpan>();
        var stray = 0;
        var paragraphStart = 0;

        // Stack entries: (kind, quoteOpenIndex). The stack is never deep for real text.
        var stack = new List<(QuoteKind Kind, int Start)>();

        void CloseTop(int endExclusive)
        {
            var (kind, start) = stack[^1];
            stack.RemoveAt(stack.Count - 1);
            spans.Add(new QuoteSpan(
                kind, start, endExclusive - start,
                text!.Substring(start, endExclusive - start),
                Nested: false, Unclosed: false, Confidence: 1.0,
                ParagraphStart: paragraphStart));
        }

        void ForceCloseOpenAt(int boundaryIndex)
        {
            while (stack.Count > 0)
            {
                var (kind, start) = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                var length = Math.Max(0, boundaryIndex - start);
                spans.Add(new QuoteSpan(
                    kind, start, length,
                    text!.Substring(start, length),
                    Nested: false, Unclosed: true,
                    // A repaired span is usable but not certain (R1 mitigation).
                    Confidence: 0.6,
                    ParagraphStart: paragraphStart));
            }
        }

        // Advance paragraphStart past a blank-line boundary at index i (i.e. text[i], text[i+1]
        // are both breaks). Returns true when i was a blank-line boundary.
        bool ConsumeBlankLine(int i)
        {
            if (i + 1 >= text!.Length || !IsBreak(text[i]) || !IsBreak(text[i + 1]))
                return false;
            ForceCloseOpenAt(i);
            var j = i;
            while (j < text.Length && IsBreak(text[j]))
            {
                if (j + 1 < text.Length && !IsBreak(text[j + 1]))
                {
                    j++; // exactly one break left = end of the blank line
                    break;
                }
                j++;
            }
            paragraphStart = j;
            return true;
        }

        for (int i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var prev = i == 0 ? '\0' : text[i - 1];

            switch (c)
            {
                case '"':
                    if (stack.Count > 0 && stack[^1].Kind == QuoteKind.StraightDouble)
                        CloseTop(i + 1);
                    else if (i == 0 || IsOpenContext(prev))
                        stack.Add((QuoteKind.StraightDouble, i));
                    else
                        stray++; // word-following `"`: apostrophe-ish stray; never crash.
                    break;

                case '\u201C': // “
                    if (stack.Count > 0 && stack[^1].Kind == QuoteKind.CurlyDouble)
                    {
                        // Tolerant recovery: same-kind opener while open => the earlier span
                        // was mis-structured; close it as unclosed and open a fresh span.
                        ForceCloseOpenAt(i);
                        stack.Add((QuoteKind.CurlyDouble, i));
                    }
                    else
                    {
                        stack.Add((QuoteKind.CurlyDouble, i));
                    }
                    break;

                case '\u201D': // ”
                    if (stack.Count > 0 && stack[^1].Kind == QuoteKind.CurlyDouble)
                        CloseTop(i + 1);
                    else
                        stray++;
                    break;

                case '\'':
                case '\u2018': // '
                case '\u2019': // '
                    // Inside an open quote (double or single), a single quote is always
                    // nesting/closing speech -- the apostrophe guard must not apply.
                    if (stack.Count > 0)
                    {
                        var top = stack[^1];
                        if (top.Kind is QuoteKind.Single or QuoteKind.CurlySingle)
                            CloseTop(i + 1);
                        else if (top.Kind is QuoteKind.StraightDouble or QuoteKind.CurlyDouble
                            or QuoteKind.Corner or QuoteKind.DoubleCorner or QuoteKind.Guillemet)
                            stack.Add((QuoteKind.CurlySingle, i)); // nested single inside another quote
                        else
                            stray++;
                    }
                    else if (i > 0 && char.IsLetterOrDigit(prev))
                    {
                        // Apostrophe guard: a single quote directly after a word char
                        // (boys', don't) is a possessive/contraction mark, never an opener.
                        stray++;
                    }
                    else
                    {
                        stack.Add((QuoteKind.Single, i));
                    }
                    break;

                case '\u300C': // 「
                    stack.Add((QuoteKind.Corner, i));
                    break;

                case '\u300D': // 」
                    if (stack.Count > 0 && stack[^1].Kind == QuoteKind.Corner)
                        CloseTop(i + 1);
                    else
                        stray++;
                    break;

                case '\u300E': // 『
                    stack.Add((QuoteKind.DoubleCorner, i));
                    break;

                case '\u300F': // 』
                    if (stack.Count > 0 && stack[^1].Kind == QuoteKind.DoubleCorner)
                        CloseTop(i + 1);
                    else if (stack.Count > 0 && stack[^1].Kind == QuoteKind.Corner)
                        CloseTop(i + 1); // casual 』 closing a 「 directly
                    else
                        stray++;
                    break;

                case '\u00AB': // «
                    stack.Add((QuoteKind.Guillemet, i));
                    break;

                case '\u00BB': // »
                    if (stack.Count > 0 && stack[^1].Kind == QuoteKind.Guillemet)
                        CloseTop(i + 1);
                    else
                        stray++;
                    break;
            }

            if (ConsumeBlankLine(i))
            {
                // Skip past the consumed boundary so we don't re-evaluate it per char.
                // paragraphStart is already advanced by ConsumeBlankLine.
            }
        }

        // EOF: anything still open is unclosed.
        ForceCloseOpenAt(text.Length);

        // Nesting pass: a span strictly inside another span is Nested.
        var withNesting = spans
            .Select(s => s with
            {
                Nested = spans.Any(o =>
                    !ReferenceEquals(o, s)
                    && o.Start <= s.Start
                    && o.Start + o.Length >= s.Start + s.Length),
            })
            .OrderBy(s => s.Start)
            .ToList();

        return new ScanResult(withNesting, stray);
    }
}