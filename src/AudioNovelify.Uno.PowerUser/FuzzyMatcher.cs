namespace AudioNovelify.Uno.PowerUser;

/// <summary>
/// Result of scoring one candidate against a query.
/// </summary>
/// <param name="Score">Higher is better. 0 means "no match".</param>
/// <param name="MatchedIndices">
/// Indexes into the candidate string that matched, useful for highlight rendering.
/// Empty when <paramref name="Score"/> is 0.
/// </param>
public readonly record struct FuzzyMatch(int Score, IReadOnlyList<int> MatchedIndices)
{
    public bool IsMatch => Score > 0;

    public static readonly FuzzyMatch None = new(0, Array.Empty<int>());
}

/// <summary>
/// Deterministic, allocation-light fuzzy matcher for the command palette.
/// Literal substring matches always rank above subsequence-only matches.
/// Within each tier, bonuses for:
/// <list type="bullet">
/// <item>prefix match (query starts at candidate index 0),</item>
/// <item>word-boundary matches (candidate starts a word, e.g. "export srt" matches "esr"),</item>
/// <item>consecutive-character runs (gap penalty per break).</item>
/// </list>
/// Not a general-purpose library — tuned for short command names.
/// </summary>
public static class FuzzyMatcher
{
    private const int BaseMatchScore = 10;
    private const int PrefixBonus = 30;
    private const int WordBoundaryBonus = 15;
    private const int RunBonus = 8;
    private const int GapPenalty = 2;
    private const int LiteralBonus = 15;

    /// <summary>
    /// Scores <paramref name="candidate"/> against <paramref name="query"/>.
    /// Both are compared case-insensitively (invariant culture).
    /// An empty query matches everything with score 0 (shown, unranked).
    /// </summary>
    public static FuzzyMatch Score(string candidate, string query)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(query);

        if (query.Length == 0)
            return new FuzzyMatch(0, Array.Empty<int>());

        var c = candidate.AsSpan();
        var q = query.AsSpan();

        // Fast path: literal substring. Cheap and covers most palette queries.
        var literal = c.IndexOf(q, StringComparison.OrdinalIgnoreCase);
        if (literal >= 0)
        {
            var literalScore = BaseMatchScore * q.Length
                + LiteralBonus
                + (literal == 0 ? PrefixBonus : 0)
                + (IsWordBoundary(c, literal) ? WordBoundaryBonus : 0)
                + RunBonus * (q.Length - 1);
            var indices = new List<int>(q.Length);
            for (var i = 0; i < q.Length; i++)
                indices.Add(literal + i);
            return new FuzzyMatch(literalScore, indices);
        }

        // Greedy subsequence scan with gap tracking.
        var matched = new List<int>(q.Length);
        var score = 0;
        var qi = 0;
        var lastMatchIndex = -2;

        for (var ci = 0; ci < c.Length && qi < q.Length; ci++)
        {
            if (!char.ToLowerInvariant(c[ci]).Equals(char.ToLowerInvariant(q[qi])))
                continue;

            matched.Add(ci);
            score += BaseMatchScore;
            if (ci == 0)
                score += PrefixBonus;
            else if (IsWordBoundary(c, ci))
                score += WordBoundaryBonus;

            if (lastMatchIndex >= 0 && ci == lastMatchIndex + 1)
                score += RunBonus;
            else if (lastMatchIndex >= 0)
                score -= GapPenalty * Math.Min(ci - lastMatchIndex - 1, 5);

            lastMatchIndex = ci;
            qi++;
        }

        if (qi < q.Length)
            return FuzzyMatch.None;

        return new FuzzyMatch(Math.Max(score, 1), matched);
    }

    /// <summary>
    /// Ranks candidates against a query, best score first.
    /// Ties are broken by registration order (stable), so equal-scoring
    /// commands keep their declared sequence.
    /// Candidates with no match are dropped entirely.
    /// </summary>
    public static IReadOnlyList<T> Rank<T>(IEnumerable<T> candidates, string query, Func<T, string> textSelector)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(textSelector);

        var scored = new List<(T Item, FuzzyMatch Match, int Order)>();
        var order = 0;
        foreach (var item in candidates)
        {
            var match = Score(textSelector(item) ?? string.Empty, query);
            if (match.IsMatch || query.Length == 0)
                scored.Add((item, match, order));
            order++;
        }

        return query.Length == 0
            ? scored.Select(s => s.Item).ToList()
            : scored
                .OrderByDescending(s => s.Match.Score)
                .ThenBy(s => s.Order)
                .Select(s => s.Item)
                .ToList();
    }

    private static bool IsWordBoundary(ReadOnlySpan<char> text, int index)
    {
        if (index == 0)
            return true;
        return char.IsWhiteSpace(text[index - 1]) || text[index - 1] is '-' or '_' or '/' or '.';
    }
}