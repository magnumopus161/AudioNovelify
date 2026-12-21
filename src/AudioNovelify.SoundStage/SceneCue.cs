namespace AudioNovelify.SoundStage;

/// <summary>Ambient music mood for a scene. None = voice only.</summary>
public enum SceneMood
{
    None = 0,
    Tense,
    Wholesome,
    Battle,
    Melancholy,
    Festival,
    Night,
    Mystery,
    Romance,
    Comedic,
}

/// <summary>
/// A sound effect fired at an offset (ms) relative to its scene chunk start.
/// </summary>
public sealed record SfxEvent(string AssetKey, int OffsetMs, double GainDb = 0.0)
{
    public static SfxEvent? Parse(System.Text.Json.JsonElement el)
    {
        if (el.ValueKind != System.Text.Json.JsonValueKind.Object)
            return null;
        var key = el.TryGetProperty("key", out var k) ? k.GetString() : null;
        if (string.IsNullOrWhiteSpace(key))
            return null;
        var offset = el.TryGetProperty("offsetMs", out var o) && o.TryGetInt32(out var oi)
            ? Math.Max(0, oi)
            : 0;
        var gain = el.TryGetProperty("gainDb", out var g) && g.TryGetDouble(out var gd) ? gd : 0.0;
        return new SfxEvent(key!, offset, gain);
    }
}

/// <summary>
/// Per-chunk background-audio annotation. Attach alongside ScriptChunk
/// (parallel list keyed by chunk Id); SceneCue.None means voice only.
/// </summary>
public sealed record SceneCue(
    SceneMood Mood,
    string? Ambience,
    IReadOnlyList<SfxEvent> Sfx,
    double MoodIntensity = 0.5)
{
    public static readonly SceneCue None = new(SceneMood.None, null, Array.Empty<SfxEvent>());

    /// <summary>
    /// Parses one chunk annotation object from annotator JSON output.
    /// Unknown/invalid mood or ambience falls back to carrying forward
    /// (null) or None — never throws.
    /// </summary>
    public static SceneCue Parse(
        System.Text.Json.JsonElement el,
        SceneMood previousMood = SceneMood.None,
        string? previousAmbience = null)
    {
        var mood = previousMood;
        var ambience = previousAmbience;
        var sfx = new List<SfxEvent>();
        var intensity = 0.5;

        if (el.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            if (el.TryGetProperty("mood", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var s = m.GetString();
                if (string.IsNullOrWhiteSpace(s) ||
                    string.Equals(s, "same", StringComparison.OrdinalIgnoreCase))
                {
                    mood = previousMood;
                }
                else if (System.Enum.TryParse<SceneMood>(s, ignoreCase: true, out var parsed))
                {
                    mood = parsed;
                }
            }

            if (el.TryGetProperty("ambience", out var a) && a.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                var s = a.GetString();
                if (string.IsNullOrWhiteSpace(s) ||
                    string.Equals(s, "same", StringComparison.OrdinalIgnoreCase))
                {
                    ambience = previousAmbience;
                }
                else if (string.Equals(s, "none", StringComparison.OrdinalIgnoreCase))
                {
                    ambience = null;
                }
                else
                {
                    ambience = s!.Trim().ToLowerInvariant();
                }
            }

            if (el.TryGetProperty("moodIntensity", out var mi) && mi.TryGetDouble(out var mid))
                intensity = Math.Clamp(mid, 0.0, 1.0);

            if (el.TryGetProperty("sfx", out var sx) && sx.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var item in sx.EnumerateArray())
                {
                    var ev = SfxEvent.Parse(item);
                    if (ev is not null)
                        sfx.Add(ev);
                }
            }
        }

        return new SceneCue(mood, ambience, sfx, intensity);
    }
}