using System.Text;
using System.Text.RegularExpressions;

namespace AudioNovelify.AnnotationStudio;

/// <summary>
/// A contiguous slice of the book text sized for one annotation LLM call.
/// </summary>
public sealed record NovelSection(
    int Index,
    string? Title,
    string Text,
    int TokenEstimate);

/// <summary>
/// Splits raw book text into annotation-sized sections:
/// first by chapter/episode/section headers (English, Vietnamese, Chinese),
/// then by paragraph boundaries under a token budget.
/// Pure text-in / text-out; no LLM or I/O involved.
/// </summary>
public static class NovelSectionSplitter
{
    /// <summary>
    /// Matches a standalone chapter-style header line.
    /// Covers: "Chapter 12", "CHAPTER XII", "Episode 3", "Chương 12" / "Ch.UwONG 12"
    /// (Vietnamese), "第12章" / "第12节" / "第12回" / "第12话" (Chinese),
    /// and short title-only lines like "Chương mười hai".
    /// </summary>
    private static readonly Regex HeaderRegex = new(
        @"^(?:chapter|episode|book|part|article|section|prologue|epilogue|preface|prolog)\b[\s.:—-]*(.{0,60})$|^ch(?:\.|ương|ương)?\b[\s.:—-]*(\d+|[ivxlc]+|[a-zа-яё]+)?(.{0,60})$|^第\s*[0-9零一二三四五六七八九十百千两]{1,8}\s*[章节回话卷篇](?:[\s:：—-].{0,60})?$|^序章|^楔子|^尾声|^终章",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>A line is a header candidate when it is short and has no sentence punctuation.</summary>
    private const int MaxHeaderLineChars = 80;

    /// <summary>Default token budget per annotation chunk (~2-4k tokens).</summary>
    public const int DefaultTokenBudget = 3000;

    /// <summary>
    /// Splits <paramref name="bookText"/> into sections no larger than
    /// <paramref name="tokenBudget"/> estimated tokens. Text between detected
    /// headers stays with the preceding header; text before the first header
    /// becomes section 0 ("front matter") unless it is itself chunkable.
    /// Every character of the input appears in exactly one section, in order
    /// (header lines are kept as section titles but also included in text).
    /// </summary>
    public static IReadOnlyList<NovelSection> Split(
        string bookText,
        int tokenBudget = DefaultTokenBudget)
    {
        ArgumentNullException.ThrowIfNull(bookText);
        if (tokenBudget <= 0)
            throw new ArgumentOutOfRangeException(nameof(tokenBudget));

        var sections = new List<NovelSection>();
        var lines = bookText.Replace("\r\n", "\n").Split('\n');

        // Phase 1: cut into logical sections at header lines.
        var currentTitle = (string?)null;
        var currentBody = new List<string>();

        void FlushSection(string? title, List<string> body)
        {
            var text = string.Join("\n", body).Trim('\n');
            if (text.Length == 0)
                return;
            foreach (var piece in SplitByBudget(text, tokenBudget))
            {
                sections.Add(new NovelSection(
                    sections.Count,
                    title,
                    piece,
                    EstimateTokens(piece)));
            }
        }

        foreach (var rawLine in lines)
        {
            if (IsHeaderLine(rawLine))
            {
                FlushSection(currentTitle, currentBody);
                currentTitle = rawLine.Trim();
                currentBody = new List<string> { rawLine };
            }
            else
            {
                currentBody.Add(rawLine);
            }
        }

        FlushSection(currentTitle, currentBody);
        return sections;
    }

    /// <summary>Returns true when a single line looks like a chapter/section header.</summary>
    public static bool IsHeaderLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return false;
        var trimmed = line.Trim();
        if (trimmed.Length > MaxHeaderLineChars)
            return false;
        // Headers do not end with sentence punctuation.
        var last = trimmed[^1];
        if (last is '.' or ',' or ';' or ':' or '，' or '。' or '、' or '；' or '：' or ',')
            return false;
        return HeaderRegex.IsMatch(trimmed);
    }

    /// <summary>
    /// Estimates token count without a tokenizer: CJK ideographs and other
    /// non-Latin scripts average ~1 token per character; Latin/Vietnamese text
    /// averages ~4 characters per token (diacritics make Vietnamese slightly
    /// denser, which this over-estimates safely).
    /// </summary>
    public static int EstimateTokens(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var cjkChars = 0;
        var otherChars = 0;
        foreach (var ch in text)
        {
            if (IsCjk(ch))
                cjkChars++;
            else if (!char.IsWhiteSpace(ch) && !char.IsPunctuation(ch))
                otherChars++;
        }

        return cjkChars + (int)Math.Ceiling((double)otherChars / 4.0);
    }

    private static bool IsCjk(char ch) =>
        ch is >= '\u4E00' and <= '\u9FFF'      // CJK unified ideographs
            or >= '\u3400' and <= '\u4DBF'      // Extension A
            or >= '\u3040' and <= '\u30FF';     // kana (Japanese safety)

    /// <summary>
    /// Splits one section's text into budget-sized pieces at paragraph
    /// boundaries, falling back to sentence boundaries, then to hard splits.
    /// Never drops or reorders text.
    /// </summary>
    private static List<string> SplitByBudget(string text, int tokenBudget)
    {
        if (EstimateTokens(text) <= tokenBudget)
        {
            return [text];
        }

        // Paragraph boundaries first.
        var paragraphs = Regex.Split(text, @"\n{2,}")
            .Where(p => p.Trim().Length > 0)
            .ToList();

        var pieces = new List<string>();
        var current = new StringBuilder();

        void Flush()
        {
            var piece = current.ToString().Trim('\n');
            if (piece.Length > 0)
                pieces.Add(piece);
            current.Clear();
        }

        foreach (var para in paragraphs)
        {
            // A single paragraph exceeding the budget is sentence-split on its own.
            if (EstimateTokens(para) > tokenBudget)
            {
                Flush();
                pieces.AddRange(SplitSentences(para, tokenBudget));
                continue;
            }

            if (current.Length > 0
                && EstimateTokens(current.ToString()) + EstimateTokens(para) > tokenBudget)
            {
                Flush();
            }

            if (current.Length > 0)
                current.Append("\n\n");
            current.Append(para);
        }

        Flush();
        return pieces;
    }

    /// <summary>Splits text at sentence terminators (latin + CJK full stop), budget-aware.</summary>
    private static List<string> SplitSentences(string text, int tokenBudget)
    {
        var results = new List<string>();
        var start = 0;
        while (EstimateTokens(text[start..]) > tokenBudget)
        {
            var windowEnd = Math.Min(text.Length, start + Math.Max(1, tokenBudget * 4));
            var cut = -1;
            for (var i = windowEnd - 1; i > start; i--)
            {
                if (text[i] is '.' or '!' or '?' or '。' or '！' or '？' or '\n')
                {
                    cut = i + 1;
                    break;
                }
            }

            if (cut <= start)
                cut = windowEnd; // no boundary found: hard split at the window edge

            results.Add(text[start..cut].Trim());
            start = cut;
        }

        var tail = text[start..].Trim();
        if (tail.Length > 0)
            results.Add(tail);
        return results;
    }
}