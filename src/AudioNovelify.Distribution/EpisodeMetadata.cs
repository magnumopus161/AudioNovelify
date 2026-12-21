using System.Globalization;

namespace AudioNovelify.Distribution;

/// <summary>
/// Identity and text of one episode of a series. Pure record; the feed generator,
/// MP3 tagging and show-notes template all read from this, so the episode identity
/// lives in exactly one shape.
/// </summary>
public sealed record EpisodeMetadata
{
    /// <summary>Series (show) name, e.g. "Cafe Between Worlds".</summary>
    public required string Series { get; init; }

    /// <summary>Episode number within the series (1-based for display; the feed uses it verbatim).</summary>
    public required int EpisodeNumber { get; init; }

    /// <summary>Episode title, e.g. "The Door That Wasn't There".</summary>
    public required string Title { get; init; }

    /// <summary>Short description used as the RSS &lt;description&gt; and shown in players.</summary>
    public required string Description { get; init; }

    /// <summary>Long-form show notes (markdown); may be empty.</summary>
    public string? ShowNotes { get; init; }

    /// <summary>ISO-8601 publication date of the episode.</summary>
    public DateTimeOffset PublishedUtc { get; init; }

    /// <summary>Public enclosure URL of the MP3 (used for the RSS enclosure and GUID derivation).</summary>
    public string? EnclosureUrl { get; init; }

    /// <summary>Enclosure size in bytes (required by the RSS spec for &lt;enclosure length&gt;).</summary>
    public long EnclosureLengthBytes { get; init; }

    /// <summary>Total duration of the episode, for the iTunes &lt;itunes:duration&gt; tag.</summary>
    public TimeSpan? Duration { get; init; }

    /// <summary>Stable episode GUID for the feed. Defaults to the enclosure URL when present.</summary>
    public string Guid => !string.IsNullOrWhiteSpace(GuidOverride)
        ? GuidOverride
        : (EnclosureUrl ?? $"urn:audionovelify:episode:{Series}:{EpisodeNumber}");

    /// <summary>Optional explicit GUID override (e.g. when the feed host URL changes but the GUID must not).</summary>
    public string? GuidOverride { get; init; }

    /// <summary>Renders the show-notes markdown from the template (see <see cref="ShowNotesTemplate"/>) or this episode's own notes.</summary>
    public string RenderShowNotes() => ShowNotesTemplate.Render(this);
}

/// <summary>
/// Deterministic show-notes template builder. v1 is pure string math; the LLM
/// generator (follow-up) can replace this wholesale behind <see cref="IShowNotesGenerator"/>.
/// </summary>
public static class ShowNotesTemplate
{
    /// <summary>
    /// Builds the v1 show-notes markdown: title header, series/episode line, description,
    /// episode length when known, and the AI-narration disclosure (platforms increasingly
    /// expect synthetic-content labeling; users comply by default).
    /// </summary>
    public static string Render(EpisodeMetadata episode)
    {
        ArgumentNullException.ThrowIfNull(episode);
        if (episode.EpisodeNumber < 1)
            throw new ArgumentException("Episode number must be >= 1.", nameof(episode));

        var sb = new System.Text.StringBuilder();
        sb.Append("# ");
        sb.Append(episode.Title.Trim());
        sb.AppendLine();
        sb.AppendLine();
        sb.Append(string.Format(CultureInfo.InvariantCulture,
            "**{0}** — Episode {1}", episode.Series.Trim(), episode.EpisodeNumber));
        sb.AppendLine();

        if (episode.Duration is { } d && d > TimeSpan.Zero)
        {
            sb.AppendLine();
            sb.Append("Runtime: ");
            sb.Append(string.Format(CultureInfo.InvariantCulture, "{0:mm\\:ss}", d));
            sb.AppendLine();
        }

        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(episode.ShowNotes))
        {
            sb.AppendLine(episode.ShowNotes!.Trim());
            sb.AppendLine();
        }
        else if (!string.IsNullOrWhiteSpace(episode.Description))
        {
            sb.AppendLine(episode.Description.Trim());
            sb.AppendLine();
        }

        sb.AppendLine("---");
        sb.AppendLine("*Narrated by AudioNovelify. AI-generated voice performance.*");
        return sb.ToString();
    }
}

/// <summary>
/// Seam for LLM show-notes generation (roadmap follow-up: wire to LlmGateway).
/// v1 ships no implementation; <see cref="NullShowNotesGenerator"/> is the default.
/// </summary>
public interface IShowNotesGenerator
{
    /// <summary>Generates (or returns null to fall back to the deterministic template).</summary>
    Task<string?> GenerateAsync(EpisodeMetadata episode, CancellationToken ct = default);
}

/// <summary>Default no-op generator: always returns null so callers use the template.</summary>
public sealed class NullShowNotesGenerator : IShowNotesGenerator
{
    public Task<string?> GenerateAsync(EpisodeMetadata episode, CancellationToken ct = default)
        => Task.FromResult<string?>(null);
}