using System.Globalization;
using System.Text;
using AudioNovelify.AnnotationStudio.Parsing;

namespace AudioNovelify.AnnotationStudio;

/// <summary>
/// Outcome of one dedupe pass. <see cref="Kept"/> preserves input order and holds the
/// surviving lines (for a merge, the survivor is the FIRST line of the run);
/// <see cref="Merged"/> holds the duplicates folded into a kept line;
/// <see cref="Flagged"/> holds near-duplicates that were kept but reported for review
/// (fuzzy matches, so a human decides).
/// </summary>
/// <param name="Kept">Lines surviving the pass, in input order.</param>
/// <param name="Merged">Duplicate lines folded into a kept line (not in <see cref="Kept"/>).</param>
/// <param name="Flagged">Kept lines that were a near-duplicate of a previously kept line.</param>
public sealed record DedupeResult(
    IReadOnlyList<ParsedLine> Kept,
    IReadOnlyList<ParsedLine> Merged,
    IReadOnlyList<ParsedLine> Flagged);

/// <summary>
/// Near-duplicate detector for parsed lines. Exact pass: normalized text equality
/// (case fold + whitespace collapse) — the later line is MERGED into the first line
/// of the run. Fuzzy pass: character-bigram (Dice) coefficient ≥ <see cref="FuzzyThreshold"/>
/// — the later line is KEPT but FLAGGED, because a near match might be a legitimately
/// repeated beat ("No." twice in dialogue is not a duplicate row).
/// Guard: fuzzy matching only applies when both sides' normalized text is at least
/// <see cref="MinFuzzyLength"/> code points long, because bigram ratios are unreliable
/// on short strings ("No." vs "No!" are the same beat, not a duplicate). Exact equality
/// still applies to any length — identical text is identical.
/// </summary>
/// <remarks>
/// Pure function: no I/O, no mutation of inputs, deterministic output order.
/// </remarks>
public sealed class RowDeduper
{
    /// <summary>Bigram (Dice) coefficient at or above which lines count as near-duplicates.</summary>
    public const double FuzzyThreshold = 0.95;

    /// <summary>Minimum normalized length for fuzzy matching; shorter strings only exact-merge.</summary>
    public const int MinFuzzyLength = 8;

    /// <summary>
    /// Runs the dedupe pass over <paramref name="lines"/> in input order.
    /// Every kept line is compared against all previously KEPT lines, so a run of
    /// N identical consecutive lines keeps the first and merges the other N-1.
    /// </summary>
    public DedupeResult Dedupe(IReadOnlyList<ParsedLine> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);

        var kept = new List<ParsedLine>(lines.Count);
        var keptNorm = new List<string>(lines.Count);
        var merged = new List<ParsedLine>();
        var flagged = new List<ParsedLine>();

        foreach (var line in lines)
        {
            ArgumentNullException.ThrowIfNull(line);
            var norm = Normalize(line.Text);

            var exactIndex = -1;
            for (var i = 0; i < keptNorm.Count; i++)
            {
                if (keptNorm[i] == norm) { exactIndex = i; break; }
            }

            if (exactIndex >= 0)
            {
                merged.Add(line);
                continue;
            }

            if (norm.Length >= MinFuzzyLength)
            {
                var fuzzy = false;
                for (var i = 0; i < keptNorm.Count; i++)
                {
                    if (keptNorm[i].Length < MinFuzzyLength) continue;
                    if (BigramSimilarity(norm, keptNorm[i]) >= FuzzyThreshold)
                    {
                        fuzzy = true;
                        break;
                    }
                }
                if (fuzzy) flagged.Add(line);
            }

            kept.Add(line);
            keptNorm.Add(norm);
        }

        return new DedupeResult(kept, merged, flagged);
    }

    /// <summary>
    /// Normalize for comparison: Unicode NFC, case fold (invariant), collapse all
    /// whitespace runs to a single space, trim. Identical normalized text ⇒
    /// identical rows; "Hello   world" == "hello world".
    /// </summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var folded = text.Normalize(NormalizationForm.FormC).ToLowerInvariant();
        var sb = new System.Text.StringBuilder(folded.Length);
        var pendingSpace = false;
        foreach (var ch in folded)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0) pendingSpace = true;
                continue;
            }
            if (pendingSpace) sb.Append(' ');
            pendingSpace = false;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Character-bigram (Sørensen–Dice) similarity in [0, 1]:
    /// 2·|shared multiset| / (|A|-1 + |B|-1), with a floor of one bigram each side.
    /// Identical strings score 1; disjoint bigrams score 0; strings shorter than two
    /// characters score 0 unless identical.
    /// </summary>
    public static double BigramSimilarity(string a, string b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (string.Equals(a, b, StringComparison.Ordinal)) return 1.0;
        if (a.Length < 2 || b.Length < 2) return 0.0;

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < a.Length; i++)
        {
            var g = a.Substring(i, 2);
            counts[g] = counts.GetValueOrDefault(g) + 1;
        }

        var shared = 0;
        for (var i = 0; i + 1 < b.Length; i++)
        {
            var g = b.Substring(i, 2);
            if (counts.GetValueOrDefault(g) > 0)
            {
                counts[g]--;
                shared++;
            }
        }

        return 2.0 * shared / ((a.Length - 1) + (b.Length - 1));
    }
}