using System.Globalization;
using System.Text;
using AudioNovelify.SoundStage;

namespace AudioNovelify.TimelinePreview;

/// <summary>
/// Pure function: renders a <see cref="PreviewScene"/> list to a standalone
/// SVG string (one rect per scene, speaker initials, mood color fill). No
/// UI, no file IO; the caller writes the string wherever it likes. All text
/// and attribute values are XML-escaped, so speaker names containing
/// <c>&lt;&gt;&amp;"'</c> produce valid, safe SVG.
/// </summary>
public static class PreviewSvgExporter
{
    /// <summary>Scene strip height in px (also the SVG viewport height).</summary>
    public const int StripHeightPx = 48;

    private static readonly Dictionary<SceneMood, string> MoodColors = new()
    {
        [SceneMood.None] = "#9E9E9E",
        [SceneMood.Tense] = "#B3372F",
        [SceneMood.Wholesome] = "#E8A0BF",
        [SceneMood.Battle] = "#8B2E2E",
        [SceneMood.Melancholy] = "#4A6FA5",
        [SceneMood.Festival] = "#D9822B",
        [SceneMood.Night] = "#2B2D5C",
        [SceneMood.Mystery] = "#5B4A8A",
        [SceneMood.Romance] = "#C2557E",
        [SceneMood.Comedic] = "#D9B23B",
    };

    /// <summary>Mood fill color for the SVG strip (exposed for legend wiring).</summary>
    public static string MoodColor(SceneMood mood) =>
        MoodColors.TryGetValue(mood, out var c) ? c : MoodColors[SceneMood.None];

    /// <summary>
    /// Builds the SVG document. Scenes are laid out with
    /// <see cref="PreviewRenderModel"/> at <paramref name="widthPx"/>; each
    /// rect gets a mood-color fill and the speaker's initials as a label
    /// (shown only when the scene is wide enough, >= 24 px).
    /// </summary>
    public static string Export(
        IReadOnlyList<PreviewScene> scenes,
        int widthPx = 960,
        int heightPx = StripHeightPx)
    {
        ArgumentNullException.ThrowIfNull(scenes);
        if (widthPx <= 0)
            throw new ArgumentOutOfRangeException(nameof(widthPx));
        if (heightPx <= 0)
            throw new ArgumentOutOfRangeException(nameof(heightPx));

        var model = new PreviewRenderModel(scenes);
        var rects = model.Layout(widthPx);
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{widthPx}\" height=\"{heightPx}\" viewBox=\"0 0 {widthPx} {heightPx}\">\n");
        sb.Append(CultureInfo.InvariantCulture,
            $"  <rect x=\"0\" y=\"0\" width=\"{widthPx}\" height=\"{heightPx}\" fill=\"#FFFFFF\"/>\n");

        foreach (var r in rects)
        {
            var scene = r.Scene;
            var fill = MoodColor(scene.Mood);
            sb.Append(CultureInfo.InvariantCulture,
                $"<rect x=\"{Fmt(r.X)}\" y=\"4\" width=\"{Fmt(r.Width)}\" height=\"{heightPx - 8}\" " +
                $"fill=\"{fill}\" stroke=\"#222222\" stroke-width=\"1\">" +
                $"<title>{Fmt(Escape(scene.Speaker))} ({Fmt(scene.StartMs)} ms, {Fmt(scene.DurationMs)} ms)</title></rect>\n");

            if (r.Width >= 24)
            {
                var initials = Fmt(Escape(Initials(scene.Speaker)));
                sb.Append(CultureInfo.InvariantCulture,
                    $"<text x=\"{Fmt(r.X + r.Width / 2)}\" y=\"{heightPx / 2 + 5}\" " +
                    $"font-family=\"sans-serif\" font-size=\"12\" fill=\"#FFFFFF\" " +
                    $"text-anchor=\"middle\">{initials}</text>\n");
            }
        }

        sb.Append("</svg>\n");
        return sb.ToString();
    }

    private static string Fmt(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private static string Fmt(string v) => v;

    /// <summary>Speaker initials: first letter of each whitespace-separated word, max 2.</summary>
    public static string Initials(string? speaker)
    {
        if (string.IsNullOrWhiteSpace(speaker))
            return "?";
        var words = speaker.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var initials = new StringBuilder();
        foreach (var w in words)
        {
            if (initials.Length >= 2)
                break;
            initials.Append(char.ToUpperInvariant(w[0]));
        }
        return initials.Length == 0 ? "?" : initials.ToString();
    }

    /// <summary>XML-escapes the five predefined entity characters.</summary>
    internal static string Escape(string? text) =>
        (text ?? string.Empty)
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&apos;", StringComparison.Ordinal);
}
