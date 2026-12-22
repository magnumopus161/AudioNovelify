using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;
using AudioNovelify.Uno.Services;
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
        // Keystrokes land in the ref only; the TextBox is remounted with the state
        // value on reload/load, and the badge/actions read the LIVE box text via
        // the ref. Typing in a novel-sized buffer no longer re-renders the whole
        // workspace per keystroke (same pattern as ProjectsComponent's forms).
        var bookTextRef = UseRef(project.SourceText);
        var bookBoxRef = UseRef<WinUI.TextBox?>(null);

        // A WinUI TextBox lays out its whole string on the UI thread, so handing it a
        // novel-sized text (hundreds of thousands of chars) freezes the app. Above this
        // limit the box shows a read-only head of the text; the full text stays in
        // bookTextRef and is what Generate and Save use.
        const int BoxCharLimit = 12_000;
        var isPreview = bookText.Length > BoxCharLimit;
        var boxValue = isPreview ? bookText[..BoxCharLimit] : bookText;

        var (status, setStatus) = UseState("");
        var (isBusy, setIsBusy) = UseState(false);
        var (rows, setRows) = UseState(new List<ScriptRow>());
        var (sceneCueCount, setSceneCueCount) = UseState(0);

        UseEffect(() =>
        {
            var disposed = false;
            async Task LoadAsync()
            {
                try
                {
                    var loaded = await services.Projects.GetScriptRowsAsync(project.Id);
                    if (!disposed)
                    {
                        setRows(loaded.ToList());
                        var cues = await new SceneCueStore().LoadAsync(StoragePaths.ProjectRootDir(services.ProjectsDir, project.Id));
                        if (!disposed)
                            setSceneCueCount(cues.Count);
                    }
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

        // The authoritative full text: the box only holds a preview when the text is
        // large, so reading TextBox.Text there would save a truncated novel.
        string CurrentFullText() => isPreview
            ? bookTextRef.Current ?? bookText
            : bookBoxRef.Current?.Text ?? bookTextRef.Current ?? bookText;

        async Task SaveSourceTextAsync()
        {
            try
            {
                var live = CurrentFullText();
                await services.Projects.SaveSourceTextAsync(project.Id, live);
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
                bookTextRef.Current = content;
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
                var (customSys, customUsr) = PromptService.Resolve(
                    cfg.AnnotatePromptPath, "", "");
                // The custom template is a style preamble on each per-scene prompt;
                // the JSON contract must stay because the parser validates it.
                var preamble = customUsr is { Length: > 0 } && !string.IsNullOrWhiteSpace(customSys)
                    ? $"{customSys.Trim()}\n\n{customUsr.Trim()}"
                    : string.IsNullOrWhiteSpace(customUsr) ? null : customUsr.Trim();

                // Per-section annotation with sliding-window scene state; each section runs
                // the deterministic attribution-first parser and only sends the needs-llm
                // subset to the LLM (cfg.UseFullLlmAnnotation restores full-section calls).
                // Series memory (M3): a series-bound project with no saved cast yet is
                // seeded from the series' stored memory, so volume N+1 continues the
                // story state of volumes 1..N instead of annotating cold.
                var memory = new AudioNovelify.Infrastructure.Series.SeriesMemoryStore(services.DbFactory);
                var seed = project.SeriesId is int sid
                    ? await memory.SeedAnnotationAsync(project.Id)
                    : null;

                var runner = new SectionAnnotationRunner(services.Llm);
                var state = await runner.AnnotateAsync(
                    CurrentFullText(),
                    AnnotationStudio.AnnotationPromptBuilder.DefaultSystemPrompt,
                    preamble,
                    p => setStatus($"Annotating scene {p.Done} of {p.Total}..."),
                    useFullLlm: cfg.UseFullLlmAnnotation,
                    seedAccumulator: seed);
                var result = state.Result;

                // Save the extended memory back so the NEXT volume seeds from this one.
                // Never fatal: the annotation itself already succeeded.
                if (seed is not null && project.SeriesId is int memorySeriesId)
                {
                    try
                    {
                        await memory.SaveMemoryAsync(memorySeriesId, project.Id, state.Accumulator);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        System.Diagnostics.Trace.TraceWarning(
                            $"Script annotation: series memory save failed for series {memorySeriesId}: {ex.Message}");
                    }
                }

                // Catastrophic fallback: if no section produced chunks, retry the
                // legacy whole-book single-shot path before giving up.
                IReadOnlyList<ScriptChunk> chunks = result.Chunks;
                if (chunks.Count == 0)
                {
                    setStatus("Section annotation produced no chunks; falling back to single-shot...");
                    var annotator = new LlmScriptAnnotator(
                        services.Llm,
                        string.IsNullOrWhiteSpace(customSys) ? DefaultAnnotateSystem : customSys,
                        string.IsNullOrWhiteSpace(preamble) ? DefaultAnnotateUser : preamble + "\n\n" + DefaultAnnotateUser);
                    chunks = await annotator.AnnotateAsync(CurrentFullText());
                }

                // Diff-and-update replace: ProjectStore keeps row Ids and Status for
                // unchanged content, so rendered audio and manual edits survive
                // re-annotation. Wav files are deliberately NOT cleared here.
                var updated = await services.Projects.ReplaceScriptAsync(project.Id, chunks, CurrentFullText());
                setRows(updated.ToList());

                var projectRoot = StoragePaths.ProjectRootDir(services.ProjectsDir, project.Id);
                await new SceneCueStore().SaveAsync(projectRoot, result.Cues);
                setSceneCueCount(result.Cues.Count);

                projectCtx.RefreshProjects();
                var notes = result.Chunks.Count == 0
                    ? " (single-shot fallback)"
                    : result.FailedSectionCount > 0
                        ? $" ({result.FailedSectionCount} section(s) fell back to unannotated chunks)"
                        : "";
                var attribution = result.Stats.UsedDeterministicRouting
                    ? " " + result.Stats.ToStatusNote()
                    : "";
                services.LogError(
                    $"Annotation run [project={project.Id}]: {result.SectionCount} sections, "
                    + $"{result.Chunks.Count} chunks, {attribution.Trim()}, fullLlm={cfg.UseFullLlmAnnotation}.");
                setStatus($"Generated {updated.Count} chunks for '{project.Name}' across {result.SectionCount} scene(s).{notes}{attribution}");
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
                    (GridSize.Auto, StudioUI.Badge($"{(bookTextRef.Current ?? bookText).Length:N0} chars")))),
                (GridSize.Auto, isPreview
                    ? StudioUI.MutedText($"Large text: showing the first {BoxCharLimit:N0} characters read-only so the editor stays responsive. All {bookText.Length:N0} characters are kept and used for annotation and saving.")
                    : Empty()),
                (GridSize.Star(1), TextBox(boxValue, v =>
                    {
                        // In preview mode the box only holds the head of the text; never let a
                        // programmatic Text set overwrite the full text held in the ref.
                        if (isPreview)
                            return;
                        bookTextRef.Current = v;
                        // Pasting a novel into the box would freeze the same way: switch to the
                        // read-only preview instead of laying out the whole string.
                        if (v.Length > BoxCharLimit)
                            setBookText(v);
                    }, placeholderText: "Paste book text or .txt content here")
                    .StudioInput()
                    .IsReadOnly(isPreview)
                    .VAlign(VerticalAlignment.Stretch)
                    .OnMount(el =>
                    {
                        var tb = (WinUI.TextBox)el;
                        bookBoxRef.Current = tb;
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
                        (GridSize.Auto, StudioUI.Badge($"{rows.Count} chunks", rows.Count > 0 ? BadgeTone.Accent : BadgeTone.Neutral)),
                    (GridSize.Auto, sceneCueCount > 0
                        ? StudioUI.Badge($"{sceneCueCount} scene cues", BadgeTone.Accent)
                        : Empty()))),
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
