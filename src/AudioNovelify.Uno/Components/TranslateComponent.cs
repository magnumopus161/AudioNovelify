using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using WinUI = Microsoft.UI.Xaml.Controls;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

/// <summary>
/// Translates the active project's script into a new project, so the source
/// script and its renders are never overwritten.
/// </summary>
public sealed class TranslateComponent : Component
{
    private static readonly string[] HonorificLabels =
        ["Keep honorifics", "Drop honorifics", "Explain once, then drop", "Localize"];

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var projectCtx = UseContext(AppContexts.Project);
        var (language, setLanguage) = UseState("");
        var (names, setNames) = UseState("");
        var (honorifics, setHonorifics) = UseState((int)HonorificPolicy.Keep);
        var (style, setStyle) = UseState("");
        var (status, setStatus) = UseState("");
        var (isBusy, setIsBusy) = UseState(false);
        var cancel = UseRef<CancellationTokenSource?>(null);

        var projectId = projectCtx.ActiveProject?.Id;
        var bibles = new CharacterBibleStore(Path.Combine(services.DataDir, "bibles"));

        UseEffect(() =>
        {
            if (projectId is int id)
            {
                var bible = bibles.Load(id);
                setLanguage(bible.TargetLanguage);
                setHonorifics((int)bible.Honorifics);
                setStyle(bible.StyleNotes);
                setNames(string.Join("\n", bible.Characters.Select(c => $"{c.Name} = {c.TargetName}")));
            }

            return () => cancel.Current?.Cancel();
        }, [projectId ?? -1]);

        if (projectCtx.ActiveProject is not { } project)
            return ReactorHelpers.NoProjectSelected("Translate", projectCtx.NavigateTo, projectCtx.OpenCreateProject);

        CharacterBible BuildBible(string target)
        {
            var bible = bibles.Load(project.Id);
            bible.ProjectId = project.Id;
            bible.TargetLanguage = target;
            bible.Honorifics = (HonorificPolicy)honorifics;
            bible.StyleNotes = style.Trim();

            var previous = bible.Characters;
            bible.Characters = names
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split('=', 2, StringSplitOptions.TrimEntries))
                .Where(parts => parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0)
                .Select(parts => new CharacterBibleEntry
                {
                    Name = parts[0],
                    TargetName = parts[1],
                    ForbiddenVariants = previous.FirstOrDefault(c => c.Name == parts[0])?.ForbiddenVariants ?? [],
                })
                .ToList();
            return bible;
        }

        async Task TranslateAsync()
        {
            var target = language.Trim();
            if (target.Length == 0)
            {
                setStatus("Enter the target language, for example vi or English.");
                return;
            }

            using var cts = new CancellationTokenSource();
            cancel.Current = cts;
            await ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Reading script...", async () =>
            {
                try
                {
                    var bible = BuildBible(target);
                    bibles.Save(bible, project.Id);

                    var chunks = (await services.Projects.GetScriptRowsAsync(project.Id))
                        .Select(r => new ScriptChunk(r.Id, r.Speaker, r.Text, r.Emotion, r.Intensity, r.Instruct, "pending", r.PauseAfterMs))
                        .ToList();
                    if (chunks.Count == 0)
                    {
                        setStatus("This project has no script yet. Create one on the Script page first.");
                        return;
                    }

                    var translator = new LlmScriptTranslator(services.Llm);
                    var translated = new List<TranslatedRow>(chunks.Count);
                    foreach (var section in chunks.Chunk(LlmScriptTranslator.DefaultSectionSize))
                    {
                        setStatus($"Translating line {translated.Count + 1} of {chunks.Count}...");
                        translated.AddRange(await translator.TranslateAsync(section, bible, target, cts.Token));
                    }

                    // Created only now, so a failed or cancelled run leaves nothing behind.
                    var copy = await services.Projects.CreateProjectAsync(
                        $"{project.Name} ({target})", project.Description);
                    await services.Projects.ReplaceScriptAsync(
                        copy.Id, translated.Select(t => t.Chunk with { Id = 0 }).ToList());

                    string? CopyReference(string? source, int copyId)
                    {
                        if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
                            return source;

                        var folder = Path.Combine(StoragePaths.ProjectRootDir(services.ProjectsDir, copyId), "reference-voices");
                        Directory.CreateDirectory(folder);
                        var target = Path.Combine(folder, Path.GetFileName(source));
                        File.Copy(source, target, overwrite: true);
                        return target;
                    }

                    // Carry each voice over to the (possibly renamed) speaker.
                    foreach (var c in await services.Projects.GetCharactersAsync(project.Id))
                    {
                        await services.Projects.UpsertCharacterAsync(
                            copy.Id,
                            bible.LookupTargetName(c.Name) ?? c.Name,
                            c.Voice,
                            bible.LookupTargetName(c.AliasOf) ?? c.AliasOf,
                            c.PersonaDescription,
                            c.SampleText,
                            CopyReference(c.ReferenceWavPath, copy.Id),
                            c.Notes);
                    }

                    projectCtx.RefreshProjects();
                    var stray = translator.FindStraySourceNames(translated, bible);
                    setStatus($"Created project '{copy.Name}' with {translated.Count} lines. Pick it in the sidebar to render."
                        + (stray.Count > 0
                            ? $" {stray.Count} line(s) still contain a source name, starting with '{stray[0].Term}'."
                            : ""));
                }
                catch (OperationCanceledException)
                {
                    setStatus("Translation cancelled. Nothing was created.");
                }
            }, "Translation failed");
            cancel.Current = null;
        }

        var actions = HStack(8,
            isBusy ? ProgressIndeterminate().Width(100) : Empty(),
            isBusy ? Button("Cancel", () => cancel.Current?.Cancel()).SecondaryButton() : Empty(),
            Button("Translate script", () => _ = TranslateAsync()).PrimaryButton().IsEnabled(!isBusy));

        return StudioUI.ProjectWorkspacePage(
            projectCtx,
            project,
            "Translate",
            "Translate this script with your LLM into a new project. The original stays as it is.",
            actions,
            status,
            StudioUI.Panel(VStack(12,
                TextBox(language, setLanguage, placeholderText: "e.g. vi, en, Japanese", header: "Target language").StudioInput(),
                VStack(6,
                    StudioUI.FieldLabel("Honorifics"),
                    ComboBox(HonorificLabels, honorifics, idx => { if (idx >= 0) setHonorifics(idx); }).StudioInput()),
                TextBox(names, setNames, placeholderText: "Lin Yue = Lâm Nguyệt", header: "Character names (one 'source = target' per line)")
                    .StudioInput()
                    .OnMount(el =>
                    {
                        var tb = (WinUI.TextBox)el;
                        tb.AcceptsReturn = true;
                        tb.TextWrapping = TextWrapping.Wrap;
                        tb.MinHeight = 160;
                    }),
                TextBox(style, setStyle, placeholderText: "Register, tone...", header: "Style notes (optional)").StudioInput())),
            maxWidth: 760);
    }
}
