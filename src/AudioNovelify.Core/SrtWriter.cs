using System.Globalization;
using System.Text;

namespace AudioNovelify.Core;

/// <summary>One subtitle cue to render.</summary>
/// <param name="StartTime">Cue start, ms from zero.</param>
/// <param name="EndTime">Cue end, ms from zero.</param>
/// <param name="Text">Cue text; newlines are preserved inside the cue.</param>
/// <param name="Speaker">Optional speaker for labeled output ("Speaker: text").</param>
public sealed record SrtCue(int StartTime, int EndTime, string Text, string? Speaker = null);

/// <summary>
/// Pure SRT writer: timeline starts + chunk texts (+ speakers) to an SRT document.
/// Output is UTF-8 (no BOM), CRLF-separated, with blank-line cue separators,
/// zero-padded HH:MM:SS,mmm timestamps, and HH &gt; 99 fully supported.
/// Ships in M2 (roadmap cross-cutting decision 14).
/// </summary>
public static class SrtWriter
{
    /// <summary>
    /// Builds cues from chunks and measured durations using the same gap rules as
    /// <see cref="Timeline.ComputeStarts"/>, then renders the SRT text.
    /// </summary>
    public static string FromChunks(
        IReadOnlyList<ScriptChunk> chunks,
        IReadOnlyList<int> durationsMs,
        bool includeSpeakerLabels = false)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(durationsMs);

        if (chunks.Count != durationsMs.Count)
            throw new ArgumentException(
                $"Chunk count ({chunks.Count}) must match duration count ({durationsMs.Count}).",
                nameof(durationsMs));

        var starts = Timeline.ComputeStarts(chunks, durationsMs);
        var cues = new List<SrtCue>(chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
        {
            var start = starts[i];
            var end = start + Math.Max(0, durationsMs[i]);
            cues.Add(new SrtCue(start, end, chunks[i].Text, chunks[i].Speaker));
        }
        return Write(cues, includeSpeakerLabels);
    }

    /// <summary>Renders cues to an SRT string (UTF-16 string; callers encode as UTF-8 without BOM when writing bytes).</summary>
    public static string Write(IReadOnlyList<SrtCue> cues, bool includeSpeakerLabels = false)
    {
        ArgumentNullException.ThrowIfNull(cues);

        var sb = new StringBuilder();
        var index = 1;
        foreach (var cue in cues)
        {
            var text = NormalizeText(cue.Text, includeSpeakerLabels, cue.Speaker);
            if (text.Length == 0)
                continue; // silent/empty cues are omitted entirely

            sb.Append(index++).Append("\r\n");
            sb.Append(FormatTimestamp(cue.StartTime)).Append(" --> ").Append(FormatTimestamp(cue.EndTime)).Append("\r\n");
            sb.Append(text).Append("\r\n");
            sb.Append("\r\n");
        }
        return sb.ToString();
    }

    private static string NormalizeText(string? text, bool includeSpeakerLabels, string? speaker)
    {
        // SRT forbids a BOM at cue start; strip any sneaked in.
        var body = (text ?? string.Empty).Replace("\uFEFF", string.Empty);

        // Normalize every line break to CRLF (SRT convention), keeping
        // multi-line cue text as multiple lines inside one cue.
        body = body.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");

        if (includeSpeakerLabels && !string.IsNullOrWhiteSpace(speaker))
        {
            var name = speaker!.Trim();
            if (name.Length > 0)
            {
                // Prepend the label to the first line of the cue.
                var nl = body.IndexOf('\n');
                body = nl < 0
                    ? $"{name}: {body}"
                    : $"{name}: {body[..nl]}{body[nl..]}";
            }
        }

        // Trim line breaks AND surrounding whitespace so whitespace-only cues
        // collapse to empty and get omitted.
        return body.Trim('\n', '\r', ' ', '\t');
    }

    /// <summary>Formats ms as HH:MM:SS,mmm with zero-padded fields; hours may exceed 99 (no width cap).</summary>
    public static string FormatTimestamp(int ms)
    {
        if (ms < 0) ms = 0;
        var hours = ms / 3_600_000;
        var minutes = (ms % 3_600_000) / 60_000;
        var seconds = (ms % 60_000) / 1_000;
        var millis = ms % 1_000;
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:D2}:{1:D2}:{2:D2},{3:D3}",
            hours, minutes, seconds, millis);
    }

    /// <summary>Encodes an SRT string as UTF-8 bytes without BOM, for file writes.</summary>
    public static byte[] ToUtf8Bytes(string srt) => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(srt);
}