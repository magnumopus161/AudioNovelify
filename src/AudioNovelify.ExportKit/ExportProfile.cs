using System.Globalization;

namespace AudioNovelify.ExportKit;

/// <summary>
/// One export configuration: what to produce (<see cref="Targets"/>), at what
/// quality, and how the files are named (<see cref="NamingTemplate"/>).
/// Built by the caller (Result screen / EpisodeRunner wiring); consumed by
/// <see cref="OutputLayout"/> and <see cref="ExportOrchestrator"/>.
/// </summary>
public sealed class ExportProfile
{
    /// <summary>Default template: <c>{project}-{yyyyMMdd}-{kind}</c> (e.g. <c>MyNovel-20261222-video</c>).</summary>
    public const string DefaultNamingTemplate = "{project}-{yyyyMMdd}-{kind}";

    private static readonly string[] SupportedTokens = ["{project}", "{yyyyMMdd}", "{kind}"];

    /// <summary>Human-readable profile name (shown in the UI, recorded in the manifest).</summary>
    public required string Name { get; init; }

    /// <summary>Artifact kinds this profile produces; at least one.</summary>
    public required IReadOnlyList<ExportTarget> Targets { get; init; }

    /// <summary>Quality preset applied to every task unless a task overrides it.</summary>
    public ExportQuality Quality { get; init; } = ExportQuality.Source;

    /// <summary>Naming template; must contain at least one supported token.</summary>
    public string NamingTemplate { get; init; } = DefaultNamingTemplate;

    public ExportProfile() { }

    public ExportProfile(string name, IReadOnlyList<ExportTarget> targets)
    {
        Name = name;
        Targets = targets;
    }

    /// <summary>
    /// Renders the naming template for one target kind. Unknown templates or
    /// unsupported tokens throw <see cref="ArgumentException"/>; unsupported
    /// characters in <paramref name="project"/> are replaced with '_'.
    /// </summary>
    public string ResolveFileName(string project, ExportTarget kind, DateTimeOffset timestampUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(project);
        ValidateTemplate(NamingTemplate);

        var safe = Sanitize(project);
        var kindSlug = Slug(kind);

        return NamingTemplate
            .Replace("{project}", safe, StringComparison.Ordinal)
            .Replace("{yyyyMMdd}", FormatDate(timestampUtc), StringComparison.Ordinal)
            .Replace("{kind}", kindSlug, StringComparison.Ordinal);
    }

    private static string FormatDate(DateTimeOffset timestampUtc) =>
        timestampUtc.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    private static void ValidateTemplate(string template)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(template);
        if (!SupportedTokens.Any(t => template.Contains(t, StringComparison.Ordinal)))
            throw new ArgumentException(
                $"Naming template must contain at least one of: {string.Join(", ", SupportedTokens)}.",
                nameof(template));
    }

    private static string Slug(ExportTarget kind) => kind switch
    {
        ExportTarget.AudioOnly => "audio",
        ExportTarget.AudioWithBgm => "audio-bgm",
        ExportTarget.Video => "video",
        ExportTarget.Subtitles => "subtitles",
        ExportTarget.M4b => "m4b",
        ExportTarget.Podcast => "podcast",
        _ => kind.ToString(),
    };

    private static string Sanitize(string project)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(project.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "project" : cleaned;
    }
}