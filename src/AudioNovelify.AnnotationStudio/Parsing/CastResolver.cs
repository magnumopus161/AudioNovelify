using System.Globalization;
using System.Text;
using AudioNovelify.Core;

namespace AudioNovelify.AnnotationStudio.Parsing;

/// <summary>Outcome of resolving a raw tag speaker against the cast.</summary>
public sealed record CastResolution(
    /// <summary>Canonical speaker name to emit (may be the raw name when unknown).</summary>
    string Speaker,
    double Confidence,
    /// <summary>True when the name matched a known cast member (exact or alias chain).</summary>
    bool Known,
    /// <summary>True when the match came from an alias chain (canonical name emitted).</summary>
    bool ViaAlias);

/// <summary>
/// Thin cast matcher (brainstorm P3): exact match via VoiceMap semantics
/// (case-insensitive), alias-chain resolution, near match (edit distance 1 for names
/// of 4+ chars, diacritic-folded for VN), and pronoun fallback. Unknown names are kept
/// verbatim with a modest confidence so they surface for one manual fix.
/// </summary>
public sealed class CastResolver
{
    private readonly VoiceMap _voiceMap;
    private readonly HashSet<string> _castNames;
    private readonly List<string> _canonicalNames;

    /// <summary>
    /// <paramref name="castNames"/>: canonical cast names.
    /// <paramref name="aliasOf"/>: alias -> canonical entries (same dictionary shape Core VoiceMap takes).
    /// </summary>
    public CastResolver(IEnumerable<string>? castNames = null, IReadOnlyDictionary<string, string>? aliasOf = null)
    {
        _voiceMap = new VoiceMap(aliasOf ?? new Dictionary<string, string>());
        _castNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _canonicalNames = new List<string>();
        if (castNames is null) return;
        foreach (var raw in castNames)
        {
            var name = (raw ?? string.Empty).Trim();
            if (name.Length == 0) continue;
            var canonical = _voiceMap.ResolveTarget(name);
            if (_castNames.Add(name))
                _canonicalNames.Add(canonical);
        }
    }

    /// <summary>Empty cast: every named speaker stays verbatim at "unknown-but-capitalized" confidence.</summary>
    public static CastResolver Empty { get; } = new();

    /// <summary>
    /// Resolve a raw tag speaker. <paramref name="tagKind"/> informs confidence:
    /// named tags resolve strongly, pronoun tags depend on the <paramref name="lastSpeakerHint"/>.
    /// </summary>
    public CastResolution Resolve(string? rawSpeaker, TagKind tagKind, string? lastSpeakerHint = null)
    {
        var raw = (rawSpeaker ?? string.Empty).Trim();
        if (raw.Length == 0)
            return new CastResolution(tagKind == TagKind.Pronoun
                ? (lastSpeakerHint ?? "NARRATOR")
                : "NARRATOR",
                tagKind == TagKind.Pronoun ? 0.4 : 0.3,
                Known: false, ViaAlias: false);

        if (tagKind == TagKind.Pronoun)
        {
            // Pronoun-only tag: lean on scene-level last-speaker (P3), capped at 0.5.
            if (!string.IsNullOrWhiteSpace(lastSpeakerHint))
                return new CastResolution(lastSpeakerHint!.Trim(), 0.5, Known: false, ViaAlias: false);
            return new CastResolution("NARRATOR", 0.35, Known: false, ViaAlias: false);
        }

        // Exact match (OrdinalIgnoreCase, like CharacterVoiceResolver).
        if (_castNames.Contains(raw))
        {
            var canonical = _voiceMap.ResolveTarget(raw);
            var viaAlias = !string.Equals(canonical, raw, StringComparison.OrdinalIgnoreCase);
            return new CastResolution(canonical, viaAlias ? 0.90 : 0.95, Known: true, ViaAlias: viaAlias);
        }

        // Alias-chain target that is itself a cast member.
        var chained = _voiceMap.ResolveTarget(raw);
        if (!string.Equals(chained, raw, StringComparison.OrdinalIgnoreCase) && _castNames.Contains(chained))
            return new CastResolution(chained, 0.90, Known: true, ViaAlias: true);

        // Near match: diacritic-folded exact (VN "Nguyễŋ" -> "Nguyễn") or edit distance 1 (names >= 4 chars).
        var folded = FoldDiacritics(raw);
        foreach (var castName in _canonicalNames)
        {
            if (string.Equals(FoldDiacritics(castName), folded, StringComparison.OrdinalIgnoreCase))
                return new CastResolution(castName, 0.7, Known: true, ViaAlias: false);
            if (castName.Length >= 4 && EditDistanceAtMostOne(FoldDiacritics(castName), folded))
                return new CastResolution(castName, 0.7, Known: true, ViaAlias: false);
        }

        // Unknown-but-kept-verbatim (P3): may be a minor character not profiled yet.
        return new CastResolution(raw, 0.6, Known: false, ViaAlias: false);
    }

    /// <summary>Remove combining marks so diacritic variants compare equal (VN tolerance).</summary>
    public static string FoldDiacritics(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var normalized = value.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        foreach (var ch in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(ch);
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>True when a and b differ by at most one insertion/deletion/substitution.</summary>
    public static bool EditDistanceAtMostOne(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        var al = a.Length;
        var bl = b.Length;
        if (Math.Abs(al - bl) > 1) return false;

        if (al == bl)
        {
            int diffs = 0;
            for (int i = 0; i < al; i++)
            {
                if (a[i] == b[i]) continue;
                if (++diffs > 1) return false;
            }
            return diffs == 1;
        }

        var (shorter, longer) = al < bl ? (a, b) : (b, a);
        if (al == bl) return false; // equal lengths handled above; here lengths must differ
        int si = 0, li = 0;
        while (si < shorter.Length && li < longer.Length && shorter[si] == longer[li])
        {
            si++; li++;
        }
        // One deletion accounts for the rest.
        return si == shorter.Length;
    }
}