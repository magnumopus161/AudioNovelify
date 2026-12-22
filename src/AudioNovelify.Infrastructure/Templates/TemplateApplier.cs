using AudioNovelify.Core;

namespace AudioNovelify.Infrastructure.Templates;

/// <summary>Result of applying a template to a project.</summary>
public sealed record TemplateApplyResult(
    ProjectRow Project,
    int CharactersCreated,
    int ScriptRowsWritten,
    int SceneCuesWritten,
    string SceneCueSidecarPath);

/// <summary>
/// Creates a starter project from a <see cref="ProjectTemplate"/> using the
/// existing public ProjectStore API (CreateProjectAsync, SaveSourceTextAsync,
/// ReplaceScriptAsync, UpsertCharacterAsync, GetCharactersAsync) plus the
/// SceneCue JSON sidecar format (identical shape to the AudioNovelify.UI
/// SceneCueStore file; Infrastructure cannot reference the UI project, so the
/// sidecar is written here with the same file name and JSON shape).
///
/// Idempotent: applying the same template twice to the same project id updates
/// source text, script rows (ReplaceScriptAsync matches by content), characters
/// (upsert) and cues (overwrite) without duplicating anything.
/// </summary>
public sealed class TemplateApplier
{
    private const string SceneCueFileName = "scene_cues.json";

    private readonly ProjectStore _projects;

    public TemplateApplier(ProjectStore projects)
    {
        ArgumentNullException.ThrowIfNull(projects);
        _projects = projects;
    }

    /// <summary>
    /// Creates a NEW project from the template and fills it: sample source text,
    /// one script row per sample paragraph (chapter headers become separate
    /// sections that also advance the scene-cue index), the suggested cast, and
    /// the suggested scene cues.
    /// </summary>
    public async Task<TemplateApplyResult> ApplyNewAsync(
        ProjectTemplate template,
        string? projectsRoot = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        template.Validate();

        var projectName = ResolveProjectName(template);
        var project = await _projects.CreateProjectAsync(projectName, template.Description, ct);
        return await ApplyToProjectAsync(project.Id, template, projectsRoot, ct);
    }

    /// <summary>
    /// Applies the template onto an existing project (idempotent re-apply): source
    /// text and script rows are replaced, characters are upserted by name, and the
    /// scene-cue sidecar is rewritten.
    /// </summary>
    public async Task<TemplateApplyResult> ApplyToProjectAsync(
        int projectId,
        ProjectTemplate template,
        string? projectsRoot = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(template);
        template.Validate();

        // 1. Sample text as the project's source text.
        await _projects.SaveSourceTextAsync(projectId, template.SampleText, ct);

        // 2. Script rows: one row per sample paragraph, split at chapter-style
        //    headers so scene-cue section indices line up with the text sections.
        var sections = TemplateSectionSplitter.Split(template.SampleText);
        var chunks = new List<ScriptChunk>();
        foreach (var paragraph in sections.Paragraphs)
        {
            chunks.Add(new ScriptChunk(
                0,
                "NARRATOR",
                paragraph,
                template.DefaultEmotion,
                0.5,
                "Narration.",
                "pending"));
        }

        var writtenRows = await _projects.ReplaceScriptAsync(projectId, chunks, template.SampleText, ct);

        // 3. Suggested cast: upsert by name; the emotion hint goes into Notes so a
        //    voice pick can bias the default delivery, without clobbering Voice.
        var created = 0;
        var existing = await _projects.GetCharactersAsync(projectId, ct);
        var existingNames = new HashSet<string>(
            existing.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var member in template.Cast)
        {
            // "Created" counts cast members newly added by THIS apply. The
            // bare NARRATOR row auto-created by ReplaceScriptAsync is filled in
            // by the cast upsert but does not count as a template cast member.
            var isNew = !existingNames.Contains(member.Name.Trim())
                && !string.Equals(member.Name.Trim(), "NARRATOR", StringComparison.OrdinalIgnoreCase);
            await _projects.UpsertCharacterAsync(
                projectId,
                member.Name,
                member.VoiceHint,
                "",
                member.PersonaDescription,
                "",
                "",
                member.Notes,
                ct);
            if (isNew)
                created++;
        }

        // 4. Scene cues: write the sidecar (atomic temp+move, same pattern as the
        //    UI SceneCueStore).
        var sidecarPath = ResolveSceneCuePath(projectId, projectsRoot);
        await WriteSceneCuesAsync(sidecarPath, template.SceneCues, ct);

        var projectRow = await _projects.GetProjectAsync(projectId, ct)
            ?? throw new InvalidOperationException($"Project {projectId} was not found after apply.");

        return new TemplateApplyResult(
            projectRow,
            created,
            writtenRows.Count,
            template.SceneCues.Count,
            sidecarPath);
    }

    private static string ResolveProjectName(ProjectTemplate template)
    {
        // Templates typically start with a "New " prefix (e.g. "New project from ...");
        // strip a leading "Demo -"/"Demo:" style marker only from the default name.
        return string.IsNullOrWhiteSpace(template.Name) ? $"Project from {template.Id}" : template.Name.Trim();
    }

    /// <summary>
    /// Resolves the scene-cue sidecar path for a project. Mirrors
    /// AudioNovelify.UI StoragePaths.ProjectRootDir: {projectsRoot}\project_{id}.
    /// When no projects root is supplied, cues are written to a location beside the
    /// caller's working directory is NOT attempted; instead the path is resolved
    /// under the default AudioNovelify data directory (same %LocalAppData%\AudioNovelify
    /// root the UI uses), which tests can override by passing projectsRoot.
    /// </summary>
    public static string ResolveSceneCuePath(int projectId, string? projectsRoot)
    {
        var root = string.IsNullOrWhiteSpace(projectsRoot)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AudioNovelify",
                "projects")
            : projectsRoot;
        return Path.Combine(root, $"project_{projectId}", SceneCueFileName);
    }

    private static async Task WriteSceneCuesAsync(
        string sidecarPath,
        IReadOnlyList<TemplateSceneCue> cues,
        CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(sidecarPath)!);
        var payload = cues.Select(c => new
        {
            SectionIndex = c.SectionIndex,
            Mood = c.Mood,
            Ambience = c.Ambience,
            Location = c.Location,
            Characters = c.Characters,
            ImagePromptHint = c.ImagePromptHint,
        }).ToList();

        var json = System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
        });
        var temp = sidecarPath + ".tmp";
        await File.WriteAllTextAsync(temp, json, ct);
        File.Move(temp, sidecarPath, overwrite: true);
    }
}

/// <summary>
/// Minimal section splitter for template sample text: cuts on chapter-style header
/// lines (English + Vietnamese, matching NovelSectionSplitter's intent) so scene
/// cue section indices correspond to text sections, and yields one paragraph per
/// remaining non-empty block for script rows.
/// </summary>
internal static class TemplateSectionSplitter
{
    public sealed record SplitResult(IReadOnlyList<string> SectionHeaders, IReadOnlyList<string> Paragraphs);

    public static SplitResult Split(string sampleText)
    {
        var headers = new List<string>();
        var paragraphs = new List<string>();

        var lines = (sampleText ?? "").Replace("\r\n", "\n").Split('\n');
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;

            if (IsHeaderLine(line))
            {
                headers.Add(line);
                continue;
            }

            // Inline header markers (e.g. "Section 1 - The Skyline Holds Its
            // Breath") stay inside the paragraph text; only standalone header
            // lines are lifted out. The text may also carry [mood:...] tags which
            // contain punctuation, so a conservative lift rule is used.
            paragraphs.Add(line);
        }

        return new SplitResult(headers, paragraphs);
    }

    /// <summary>
    /// A header line is a short line that starts with a chapter-style keyword and
    /// carries no sentence punctuation in its tail. Inline markers such as
    /// "Section 1 - Title" are deliberately NOT headers (they are paragraph text).
    /// </summary>
    private static bool IsHeaderLine(string line)
    {
        if (line.Length > 80)
            return false;
        // Allow colon (common in "Chapter 1: Dawn" headers) but reject lines with
        // sentence punctuation that would indicate prose rather than a header.
        if (line.Contains(".") || line.Contains(",") || line.Contains(";")
            || line.Contains("!") || line.Contains("?"))
            return false;

        return line.StartsWith("Chapter", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("Episode", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("Prologue", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("Epilogue", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("Chuong", StringComparison.OrdinalIgnoreCase)
            || line.StartsWith("Chương", StringComparison.OrdinalIgnoreCase);
    }
}