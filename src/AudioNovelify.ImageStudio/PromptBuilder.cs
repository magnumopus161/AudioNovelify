using System.Text.Json;

namespace AudioNovelify.ImageStudio;

/// <summary>
/// Scene facts the PromptBuilder turns into an image prompt. Mirrors AudioNovelify.Core.ScriptChunk
/// plus the resolved character cast. Kept structurally independent so this project never has to
/// reference Core (avoids cross-thread build coupling).
/// </summary>
public sealed record SceneChunkInfo(
    string Speaker,
    string Text,
    string Emotion,
    double Intensity);

/// <summary>Minimal character shape the PromptBuilder needs (Name + frozen VisualDescription).</summary>
public sealed record CharacterVisual(
    string Name,
    string VisualDescription);

/// <summary>
/// Builds the final text prompt: style preset + per-character canonical visual blocks +
/// scene direction derived from emotion/intensity + text excerpt.
/// </summary>
public sealed class PromptBuilder
{
    private const int MaxExcerptChars = 300;

    private readonly StylePreset _defaultStyle;

    public PromptBuilder(StylePreset? defaultStyle = null)
    {
        _defaultStyle = defaultStyle ?? StylePreset.AnimeLightNovel;
    }

    public string BuildNegativePrompt() =>
        "blurry, low quality, extra fingers, deformed hands, bad anatomy, watermark, signature, text, jpeg artifacts";

    /// <summary>
    /// Compose the final prompt. Characters are matched against SceneChunkInfo.Speaker by
    /// case-insensitive name; matched characters' VisualDescription blocks are embedded VERBATIM
    /// (paraphrasing breaks consistency). Unmatched speakers contribute nothing visually.
    /// </summary>
    public string Build(SceneChunkInfo scene, IEnumerable<CharacterVisual>? characters)
    {
        ArgumentNullException.ThrowIfNull(scene);

        var parts = new List<string> { _defaultStyle.Fragment };

        var descriptions = CollectDescriptions(scene, characters);
        if (descriptions.Count > 0)
        {
            parts.Add("Characters in this scene:");
            parts.AddRange(descriptions);
        }

        parts.Add(BuildSceneDirection(scene));

        var excerpt = TrimExcerpt(scene.Text);
        if (!string.IsNullOrWhiteSpace(excerpt))
            parts.Add($"Scene mood matching this line of dialogue: \"{excerpt}\"");

        return string.Join("\n", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
    }

    private static List<string> CollectDescriptions(SceneChunkInfo scene, IEnumerable<CharacterVisual>? characters)
    {
        var result = new List<string>();
        if (characters is null) return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ch in characters)
        {
            if (ch is null || string.IsNullOrWhiteSpace(ch.Name)) continue;
            if (string.IsNullOrWhiteSpace(ch.VisualDescription)) continue;
            if (!seen.Add(ch.Name)) continue;
            if (!NameMatches(scene.Speaker, ch.Name)) continue;
            result.Add($"- {ch.Name}: {ch.VisualDescription.Trim()}");
        }

        return result;
    }

    private static bool NameMatches(string? speaker, string characterName)
    {
        if (string.IsNullOrWhiteSpace(speaker)) return false;
        var s = speaker.Trim();
        var n = characterName.Trim();
        if (string.Equals(s, n, StringComparison.OrdinalIgnoreCase)) return true;
        // Tolerate "speaker: emotion" or narrator markers like "A (worried)".
        var open = s.IndexOf('(');
        if (open > 0)
        {
            var head = s[..open].Trim();
            if (string.Equals(head, n, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static string BuildSceneDirection(SceneChunkInfo scene)
    {
        var emotion = (scene.Emotion ?? string.Empty).Trim();
        var intensity = Math.Clamp(scene.Intensity, 0.0, 1.0);
        var energy = intensity >= 0.75 ? "dramatic, high-energy composition, dynamic angles"
            : intensity >= 0.4 ? "balanced composition, moderate energy"
            : "calm, quiet composition, soft framing";
        var emotionClause = string.IsNullOrWhiteSpace(emotion)
            ? energy
            : $"characters expressing {emotion} emotion, {energy}";
        return $"Scene: {emotionClause}.";
    }

    private static string TrimExcerpt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var t = text.Trim().Replace('\n', ' ').Replace('\r', ' ');
        return t.Length <= MaxExcerptChars ? t : t[..MaxExcerptChars] + "...";
    }
}