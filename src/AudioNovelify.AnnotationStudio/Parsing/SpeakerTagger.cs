using System.Text.RegularExpressions;

namespace AudioNovelify.AnnotationStudio.Parsing;

/// <summary>One candidate speaker tag found next to a quote.</summary>
public sealed record SpeakerTagMatch(
    /// <summary>Raw speaker name/phrase as written in the tag.</summary>
    string Name,
    TagKind Kind,
    /// <summary>Where the tag sits relative to the quote.</summary>
    TagPosition Position,
    /// <summary>Index in the scanned text where the tag starts.</summary>
    int Index,
    /// <summary>The verb/phrase that marked the tag ("said", "noi", "itta", ...).</summary>
    string Verb);

public enum TagPosition
{
    /// <summary>Tag precedes the quote: Lan said: "..."</summary>
    Before,
    /// <summary>Tag follows the quote: "...", Lan said</summary>
    After,
    /// <summary>JA/ZH tail tag: quote-plus-to-Taro-wa-itta / quote-comma-X-dao</summary>
    AfterQuoteTail,
}

/// <summary>
/// Deterministic dialogue-tag extraction. Finds speaker tags adjacent to quoted spans in
/// EN/VI/JA/ZH text, classifies them (named / pronoun / colon), and returns them with a
/// per-locale base confidence. Cast/alias resolution is <see cref="CastResolver"/>'s job.
/// Tags are only matched when adjacent to the quote boundary (brainstorm R3 mitigation).
/// Never throws on malformed input; misses return an empty list.
/// All regex sources use \u escapes only so the file stays pure ASCII.
/// </summary>
public static partial class SpeakerTagger
{
    /// <summary>Max chars of narration between a quote edge and a tag for adjacency (R3).</summary>
    public const int MaxAdjacencyChars = 40;

    // Quote characters that can precede/follow a tag, as unicode escapes:
    // U+201C left double, U+201D right double, U+300C corner, U+300D close corner,
    // U+FF1A fullwidth colon, U+FF0C fullwidth comma.

    // ---------- EN ----------

    private const string EnVerbs =
        "said|asked|replied|answered|whispered|shouted|murmured|groaned|sighed|muttered|exclaimed|snapped|continued|added";

    [GeneratedRegex(@"([A-Z][\w']+(?:\s+[A-Z][\w']+)*)\s+(?:" + EnVerbs + @")\b")]
    private static partial Regex EnNamedTag();

    [GeneratedRegex(@"(he|she|they|it)\s+(?:" + EnVerbs + @")\b")]
    private static partial Regex EnPronounTag();

    // ---------- VI (explicit \u escapes so the tables survive any encoding pass) ----------

    // noi / bao / hoi / tra loi / thi tham / la len / het / thu nhan / keu / dap
    private const string ViVerbsNamed =
        "n\u00f3i|b\u1ea3o|h\u1ecfi|tr\u1ea3 l\u1eddi|th\u00ec th\u1ea7m|la l\u00ean|h\u00e9t|th\u00fa nh\u1eadn|k\u00eau|\u0111\u00e1p";

    // Pronoun subjects: han / co ay / anh ay / chi ay / ong ay / ba ay / ho / no / toi / ta
    private const string ViPronouns =
        "h\u1ea5n|c\u00f4 \u1ea5y|anh \u1ea5y|ch\u1ecb \u1ea5y|\u00f4ng \u1ea5y|b\u00e0 \u1ea5y|h\u1ecd|n\u00f3|t\u00f4i|ta";

    // ---------- JA ----------

    // quote-to-X-particle-verb-tta  (verb group captures the full past-tense verb)
    private const string JaNameChars = "[\\u3040-\\u30ff\\u4e00-\\u9fff\\u3005A-Za-z]+";
    private const string JaParticles = "(?:\\u306f|\\u3082|\\u304c|\\u3055\\u3093|\\u304f\\u3093|\\u3061\\u3083\\u3093)?";
    private const string JaVerbs = "(?:\\u8a00|\\u547c|\\u545f|\\u7b54|\\u5c0b|\\u7b11|\\u6012|\\u4f4e|\\u9759\\u304b)\\u3063\\u305f";

    [GeneratedRegex("\\u3068(" + JaNameChars + ")" + JaParticles + "(" + JaVerbs + ")")]
    private static partial Regex JaAfterTag();

    // X-wa 「quote
    [GeneratedRegex("(" + JaNameChars + ")" + JaParticles + "\\s*\\u300c")]
    private static partial Regex JaBeforeTag();

    // ---------- ZH ----------

    // X-shuo/dao/...: "quote   /   X-dao 「quote
    private const string ZhName = "[\\u4e00-\\u9fff]{1,4}";
    private const string ZhVerbsBefore =
        "(?:\\u8bf4|\\u9053|\\u95ee\\u9053|\\u558a\\u9053|\\u7b11\\u9053|\\u7b54\\u9053|\\u5fc3\\u60f3|\\u6697\\u9053|\\u53eb|\\u558a)";

    [GeneratedRegex("(" + ZhName + ")(" + ZhVerbsBefore + ")[:\\uff1a,\\uff0c]?\\s*[\\u201c\\u300c]")]
    private static partial Regex ZhBeforeTag();

    // Same shape, but the colon/comma separator is REQUIRED (小明说：“…”). Used by the
    // colon-fallback guard so a ZH name+verb is never mistaken for a colon speaker.
    [GeneratedRegex("(" + ZhName + ")(" + ZhVerbsBefore + ")[:\\uff1a,\\uff0c]\\s*[\\u201c\\u300c]")]
    private static partial Regex ZhBeforeTagWithSeparator();

    // quote-closed, X-dao/shuo
    private const string ZhVerbsAfter =
        "(?:\\u9053|\\u8bf4|\\u95ee\\u9053|\\u558a\\u9053|\\u7b11\\u9053|\\u7b54\\u9053|\\u5fc3\\u60f3|\\u6697\\u9053)";

    [GeneratedRegex("[\\u201d\\u300d]\\uff0c?(" + ZhName + ")(" + ZhVerbsAfter + ")")]
    private static partial Regex ZhAfterTag();

    // Colon-style speaker prefix: "Lan:" or fullwidth colon, optionally followed by a quote char.
    // \A anchors at the start of the matched window (paragraph-initial), so mid-paragraph
    // "X说：“...”" never hits the colon fallback (that belongs to ZhBeforeTag).
    // Bare hyphens/em-dashes are narration separators, not speaker tags (R3 guard).
    [GeneratedRegex(@"\A([^\s:：-]{1,32})\s*[:\uFF1A]\s*[""\u201C\u300C]?")]
    private static partial Regex ColonPrefix();

    private static readonly string[] ThoughtVerbs =
    {
        "thought", "mused", "wondered",                       // EN
        "suy nghi", "tu su",                                   // placeholder replaced below
        "\u601d\u308b", "\u5fc3\u308b",                        // JA stem suru forms
        "\u5fc3\u60f3", "\u6697\u9053", "\u5fc3\u8bf4",         // ZH xinxiang/andao/xinshuo
    };

    private static readonly string[] ViThoughtVerbs =
    {
        "suy ngh\u0129", "t\u1ef1 nh\u1e7f",
    };

    private static readonly HashSet<string> Pronouns = new(StringComparer.OrdinalIgnoreCase)
    {
        "he", "she", "they", "it", "i", "we", "you",
        "h\u1ea5n", "c\u00f4 \u1ea5y", "anh \u1ea5y", "ch\u1ecb \u1ea5y", "\u00f4ng \u1ea5y", "b\u00e0 \u1ea5y", "h\u1ecd", "n\u00f3", "t\u00f4i", "ta",
        "\u5f7c", "\u5f7c\u5973", "\u79c1",                     // PI / bi-jo / shi (pronouns)
        "\u4ed6", "\u5979", "\u5b83", "\u6211", "\u4ed6\u4eec",  // ta / ta-f / ta / wo / ta-men
    };

    /// <summary>
    /// Extract candidate tags adjacent to <paramref name="span"/> within <paramref name="text"/>.
    /// Deterministic and exception-free: pattern misses return an empty list.
    /// </summary>
    public static IReadOnlyList<SpeakerTagMatch> ExtractTags(string text, QuoteSpan span)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(span);
        if (text.Length == 0 || span.Length <= 0)
            return Array.Empty<SpeakerTagMatch>();

        var matches = new List<SpeakerTagMatch>();
        var quoteEnd = Math.Min(text.Length, span.Start + span.Length);
        var lookbackStart = Math.Max(0, Math.Max(span.ParagraphStart, span.Start - MaxAdjacencyChars));
        var lookaheadEnd = Math.Min(text.Length, quoteEnd + MaxAdjacencyChars);

        var before = text[lookbackStart..span.Start];
        var after = text[quoteEnd..lookaheadEnd];

        // --- BEFORE the quote ---
        CollectNamed(before, EnNamedTag(), TagPosition.Before, lookbackStart, matches);
        CollectNamed(before, ViNamedTag(), TagPosition.Before, lookbackStart, matches);
        CollectNamed(before, JaBeforeTag(), TagPosition.Before, lookbackStart, matches);
        CollectNamed(before, ZhBeforeTag(), TagPosition.Before, lookbackStart, matches);

        // JA leading-tag fallback: when the window ends with [name][particle?] right
        // before the corner quote (太郎は「), the greedy name class in JaBeforeTag may
        // have over-consumed; re-capture with an explicit particle-anchored pattern.
        CollectJaLeadingTag(before, lookbackStart, matches);

        // Colon-style prefix: Lan: "..."  (paragraph-initial, colon separator required)
        var colonMatch = ColonPrefix().Match(before);
        if (colonMatch.Success && colonMatch.Groups.Count > 1)
        {
            var name = colonMatch.Groups[1].Value.Trim();
            // Reject matches whose "name" still carries a tag verb (loose-pattern guard:
            // a real colon-style speaker name never ends in a said-verb). ZH names like
            // 小明说 get their trailing verb trimmed and re-checked.
            var candidate = TrimZhTrailingVerb(name);
            var hasTagVerb = EnNamedTag().IsMatch(name) || ViNamedTag().IsMatch(name)
                || ZhBeforeTag().IsMatch(name) || JaAfterTag().IsMatch(name);
            if (candidate.Length > 0 && !hasTagVerb && !IsPronoun(candidate)
                && !string.Equals(candidate, name, StringComparison.Ordinal))
            {
                // Colon capture swallowed a ZH name+verb: re-emit as the trimmed name.
                matches.Add(new SpeakerTagMatch(candidate, TagKind.Colon, TagPosition.Before,
                    lookbackStart + colonMatch.Index, ":"));
            }
            else if (name.Length > 0 && !hasTagVerb && !IsPronoun(name))
            {
                matches.Add(new SpeakerTagMatch(name, TagKind.Colon, TagPosition.Before,
                    lookbackStart + colonMatch.Index, ":"));
            }
        }

        // --- AFTER the quote ---
        CollectNamed(after, EnNamedTag(), TagPosition.After, quoteEnd, matches);
        CollectNamed(after, ViNamedTag(), TagPosition.After, quoteEnd, matches);
        CollectNamed(after, JaAfterTag(), TagPosition.AfterQuoteTail, quoteEnd, matches);
        CollectNamed(after, ZhAfterTag(), TagPosition.AfterQuoteTail, quoteEnd, matches);

        // ZH tail tags: when the after-window opens with a ZH said-verb (说/道/问道/笑道...)
        // immediately followed by a name, that verb+name IS the tag ("…小红道"). The
        // ZhAfterTag pattern requires a close-quote char in the window, which the scanner
        // may have consumed differently; handle the bare "verb+name tail" shape here.
        CollectZhTailVerbName(after, quoteEnd, matches);

        // Pronoun fallbacks (lower base confidence)
        CollectPronoun(before, EnPronounTag(), TagPosition.Before, lookbackStart, matches);
        CollectPronoun(before, ViPronounTag(), TagPosition.Before, lookbackStart, matches);
        CollectPronoun(after, EnPronounTag(), TagPosition.After, quoteEnd, matches);
        CollectPronoun(after, ViPronounTag(), TagPosition.After, quoteEnd, matches);

        return matches
            .OrderByDescending(m => m.Kind == TagKind.Named ? 2 : m.Kind == TagKind.Colon ? 1 : 0)
            .ThenBy(m => m.Position is TagPosition.After or TagPosition.AfterQuoteTail ? 0 : 1)
            .ThenBy(m => m.Index)
            .ToList();
    }

    // Vi named/pronoun tag regexes built at runtime from the escaped tables above.
    // NOTE: the verb is a CAPTURING group (group 2) so CollectNamed/CollectPronoun can
    // report which verb fired ("n\u00f3i", "th\u00ec th\u1ea7m", ...).
    // The name class must NOT greedily eat multi-word verbs (th\u00ec th\u1ea7m, la l\u00ean,
    // tr\u1ea3 l\u1eddi, th\u00fa nh\u1eadn): the name is limited to ONE word (no internal spaces),
    // so the verb's internal space can never be consumed by the name group.
    private static readonly Regex ViNamedTagCore = new(
        "((?:[\\p{L}][\\p{L}']*\\s+)*[\\p{L}][\\p{L}']*)\\s+(" + ViVerbsNamed + ")\\b",
        RegexOptions.Compiled);

    private static readonly Regex ViPronounTagCore = new(
        "(" + ViPronouns + ")\\s+(" + ViVerbsNamed + ")\\b",
        RegexOptions.Compiled);

    private static Regex ViNamedTag() => ViNamedTagCore;
    private static Regex ViPronounTag() => ViPronounTagCore;

    /// <summary>Base confidence for a tag kind before cast resolution (P3/P4 ingredients).</summary>
    public static double BaseConfidence(TagKind kind) => kind switch
    {
        TagKind.Named => 0.8,
        TagKind.Colon => 0.75,
        TagKind.Pronoun => 0.45,
        TagKind.None => 0.3,
        _ => 0.3,
    };

    /// <summary>True when any thought verb appears in the text (drives Thought classification).</summary>
    public static bool HasThoughtVerb(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return ThoughtVerbs.Any(v => text.Contains(v, StringComparison.OrdinalIgnoreCase))
            || ViThoughtVerbs.Any(v => text.Contains(v, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsPronoun(string name) =>
        Pronouns.Contains(name);

    // JA particle suffixes that must not stick to a captured speaker name
    // (greedy name class swallows は/も/が when they follow the name).
    private static readonly string[] JaTrailingParticles =
    {
        "\u3055\u3093", "\u304f\u3093", "\u3061\u3083\u3093", // san / kun / chan (honorifics: keep)
        "\u306f", "\u3082", "\u304c",                          // wa / mo / ga (strip)
    };

    /// <summary>Strip a trailing JA grammatical particle from a captured name.</summary>
    public static string StripJaParticle(string name)
    {
        foreach (var p in new[] { "\u306f", "\u3082", "\u304c" })
        {
            if (name.Length > p.Length && name.EndsWith(p, StringComparison.Ordinal))
                return name[..^p.Length];
        }
        return name;
    }

    private static void CollectNamed(string window, Regex regex, TagPosition position, int windowStart,
        List<SpeakerTagMatch> matches)
    {
        foreach (Match m in regex.Matches(window))
        {
            if (m.Groups.Count < 2) continue;
            var name = StripJaParticle(m.Groups[1].Value.Trim());
            if (name.Length == 0 || IsPronoun(name)) continue;
            var verb = m.Groups.Count > 2 ? m.Groups[2].Value : string.Empty;
            // ZH name guard: the greedy ZH name class swallows the said-verb when the
            // pattern's verb group is empty (e.g. "小明说" captured whole). Trim trailing
            // ZH said-verbs so the emitted speaker is the name, not name+verb.
            if (position is TagPosition.Before or TagPosition.After)
                name = TrimZhTrailingVerb(name);
            matches.Add(new SpeakerTagMatch(name, TagKind.Named, position, windowStart + m.Index, verb));
        }
    }

    // ZH said-verbs longest-first so 问道/喊道/笑道/答道 win over bare 道/说.
    private static readonly string[] ZhSaidVerbs =
    {
        "\u95ee\u9053", "\u558a\u9053", "\u7b11\u9053", "\u7b54\u9053", // 问道 喊道 笑道 答道
        "\u5fc3\u60f3", "\u6697\u9053", "\u5fc3\u8bf4",                  // 心想 暗道 心说
        "\u9053", "\u8bf4", "\u53eb", "\u558a",                          // 道 说 叫 喊
    };

    internal static string TrimZhTrailingVerb(string name)
    {
        foreach (var verb in ZhSaidVerbs)
        {
            if (name.Length > verb.Length && name.EndsWith(verb, StringComparison.Ordinal))
                return name[..^verb.Length];
        }
        return name;
    }

    // ZH tail shape: after the quote closes, optional comma, then [verb][name]
    // (e.g. ，小红道 / ，小明说). Verb-first so the name never carries the verb.
    private static readonly Regex ZhTailVerbName = new(
        "^\\uff0c?\\s*(?:(?:(" + ZhVerbsAfter + "|\\u8bf4|\\u53eb|\\u558a)\\s*(" + ZhName + "))|(?:(" + ZhName + ")(" + ZhVerbsAfter + ")))",
        RegexOptions.Compiled);

    private static void CollectZhTailVerbName(string after, int windowStart, List<SpeakerTagMatch> matches)
    {
        var m = ZhTailVerbName.Match(after);
        if (!m.Success) return;
        // Two shapes: verb+name (groups 1,2) or name+verb (groups 3,4).
        string name, verb;
        if (m.Groups[2].Success)
        {
            verb = m.Groups[1].Value;
            name = m.Groups[2].Value;
        }
        else if (m.Groups[4].Success)
        {
            name = m.Groups[3].Value;
            verb = m.Groups[4].Value;
        }
        else return;
        name = name.Trim();
        if (name.Length == 0 || IsPronoun(name)) return;
        matches.Add(new SpeakerTagMatch(name, TagKind.Named, TagPosition.AfterQuoteTail,
            windowStart + m.Index, verb));
    }

    // JA leading-tag fallback: [name][particle?][optional space]「 at the END of the
    // before-window. The greedy JaNameChars class can swallow the particle into the
    // name; this pattern anchors on the corner quote and strips the particle from the
    // captured name via StripJaParticle.
    private static readonly Regex JaLeadingTagTail = new(
        "(" + JaNameChars + ")" + JaParticles + "\\s*$",
        RegexOptions.Compiled);

    private static void CollectJaLeadingTag(string before, int windowStart, List<SpeakerTagMatch> matches)
    {
        var m = JaLeadingTagTail.Match(before);
        if (!m.Success || m.Groups.Count < 2) return;
        var name = StripJaParticle(m.Groups[1].Value.Trim());
        if (name.Length == 0 || IsPronoun(name)) return;
        // JA guard: the captured "name" must be predominantly JA script. Without it the
        // tail anchor fires on EN narration too ("... with \"quote" -> speaker "with").
        if (!HasJaScript(name)) return;
        matches.Add(new SpeakerTagMatch(name, TagKind.Named, TagPosition.Before,
            windowStart + m.Index, string.Empty));
    }

    private static bool HasJaScript(string value) =>
        value.Any(c => c is >= '\u3040' and <= '\u30ff' or >= '\u4e00' and <= '\u9fff');

    private static void CollectPronoun(string window, Regex regex, TagPosition position, int windowStart,
        List<SpeakerTagMatch> matches)
    {
        foreach (Match m in regex.Matches(window))
        {
            if (m.Groups.Count < 2) continue;
            var name = StripJaParticle(m.Groups[1].Value.Trim());
            var verb = m.Groups.Count > 2 ? m.Groups[2].Value : string.Empty;
            matches.Add(new SpeakerTagMatch(name, TagKind.Pronoun, position, windowStart + m.Index, verb));
        }
    }
}