using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;
using WinUI = Microsoft.UI.Xaml.Controls;

namespace AudioNovelify.Uno.Components;

public sealed class ScriptComponent : Component
{
    private const string DefaultAnnotateSystem =
        "Split book text into JSON chunks with speaker, text, emotion, intensity, instruct.";
    private const string DefaultAnnotateUser = "Annotate this book text as a JSON array:";

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var projectCtx = UseContext(AppContexts.Project);
        if (projectCtx.ActiveProject is not { } project)
            return ReactorHelpers.NoProjectSelected("Script", projectCtx.NavigateTo, projectCtx.OpenCreateProject);

        var (bookText, setBookText) = UseState(project.SourceText);
        var (status, setStatus) = UseState("");
        var (isBusy, setIsBusy) = UseState(false);
        var (rows, setRows) = UseState(new List<ScriptRow>());

        UseEffect(() =>
        {
            var disposed = false;
            async Task LoadAsync()
            {
                try
                {
                    var loaded = await services.Projects.GetScriptRowsAsync(project.Id);
                    if (!disposed)
                        setRows(loaded.ToList());
                }
                catch (Exception ex)
                {
                    if (!disposed)
                        setStatus($"Failed to load script: {ex.Message}");
                }
            }
            _ = LoadAsync();
            return () => disposed = true;
        }, [project.Id]);

        async Task SaveSourceTextAsync()
        {
            try
            {
                await services.Projects.SaveSourceTextAsync(project.Id, bookText);
                projectCtx.RefreshProjects();
                setStatus("Saved source text.");
            }
            catch (Exception ex)
            {
                setStatus($"Save text failed: {ex.Message}");
            }
        }

        async Task LoadTxtAsync(string path)
        {
            try
            {
                var content = await File.ReadAllTextAsync(path);
                setBookText(content);
                await services.Projects.SaveSourceTextAsync(project.Id, content);
                projectCtx.RefreshProjects();
                setStatus($"Loaded {Path.GetFileName(path)}.");
            }
            catch (Exception ex)
            {
                setStatus($"Load failed: {ex.Message}");
            }
        }

        Task GenerateAsync()
        {
            if (string.IsNullOrWhiteSpace(bookText))
            {
                setStatus("Enter book text first.");
                return Task.CompletedTask;
            }

            return ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Annotating script...", async () =>
            {
                var cfg = services.Config;
                var (sysPrompt, usrPrompt) = PromptService.Resolve(
                    cfg.AnnotatePromptPath, DefaultAnnotateSystem, DefaultAnnotateUser);
                var annotator = new LlmScriptAnnotator(services.Llm, sysPrompt, usrPrompt);
                var chunks = await annotator.AnnotateAsync(bookText);

                services.ClearProjectWavs(project.Id);
                var updated = await services.Projects.ReplaceScriptAsync(project.Id, chunks, bookText);
                setRows(updated.ToList());
                projectCtx.RefreshProjects();
                setStatus($"Generated {updated.Count} chunks for '{project.Name}'.");
            }, "Generate failed");
        }

        Task ReviewAsync()
        {
            return ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Reviewing script...", async () =>
            {
                var existing = await services.Projects.GetScriptRowsAsync(project.Id);
                if (existing.Count == 0)
                {
                    setStatus("No script rows to review.");
                    return;
                }

                var cfg = services.Config;
                var current = existing
                    .Select(r => new ScriptChunk(r.Id, r.Speaker, r.Text, r.Emotion, r.Intensity, r.Instruct, r.Status, r.PauseAfterMs))
                    .ToList();
                var (reviewSys, _) = PromptService.Resolve(cfg.ReviewPromptPath, "", "");
                var reviewer = new LlmScriptReviewer(
                    services.Llm,
                    string.IsNullOrWhiteSpace(reviewSys) ? null : reviewSys);
                var reviewed = await reviewer.ReviewAsync(current);
                await services.Projects.ApplyReviewedScriptAsync(project.Id, reviewed);
                var reloaded = await services.Projects.GetScriptRowsAsync(project.Id);
                setRows(reloaded.ToList());
                projectCtx.RefreshProjects();
                setStatus("Reviewed.");
            }, "Review failed");
        }

        var actions = HStack(8,
            isBusy ? ProgressIndeterminate().Width(100) : Empty(),
            ReactorHelpers.BrowseFileButton("Load .txt...", path => _ = LoadTxtAsync(path), isEnabled: !isBusy),
            Button("Save Text", () => _ = SaveSourceTextAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Review Script", () => _ = ReviewAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Generate Annotated Script", () => _ = GenerateAsync()).PrimaryButton().IsEnabled(!isBusy));

        var leftPane = StudioUI.Panel(
            StudioUI.Rows(10,
                (GridSize.Auto, StudioUI.Columns(8,
                    (GridSize.Star(1), StudioUI.SectionTitle("Source Text")),
                    (GridSize.Auto, StudioUI.Badge($"{bookText.Length} chars")))),
                (GridSize.Star(1), TextBox(bookText, setBookText, placeholderText: "Paste book text or .txt content here")
                    .StudioInput()
                    .VAlign(VerticalAlignment.Stretch)
                    .OnMount(el =>
                    {
                        var tb = (WinUI.TextBox)el;
                        tb.AcceptsReturn = true;
                        tb.TextWrapping = TextWrapping.Wrap;
                    }))));

        Element chunkListContent = rows.Count == 0
            ? StudioUI.EmptyState("No annotated chunks yet", "Paste or load book prose on the left, then click Generate Annotated Script.")
            : StudioUI.VScroll(VStack(8,
                ForEach(rows, r =>
                    StudioUI.ListRow(VStack(6,
                        StudioUI.Columns(8,
                            (GridSize.Star(1), StudioUI.CardTitle(r.Speaker)),
                            (GridSize.Auto, StudioUI.Badge(r.Emotion, BadgeTone.Accent))),
                        StudioUI.BodyText(r.Text)
                    )).WithKey($"row-{r.Id}")
                )
            ));

        var rightPane = StudioUI.Panel(
            StudioUI.Rows(10,
                (GridSize.Auto, StudioUI.Columns(8,
                    (GridSize.Star(1), StudioUI.SectionTitle("Annotated Chunks")),
                    (GridSize.Auto, StudioUI.Badge($"{rows.Count} chunks", rows.Count > 0 ? BadgeTone.Accent : BadgeTone.Neutral)))),
                (GridSize.Star(1), chunkListContent)));

        return StudioUI.ProjectWorkspacePage(
            projectCtx,
            project,
            "Script",
            "Annotate source prose into dialogue chunks and refine emotional delivery.",
            actions,
            status,
            StudioUI.Columns(16,
                (GridSize.Star(1), leftPane),
                (GridSize.Star(1.15), rightPane)),
            scrollableBody: false);
    }
}
