using AudioNovelify.Core;

namespace AudioNovelify.AnnotationStudio.Parsing;

/// <summary>
/// Deterministic line typer (brainstorm P6): turns a document into typed
/// <see cref="ParsedLine"/> records — narration / dialogue / thought — with speaker
/// attribution, confidence, and pause hints. Composes <see cref="QuoteSpanScanner"/>,
/// <see cref="SpeakerTagger"/>, and <see cref="CastResolver"/>.
/// Pure function of its inputs; never throws on malformed text (degrades confidence).
/// </summary>
public sealed class LineTyper
{
    /// <summary>Status values on emitted <see cref="ScriptChunk"/>s.</summary>
    public const string StatusPending = "pending";
    public const string StatusNeedsLlm = "needs-llm";

    private readonly CastResolver _cast;

    /// <param name="cast">Cast/alias map; null = empty cast (names kept verbatim).</param>
    public LineTyper(CastResolver? cast = null)
    {
        _cast = cast ?? CastResolver.Empty;
    }

    /// <summary>
    /// Parse <paramref name="text"/> into typed lines. <paramref name="defaultSpeaker"/>
    /// is used for tag-less dialogue (single-voice scenes); null keeps "NARRATOR".
    /// </summary>
    public IReadOnlyList<ParsedLine> Parse(string? text, string? defaultSpeaker = null)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Array.Empty<ParsedLine>();

        var scan = QuoteSpanScanner.Scan(text);
        var lines = new List<ParsedLine>();
        string? lastSpeaker = null;
        var cursor = 0; // walk through text emitting narration between quotes

        foreach (var span in scan.Spans)
        {
            // Narration before this quote (skip nested spans; they are part of the outer line).
            if (span.Nested) continue;
            if (span.Start > cursor)
            {
                var narration = text![cursor..span.Start];
                if (!string.IsNullOrWhiteSpace(narration))
                {
                    lines.Add(BuildNarration(narration, cursor));
                }
            }

            var tag = PickBestTag(text!, span);
            var isThought = span.Kind is QuoteKind.Single or QuoteKind.CurlySingle
                || SpeakerTagger.HasThoughtVerb(tag?.Verb)
                || SpeakerTagger.HasThoughtVerb(Neighborhood(text!, span, 24));

            var kind = isThought ? LineKind.Thought : LineKind.Dialogue;
            var resolution = _cast.Resolve(tag?.Name, tag?.Kind ?? TagKind.None, lastSpeaker);

            var confidence = ComputeConfidence(span, tag, resolution);
            // Tag-less dialogue: fall back to the scene default speaker when provided
            // (single-voice scenes), else NARRATOR. Both stay escalation-worthy.
            var speaker = tag is null
                ? (defaultSpeaker ?? lastSpeaker ?? "NARRATOR")
                : resolution.Speaker;

            if (tag is { Kind: TagKind.Named or TagKind.Colon } && resolution.Known)
                lastSpeaker = resolution.Speaker;

            var quoteBody = TrimQuoteChars(span.Content);
            lines.Add(new ParsedLine
            {
                Text = quoteBody,
                Kind = kind,
                Speaker = speaker,
                Confidence = confidence,
                TagKind = tag?.Kind ?? TagKind.None,
                SourceStart = span.Start,
                SourceLength = span.Length,
                QuoteKind = span.Kind,
                UnclosedQuote = span.Unclosed,
                RawSpeakerName = tag?.Name,
                PauseAfterMs = PauseHintFor(text!, span),
            });

            cursor = span.Start + span.Length;
        }

        // Trailing narration.
        if (cursor < text!.Length)
        {
            var tail = text[cursor..];
            if (!string.IsNullOrWhiteSpace(tail))
                lines.Add(BuildNarration(tail, cursor));
        }

        return lines;
    }

    /// <summary>
    /// Map a parsed line to a <see cref="ScriptChunk"/>: emotion neutral, intensity 0.5,
    /// status pending vs needs-llm by threshold (P4 escalation contract).
    /// </summary>
    public ScriptChunk ToChunk(ParsedLine line, int id, double escalateBelow)
    {
        return new ScriptChunk(
            id,
            line.Speaker,
            line.Text,
            "neutral",
            0.5,
            string.Empty,
            line.NeedsLlm(escalateBelow) ? StatusNeedsLlm : StatusPending,
            line.PauseAfterMs);
    }

    private ParsedLine BuildNarration(string narration, int start)
    {
        var trimmed = narration.Trim();
        return new ParsedLine
        {
            Text = trimmed,
            Kind = LineKind.Narration,
            Speaker = "NARRATOR",
            Confidence = 1.0, // narration needs no attribution: deterministic pass-through
            TagKind = TagKind.None,
            SourceStart = start,
            SourceLength = narration.Length,
            PauseAfterMs = null,
        };
    }

    private static SpeakerTagMatch? PickBestTag(string text, QuoteSpan span)
    {
        var tags = SpeakerTagger.ExtractTags(text, span);
        return tags.Count == 0 ? null : tags[0];
    }

    private static string Neighborhood(string text, QuoteSpan span, int chars)
    {
        var start = Math.Max(0, span.Start - chars);
        var end = Math.Min(text.Length, span.Start + span.Length + chars);
        return text[start..end];
    }

    private static double ComputeConfidence(QuoteSpan span, SpeakerTagMatch? tag, CastResolution resolution)
    {
        // Start from the scan confidence of the quote itself (unclosed spans start at 0.6).
        var confidence = span.Confidence;

        if (tag is null)
        {
            // No tag at all: narrator-ish attribution is a guess -> escalate-worthy.
            return Math.Min(confidence, 0.35);
        }

        // Known cast member: resolver score is the ceiling ingredient; a known named
        // speaker on a clean span should reach pass-through confidence.
        if (resolution.Known)
        {
            confidence = Math.Max(confidence, resolution.Confidence);
            return Math.Clamp(confidence, 0.0, 1.0);
        }

        // Unknown or pronoun-tagged speaker: cap below pending-grade so the gate escalates.
        var tagBase = SpeakerTagger.BaseConfidence(tag.Kind);
        confidence = Math.Min(confidence, tagBase + 0.15);
        confidence = Math.Min(confidence, 0.65);
        return Math.Clamp(confidence, 0.0, 1.0);
    }

    private static int? PauseHintFor(string text, QuoteSpan span)
    {
        // Walk forward from the quote: trailing narration/tag text is allowed, but a
        // blank line (two breaks) before the next content => a real pause the listener hears.
        var end = span.Start + span.Length;
        if (end >= text.Length) return null;

        var i = end;
        while (i < text.Length && text[i] != '\n' && text[i] != '\r')
            i++;
        if (i + 1 < text.Length && (text[i] == '\n' || text[i] == '\r')
            && (text[i + 1] == '\n' || text[i + 1] == '\r'))
            return 1000; // paragraph break (matches PunctuationPauser paragraph cue)
        return null;
    }

    private static string TrimQuoteChars(string content)
    {
        if (content.Length == 0) return content;
        var start = 0;
        var end = content.Length;
        if (IsQuoteChar(content[0])) start = 1;
        if (end > start && IsQuoteChar(content[end - 1])) end -= 1;
        return content[start..end].Trim();
    }

    private static bool IsQuoteChar(char c) =>
        c is '"' or '\u201c' or '\u201d' or '\'' or '\u2018' or '\u2019'
            or '\u300c' or '\u300d' or '\u300e' or '\u300f'
            or '\u00ab' or '\u00bb';
}