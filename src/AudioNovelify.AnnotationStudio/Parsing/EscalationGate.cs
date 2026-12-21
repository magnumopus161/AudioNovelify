namespace AudioNovelify.AnnotationStudio.Parsing;

/// <summary>One escalation item: a low-confidence line plus its ±1 paragraph context window.</summary>
public sealed record EscalationItem(
    ParsedLine Line,
    /// <summary>Paragraph text surrounding the line (previous + own + next paragraph), for the LLM prompt.</summary>
    string Context);

/// <summary>
/// Deterministic/LLM split gate (brainstorm P4): lines below the confidence threshold
/// are flagged <c>needs-llm</c> for the annotation LLM pass; everything else passes
/// through untouched with <c>pending</c> status. A section with zero escalations never
/// needs an attribution LLM call.
/// </summary>
public static class EscalationGate
{
    /// <summary>Default confidence threshold: below this a line is escalated (P4).</summary>
    public const double DefaultThreshold = 0.7;

    /// <summary>Split parsed lines into deterministic pass-through and needs-llm sets.</summary>
    public static GateResult Split(IEnumerable<ParsedLine> lines, double threshold = DefaultThreshold)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var all = lines.ToList();
        var escalated = all.Where(l => l.Confidence < threshold).ToList();
        var passed = all.Count - escalated.Count;
        return new GateResult(all, escalated, passed, threshold);
    }

    /// <summary>
    /// Build the LLM escalation payload: escalated lines with a ±1 paragraph context window.
    /// </summary>
    public static IReadOnlyList<EscalationItem> BuildPayload(
        IReadOnlyList<ParsedLine> lines,
        string sourceText,
        double threshold = DefaultThreshold)
    {
        ArgumentNullException.ThrowIfNull(lines);
        sourceText ??= string.Empty;

        var gate = Split(lines, threshold);
        var items = new List<EscalationItem>(gate.Escalated.Count);
        foreach (var line in gate.Escalated)
        {
            items.Add(new EscalationItem(line, ParagraphContext(sourceText, line)));
        }
        return items;
    }

    /// <summary>±1 paragraph context around a line's source span.</summary>
    public static string ParagraphContext(string text, ParsedLine line)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var start = line.SourceStart;
        var end = Math.Min(text.Length, line.SourceStart + Math.Max(1, line.SourceLength));

        // Walk back to the start of the line's paragraph (previous blank-line boundary).
        var paraStart = start;
        while (paraStart > 0 && text[paraStart - 1] != '\n' && text[paraStart - 1] != '\r')
            paraStart--;

        // Extend to the end of the NEXT paragraph (skip the blank line separator).
        var paraEnd = end;
        while (paraEnd < text.Length && text[paraEnd] != '\n' && text[paraEnd] != '\r')
            paraEnd++;
        var nextParaStart = SkipBreaks(text, paraEnd);
        var nextParaEnd = nextParaStart;
        while (nextParaEnd < text.Length && text[nextParaEnd] != '\n' && text[nextParaEnd] != '\r')
            nextParaEnd++;

        var from = Math.Max(0, paraStart);
        var to = Math.Min(text.Length, Math.Max(nextParaEnd, paraEnd));
        return text[from..to].Trim();
    }

    private static int SkipBreaks(string text, int index)
    {
        var i = index;
        // Skip one paragraph separator (one or two breaks + optional spaces).
        while (i < text.Length && (text[i] == '\n' || text[i] == '\r'))
            i++;
        while (i < text.Length && (text[i] == ' ' || text[i] == '\t'))
            i++;
        return i;
    }
}

/// <summary>Outcome of <see cref="EscalationGate.Split"/>.</summary>
public sealed record GateResult(
    IReadOnlyList<ParsedLine> All,
    IReadOnlyList<ParsedLine> Escalated,
    int PassedCount,
    double Threshold)
{
    /// <summary>True when no line needs the LLM for attribution.</summary>
    public bool ZeroEscalations => Escalated.Count == 0;
}