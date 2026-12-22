namespace AudioNovelify.Gateway;

/// <summary>
/// Structured casting hints for one character (M3 auto-cast, cast-packs F3).
/// Produced by the LLM persona path (<see cref="PersonaService.GetCastingHintsAsync"/>)
/// or supplied by the user. Every field is optional: absent hints simply
/// contribute no score.
/// </summary>
public sealed record CastingHints(
    string? GenderHint,
    string? AgeHint,
    IReadOnlyList<string> VoiceTraits);

/// <summary>
/// One scored candidate voice: the catalog entry, its fit score in [0, 1],
/// and a human-readable breakdown of which signals contributed.
/// </summary>
public sealed record AutoCastCandidate(
    CatalogVoice Voice,
    double Score,
    IReadOnlyList<string> Reasons);

/// <summary>
/// Pure, unit-testable scoring of catalog voices against a character
/// description and casting hints (M3 auto-cast, cast-packs F3).
///
/// Signal weights (documented so table-driven tests can pin them):
///   gender hint match          +0.35   (mismatch: 0, no signal when no hint)
///   age hint match             +0.25   (soft: adjacent buckets halve it)
///   voice-trait keyword hit    +0.12 each, capped at 0.36
///   name-similarity (token)    +0.20   (exact/fuzzy token overlap with the
///                                       character name or its voice name)
///   description keyword hit    +0.05 each, capped at 0.20 (voice description
///                                       sharing descriptive terms with the
///                                       character description)
/// Score is clamped to [0, 1].
/// </summary>
public static class AutoCaster
{
    public const double GenderWeight = 0.35;
    public const double AgeWeight = 0.25;
    public const double AgeAdjacentWeight = 0.125;
    public const double TraitWeight = 0.12;
    public const double TraitCap = 0.36;
    public const double NameWeight = 0.20;
    public const double DescriptionKeywordWeight = 0.05;
    public const double DescriptionKeywordCap = 0.20;

    private static readonly string[] TraitKeywords =
    [
        "warm", "deep", "soft", "raspy", "gravelly", "breathy", "husky",
        "bright", "brightened", "young", "mature", "old", "elderly", "aged",
        "calm", "gentle", "authoritative", "gruff", "smooth", "silky",
        "energetic", "whispery", "narrative", "narration", "clear",
        "crisp", "friendly", "cheerful", "seductive", "serious", "dramatic",
        "confident", "whiny", "shrill", "mellow", "booming", "quiet",
    ];

    private static readonly string[] GenderTerms =
    [
        "woman", "girl", "female", "she", "her", "herself", "queen", "lady",
        "princess", "mother", "daughter", "sister", "aunt", "waitress",
        "femalevoice", "feminine",
    ];

    private static readonly string[] MaleTerms =
    [
        "man", "boy", "male", "he", "him", "himself", "king", "lord",
        "father", "son", "brother", "uncle", "waiter", "malevoice", "masculine",
    ];

    private static readonly string[] AdultTerms =
    [
        "adult", "middle-aged", "middleaged", "middle", "mature", "man", "woman",
    ];

    private static readonly string[] YoungTerms =
    [
        "young", "youth",
    ];

    private static readonly string[] ChildTerms =
    [
        "child", "kid", "boy", "girl",
    ];

    private static readonly string[] SeniorTerms =
    [
        "old", "elder", "elderly", "aged", "senior", "grand", "ancient",
    ];

    /// <summary>
    /// Ranks catalog voices for a character. Returns candidates sorted by
    /// score descending, then by name for deterministic ties. When
    /// <paramref name="topN"/> &gt; 0 the result is truncated to the top N.
    /// </summary>
    public static IReadOnlyList<AutoCastCandidate> Rank(
        string characterName,
        string? characterDescription,
        CastingHints? hints,
        IReadOnlyList<CatalogVoice> catalog,
        int topN = 10)
    {
        var results = new List<AutoCastCandidate>();
        foreach (var voice in catalog)
        {
            var (score, reasons) = ScoreVoice(characterName, characterDescription, hints, voice);
            results.Add(new AutoCastCandidate(voice, score, reasons));
        }

        var ranked = results
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.Voice.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return topN > 0 && ranked.Count > topN ? ranked.Take(topN).ToList() : ranked;
    }

    /// <summary>
    /// Scores a single voice against the character brief. Pure function;
    /// exposed for table-driven tests and the UI status line.
    /// </summary>
    internal static (double Score, IReadOnlyList<string> Reasons) ScoreVoice(
        string characterName,
        string? characterDescription,
        CastingHints? hints,
        CatalogVoice voice)
    {
        double score = 0;
        var reasons = new List<string>();

        var haystack = string.Join(' ',
            voice.Name, voice.Gender, voice.Age, voice.Description,
            string.Join(' ', voice.Tags)).ToLowerInvariant();

        // 1. Gender hint (strongest single signal).
        var genderHint = hints?.GenderHint;
        if (!string.IsNullOrWhiteSpace(genderHint))
        {
            var normalizedHint = Normalize(genderHint);
            var terms = normalizedHint switch
            {
                "female" or "f" or "woman" or "girl" => GenderTerms,
                "male" or "m" or "man" or "boy" => MaleTerms,
                _ => [],
            };

            if (terms.Length > 0)
            {
                if (ContainsAny(haystack, terms) || string.Equals(normalizedHint, voice.Gender.ToLowerInvariant(), StringComparison.Ordinal))
                {
                    score += GenderWeight;
                    reasons.Add($"gender '{genderHint}' matches");
                }
                else if (VoiceHasGenderSignal(haystack))
                {
                    // Catalog voice declares an opposite gender explicitly.
                    reasons.Add($"gender mismatch (voice: {voice.Gender})");
                }
            }
        }

        // 2. Age hint (soft signal; adjacent buckets earn half credit).
        var ageHint = hints?.AgeHint;
        if (!string.IsNullOrWhiteSpace(ageHint))
        {
            var hintBucket = BucketAge(ageHint);
            var voiceBucket = BucketAge($"{voice.Age} {voice.Name} {string.Join(' ', voice.Tags)}");
            if (hintBucket is not null && voiceBucket is not null)
            {
                if (string.Equals(hintBucket, voiceBucket, StringComparison.Ordinal))
                {
                    score += AgeWeight;
                    reasons.Add($"age '{ageHint}' matches");
                }
                else if (AreAdjacentBuckets(hintBucket, voiceBucket))
                {
                    score += AgeAdjacentWeight;
                    reasons.Add($"age '{ageHint}' close ({voice.Age})");
                }
            }
            else if (hintBucket is not null && ContainsAny(haystack, AgeTermsFor(hintBucket)))
            {
                // Voice metadata silent but its text still agrees.
                score += AgeWeight;
                reasons.Add($"age '{ageHint}' matches");
            }
        }

        // 3. Voice-trait keywords from the LLM/user hints.
        if (hints?.VoiceTraits is { Count: > 0 })
        {
            var traitHits = 0;
            foreach (var rawTrait in hints.VoiceTraits)
            {
                var trait = Normalize(rawTrait);
                if (trait.Length == 0)
                    continue;

                // "warm female" style composite traits: score the trait tokens
                // that are themselves voice descriptors.
                var tokens = trait.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var matched = tokens.Any(t => TraitKeywords.Contains(t, StringComparer.Ordinal) && ContainsWord(haystack, t));
                if (!matched && TraitKeywords.Contains(trait, StringComparer.Ordinal) && ContainsWord(haystack, trait))
                    matched = true;

                if (matched && traitHits < 3)
                {
                    traitHits++;
                    score += TraitWeight;
                    reasons.Add($"trait '{rawTrait.Trim()}' present");
                }
            }

            score = Math.Min(score, TraitCap + GenderWeight + AgeWeight + NameWeight + DescriptionKeywordCap);
        }

        // 4. Name similarity: catalog voice named after the character.
        if (!string.IsNullOrWhiteSpace(characterName) && !string.IsNullOrWhiteSpace(voice.Name))
        {
            var nameTokens = Tokenize(characterName);
            var voiceTokens = Tokenize(voice.Name);
            if (nameTokens.Count > 0
                && voiceTokens.Any(vt => nameTokens.Any(nt =>
                    string.Equals(nt, vt, StringComparison.Ordinal)
                    || (nt.Length >= 4 && vt.Length >= 4
                        && (nt.StartsWith(vt, StringComparison.Ordinal) || vt.StartsWith(nt, StringComparison.Ordinal))))))
            {
                score += NameWeight;
                reasons.Add($"voice name resembles '{characterName.Trim()}'");
            }
        }

        // 5. Description keyword overlap (weak corroboration only).
        if (!string.IsNullOrWhiteSpace(characterDescription))
        {
            var descTokens = Tokenize(characterDescription)
                .Where(t => t.Length >= 4 && !Stopwords.Contains(t))
                .Distinct()
                .ToList();
            var hits = descTokens.Count(t => ContainsWord(haystack, t));
            if (hits > 0)
            {
                score += Math.Min(hits * DescriptionKeywordWeight, DescriptionKeywordCap);
                reasons.Add($"{hits} description keyword(s) matched");
            }
        }

        var clamped = Math.Clamp(Math.Round(score, 4), 0.0, 1.0);
        return (clamped, reasons);
    }

    private static readonly HashSet<string> Stopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "with", "that", "this", "from", "have", "been", "were",
        "they", "their", "there", "what", "when", "your", "into", "about",
        "over", "than", "then", "some", "such", "very", "just", "like",
    };

    private static string? BucketAge(string? text)
    {
        var normalized = Normalize(text ?? "");
        if (normalized.Length == 0)
            return null;

        // Order matters: "middle-aged" must bucket adult (not senior via "aged"),
        // and "young"/"youth" is its own bucket (a young-adult voice is NOT a child).
        // Substring match keeps hyphen/space/underscore variants consistent.
        if (normalized.Contains("middle", StringComparison.Ordinal))
            return "adult";
        if (YoungTerms.Any(t => ContainsWord(normalized, t)))
            return "young";
        if (SeniorTerms.Any(t => ContainsWord(normalized, t)))
            return "senior";
        if (ChildTerms.Any(t => ContainsWord(normalized, t)))
            return "child";
        if (AdultTerms.Any(t => ContainsWord(normalized, t)))
            return "adult";
        return null;
    }

    private static string[] AgeTermsFor(string bucket) => bucket switch
    {
        "senior" => SeniorTerms,
        "young" => YoungTerms,
        "child" => ChildTerms,
        "adult" => AdultTerms,
        _ => [],
    };

    private static bool AreAdjacentBuckets(string a, string b) =>
        (a, b) is ("child", "young") or ("young", "child")
            or ("young", "adult") or ("adult", "young")
            or ("adult", "senior") or ("senior", "adult");

    private static bool VoiceHasGenderSignal(string haystack) =>
        ContainsAny(haystack, GenderTerms) || ContainsAny(haystack, MaleTerms);

    private static bool ContainsAny(string haystack, string[] terms) =>
        terms.Any(t => ContainsWord(haystack, t));

    private static bool ContainsWord(string haystack, string word) =>
        word.Length > 0 && haystack.Contains(word, StringComparison.Ordinal);

    private static string Normalize(string text) =>
        (text ?? "").Trim().ToLowerInvariant().Replace('_', ' ').Replace('-', ' ');

    private static List<string> Tokenize(string text) =>
        Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
}