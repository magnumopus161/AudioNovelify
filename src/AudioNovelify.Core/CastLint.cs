namespace AudioNovelify.Core;

/// <summary>
/// One cast-lint finding (ROADMAP M3, cast-packs F2). A <see cref="CastLintIssue"/> is a
/// warning-only signal: two or more distinct characters resolve to the same effective
/// voice, which is usually a casting mistake (twins sharing a voice are the legitimate
/// exception; v1 warns rather than blocking, no twins opt-out).
/// </summary>
public sealed record CastLintIssue(
    string Voice,
    IReadOnlyList<string> CharacterNames,
    string Message)
{
    public string Summary =>
        $"Voice '{Voice}' shared by {CharacterNames.Count} characters: {string.Join(", ", CharacterNames)}.";
}

/// <summary>
/// Pure cast lint over resolved voices. Detects when distinct characters (by effective
/// speaker, alias chains already collapsed) resolve to the same non-empty voice id.
/// Characters resolving to the fallback/default voice are included only when more than
/// one distinct character shares it, since an unset voice legitimately falls back.
/// </summary>
public static class CastLint
{
    /// <summary>
    /// Groups the given resolved voices by effective voice id (case-insensitive) and
    /// reports one issue per voice shared by two or more distinct characters.
    /// Characters whose effective voice is empty are never linted.
    /// </summary>
    public static IReadOnlyList<CastLintIssue> DetectSameVoice(
        IEnumerable<ResolvedVoice> resolvedVoices)
    {
        ArgumentNullException.ThrowIfNull(resolvedVoices);

        // Group by voice, but track distinct characters by effective speaker so two rows
        // for the same character (shouldn't happen, but defensive) never lint each other.
        var groups = new Dictionary<string, List<ResolvedVoice>>(StringComparer.OrdinalIgnoreCase);
        foreach (var rv in resolvedVoices)
        {
            var voice = (rv.Voice ?? "").Trim();
            if (voice.Length == 0)
                continue;

            if (!groups.TryGetValue(voice, out var list))
            {
                list = new List<ResolvedVoice>();
                groups[voice] = list;
            }

            list.Add(rv);
        }

        var issues = new List<CastLintIssue>();
        foreach (var (voice, list) in groups)
        {
            var distinct = list
                .Select(rv => (rv.EffectiveSpeaker ?? "").Trim())
                .Where(n => n.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (distinct.Count < 2)
                continue;

            var names = list
                .Select(rv => rv.EffectiveSpeaker.Trim())
                .Where(n => n.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

            issues.Add(new CastLintIssue(
                voice,
                names,
                $"Characters {string.Join(", ", names)} all resolve to voice '{voice}'. " +
                "This is usually a casting mistake (twins sharing a voice are the exception)."));
        }

        return issues;
    }

    /// <summary>
    /// Builds the set of character names that share their voice with at least one other
    /// character (for per-character badge display in the UI).
    /// </summary>
    public static IReadOnlyDictionary<string, CastLintIssue> LintByCharacter(
        IEnumerable<ResolvedVoice> resolvedVoices)
    {
        var issues = DetectSameVoice(resolvedVoices);
        var map = new Dictionary<string, CastLintIssue>(StringComparer.OrdinalIgnoreCase);
        foreach (var issue in issues)
        {
            foreach (var name in issue.CharacterNames)
                map[name] = issue;
        }

        return map;
    }
}