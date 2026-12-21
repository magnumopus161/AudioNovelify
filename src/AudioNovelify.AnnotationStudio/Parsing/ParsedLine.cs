namespace AudioNovelify.AnnotationStudio.Parsing;

/// <summary>Script locale the parser operates in. Auto-detection is a v1.1 item.</summary>
public enum ScriptLocale
{
    Auto,
    En,
    Vi,
    Ja,
    Zh,
}

/// <summary>How a dialogue line got its speaker.</summary>
public enum TagKind
{
    /// <summary>No dialogue tag found; attributed to the narrator (or default speaker).</summary>
    None,
    /// <summary>Named tag: "Lan said", "Minh nói", "太郎は", "X说".</summary>
    Named,
    /// <summary>Pronoun tag only: "he said", "她笑道". Resolved via last-speaker heuristics downstream.</summary>
    Pronoun,
    /// <summary>Colon/dash style: "Lan:" or "Lan –".</summary>
    Colon,
}

/// <summary>
/// One deterministic output line of the novel parser. Pure data; produced by
/// <see cref="QuoteSpanScanner"/>, <see cref="SpeakerTagger"/> and <see cref="LineTyper"/>.
/// </summary>
public sealed record ParsedLine
{
    public required string Text { get; init; }
    public required LineKind Kind { get; init; }
    public required string Speaker { get; init; }
    public double Confidence { get; init; }
    public TagKind TagKind { get; init; }

    /// <summary>Source text range of this line within the scanned input.</summary>
    public int SourceStart { get; init; }
    public int SourceLength { get; init; }

    /// <summary>Quote kind, when the line came from a quoted span.</summary>
    public QuoteKind QuoteKind { get; init; }

    /// <summary>True when the quote span was auto-closed at a paragraph boundary (unbalanced input).</summary>
    public bool UnclosedQuote { get; init; }

    /// <summary>Raw speaker name from the tag, before cast/alias resolution ("" when no tag).</summary>
    public string? RawSpeakerName { get; init; }

    /// <summary>Pause hint in ms derived from paragraph boundaries; null when unknown.</summary>
    public int? PauseAfterMs { get; init; }

    public bool NeedsLlm(double threshold) => Confidence < threshold;
}

/// <summary>Line classification produced by the deterministic parser.</summary>
public enum LineKind
{
    Narration,
    Dialogue,
    Thought,
}