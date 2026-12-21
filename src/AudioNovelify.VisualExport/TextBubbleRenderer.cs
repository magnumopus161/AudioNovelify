using System.Text;

namespace AudioNovelify.VisualExport;

/// <summary>
/// Escapes scene text for ffmpeg's drawtext filter and builds the filter string.
/// Stub-grade on purpose: v1 uses the inline text= form; the production upgrade is
/// drawtext's textfile= option (write text to a temp file, zero escaping risk, real
/// newlines) — see analysis-video.md §3.
/// </summary>
public static class TextBubbleRenderer
{
    /// <summary>
    /// Escapes text for safe use inside drawtext's text='...' value.
    /// Order matters: backslash first, then single-quote close/reopen, colon,
    /// and real newlines converted to the filter's literal \n line break.
    /// </summary>
    public static string EscapeForDrawText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var sb = new StringBuilder(text.Length + 16);
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '\\': sb.Append("\\\\"); break;
                case '\'': sb.Append("'\\''"); break;   // close quote, escaped quote, reopen
                case ':': sb.Append("\\:"); break;      // filter option separator
                case '\r': break;                        // swallow CR
                case '\n': sb.Append("\\n"); break;     // literal backslash-n line break in filter
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>Formats the speaker prefix, e.g. ("Aoi", "Hello") -&gt; "AOI\nHello". Null/empty speaker omits the prefix.</summary>
    public static string FormatBubbleText(string? speaker, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return string.IsNullOrWhiteSpace(speaker) ? text : speaker + "\n" + text;
    }

    /// <summary>
    /// Builds a drawtext filter value for a bottom-centered semi-transparent bubble.
    /// Layout is the v1 default (full-bleed art + bottom panel); see analysis-video.md §4.
    /// </summary>
    public static string BuildDrawTextFilter(
        string fontPath,
        string? speaker,
        string text,
        int fontSize = 34,
        string fontColor = "white",
        string boxColor = "black@0.55",
        int margin = 40)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fontPath);
        var escapedSpeakerAndText = EscapeForDrawText(FormatBubbleText(speaker, text));
        return $"drawtext=fontfile='{fontPath.Replace("\\", "/", StringComparison.Ordinal)}'" +
               $":text='{escapedSpeakerAndText}'" +
               $":fontsize={fontSize}" +
               $":fontcolor={fontColor}" +
               $":box=1:boxcolor={boxColor}:boxborderw=16" +
               $":x=(w-text_w)/2:y=h-th-{margin}";
    }
}