using System.Globalization;
using System.Text;

namespace AudioNovelify.Distribution;

/// <summary>
/// Static RSS 2.0 feed generator (roadmap M3, distribution brainstorm #2): channel
/// plus one &lt;item&gt; per episode with enclosure, pubDate and GUID. Pure string math;
/// writing the file and hosting it are the caller's problem. Every user/episode string
/// is XML-escaped (ampersands, angle brackets, quotes, apostrophes) so titles and
/// descriptions from LLM output can never break the feed.
/// </summary>
public static class RssFeedGenerator
{
    /// <summary>
    /// Builds the full feed.xml document. Episodes are ordered by <see cref="EpisodeMetadata.EpisodeNumber"/>
    /// ascending (oldest first), which is what podcast directories expect for enclosure GUID matching;
    /// ties keep input order (stable sort).
    /// </summary>
    public static string BuildFeed(
        string seriesTitle,
        string channelDescription,
        string feedUrl,
        IReadOnlyList<EpisodeMetadata> episodes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(seriesTitle);
        ArgumentException.ThrowIfNullOrWhiteSpace(feedUrl);
        ArgumentNullException.ThrowIfNull(episodes);

        // Newest-first is the RSS convention; sort by episode number descending, stable.
        var ordered = episodes
            .OrderByDescending(e => e.EpisodeNumber)
            .ToList();

        var latestPub = ordered.Count > 0
            ? ordered.Max(e => e.PublishedUtc)
            : DateTimeOffset.UnixEpoch;

        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.AppendLine("<rss version=\"2.0\" xmlns:itunes=\"http://www.itunes.com/dtds/podcast-1.0.dtd\">");
        sb.AppendLine("  <channel>");
        sb.Append("    <title>").Append(Escape(seriesTitle)).AppendLine("</title>");
        sb.Append("    <description>").Append(Escape(channelDescription ?? string.Empty)).AppendLine("</description>");
        sb.Append("    <link>").Append(Escape(feedUrl)).AppendLine("</link>");
        sb.AppendLine("    <language>en</language>");
        sb.Append("    <lastBuildDate>").Append(FormatRfc822(latestPub)).AppendLine("</lastBuildDate>");
        sb.Append("    <itunes:author>").Append(Escape(seriesTitle)).AppendLine("</itunes:author>");
        sb.Append("    <itunes:summary>").Append(Escape(channelDescription ?? string.Empty)).AppendLine("</itunes:summary>");
        sb.AppendLine("    <itunes:explicit>false</itunes:explicit>");

        foreach (var ep in ordered)
        {
            sb.AppendLine("    <item>");
            sb.Append("      <title>").Append(Escape(ep.Title)).AppendLine("</title>");
            sb.Append("      <description>").Append(Escape(ep.Description)).AppendLine("</description>");
            sb.Append("      <guid isPermaLink=\"false\">").Append(Escape(ep.Guid)).AppendLine("</guid>");
            sb.Append("      <pubDate>").Append(FormatRfc822(ep.PublishedUtc)).AppendLine("</pubDate>");
            if (!string.IsNullOrWhiteSpace(ep.EnclosureUrl) && ep.EnclosureLengthBytes > 0)
            {
                sb.Append("      <enclosure url=\"").Append(Escape(ep.EnclosureUrl))
                  .Append("\" length=\"").Append(ep.EnclosureLengthBytes.ToString(CultureInfo.InvariantCulture))
                  .Append("\" type=\"audio/mpeg\"/>");
                sb.AppendLine();
            }
            if (ep.Duration is { } d && d > TimeSpan.Zero)
            {
                sb.Append("      <itunes:duration>").Append(FormatItunesDuration(d)).AppendLine("</itunes:duration>");
            }
            sb.AppendLine("    </item>");
        }

        sb.AppendLine("  </channel>");
        sb.AppendLine("</rss>");
        return sb.ToString();
    }

    /// <summary>
    /// Escapes a string for XML text/attribute content: the five XML predefined entities.
    /// Order matters (ampersand first). Never returns null; null becomes empty.
    /// </summary>
    public static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var sb = new StringBuilder(value.Length + 16);
        foreach (var c in value)
        {
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&apos;"); break;
                default: sb.Append(c); break;
            }
        }

        return sb.ToString();
    }

    /// <summary>RFC-822/RSS pubDate format, e.g. "Mon, 21 Dec 2026 12:00:00 +0000" (always GMT).</summary>
    public static string FormatRfc822(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("ddd, dd MMM yyyy HH:mm:ss 'GMT'", CultureInfo.InvariantCulture);

    /// <summary>
    /// iTunes duration: "H:MM:SS" when hours &gt; 0, else "MM:SS"; seconds component always present.
    /// </summary>
    public static string FormatItunesDuration(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(duration), "Duration cannot be negative.");

        var total = (long)Math.Floor(duration.TotalSeconds);
        var hours = total / 3600;
        var minutes = (total % 3600) / 60;
        var seconds = total % 60;

        return hours > 0
            ? string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", hours, minutes, seconds)
            : string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", minutes, seconds);
    }
}