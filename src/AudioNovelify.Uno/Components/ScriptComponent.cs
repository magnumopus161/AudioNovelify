using AudioNovelify.AnnotationStudio;
using AudioNovelify.BookImport;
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

    /// <summary>Script rows shown at once; a novel has thousands and they are not virtualized.</summary>
    private const int RowsPerPage = 100;

    private sealed record ScriptView(IReadOnlyList<ScriptRow> Rows, IReadOnlyList<ScriptChapter> Chapters);

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var projectCtx = UseContext(AppContexts.Project);
        if (projectCtx.ActiveProject is not { } project)
            return ReactorHelpers.NoProjectSelected("Script", projectCtx.NavigateTo, projectCtx.OpenCreateProject);

        var store = services.DbPath;
        // The draft, not component state, owns the source text: see SourceDraft.
        var draft = SourceDraft.For(store, project.Id);

        var (status, setStatus) = UseState("");
        var (isBusy, setIsBusy) = UseState(false);
        var (view, setView) = UseState(new ScriptView([], []));
        var (rowChapter, setRowChapter) = UseState(0);
        var (rowPage, setRowPage) = UseState(0);
        var (sceneCueCount, setSceneCueCount) = UseState(0);
        var (_, setRenderTick) = UseState(0);
        var renderTickRef = UseRef(0);
        var chaptersRef = UseRef<(int Generation, IReadOnlyList<BookChapter> List)>((-1, []));

        void Rerender() => setRenderTick(++renderTickRef.Current);

        Task SaveWriteAsync(string text) => services.Projects.SaveSourceTextAsync(project.Id, text);

        async Task ShowRowsAsync(IReadOnlyList<ScriptRow> loaded)
        {
            var chapters = await ScriptChapterCatalog.BuildAsync(
                loaded.Select(r => (r.ChapterIndex, r.Text)).ToList(),
                BookChapters.Split(draft.FullText));
            setView(new ScriptView(loaded, chapters));
        }

        UseEffect(() =>
        {
            var disposed = false;
            async Task LoadAsync()
            {
                try
                {
                    await draft.ReloadAsync(async () => (await services.Projects.GetProjectAsync(project.Id))?.SourceText);
                    if (disposed)
                        return;
                    Rerender();
                    var loaded = await services.Projects.GetScriptRowsAsync(project.Id);
                    var cues = await new SceneCueStore().LoadAsync(StoragePaths.ProjectRootDir(services.ProjectsDir, project.Id));
                    if (disposed)
                        return;
                    await ShowRowsAsync(loaded);
                    setSceneCueCount(cues.Count);
                }
                catch (Exception ex)
                {
                    if (!disposed)
                        setStatus($"Failed to load script: {ex.Message}");
                }
            }

            async Task SaveOnLeaveAsync()
            {
                try
                {
                    if (await draft.SaveAsync(SaveWriteAsync) == SourceSaveOutcome.Saved)
                        projectCtx.RefreshProjects();
                }
                catch (Exception ex)
                {
                    // The draft stays dirty in memory and is shown again on return.
                    services.LogError($"Saving source text on leaving the Script page failed [project={project.Id}]: {ex}");
                }
            }

            _ = LoadAsync();
            return () =>
            {
                disposed = true;
                _ = SaveOnLeaveAsync();
            };
        }, [project.Id]);

        // Returns false when there is nothing usable to work on.
        async Task<bool> SaveDraftAsync()
        {
            var outcome = await draft.SaveAsync(SaveWriteAsync);
            if (outcome == SourceSaveOutcome.Saved)
                projectCtx.RefreshProjects();
            return outcome != SourceSaveOutcome.RefusedEmpty;
        }

        async Task SaveSourceTextAsync()
        {
            try
            {
                setStatus(await SaveDraftAsync()
                    ? "Saved source text."
                    : "Not saved: the source text is empty, so the stored text was kept.");
            }
            catch (Exception ex)
            {
                setStatus($"Save text failed: {ex.Message}");
            }
        }

        Task ImportAsync(string path) =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, $"Importing {Path.GetFileName(path)}...", async () =>
            {
                draft.Replace(await BookImporter.ImportAsync(path));
                Rerender();
                await SaveDraftAsync();
                setStatus($"Loaded {Path.GetFileName(path)}: {draft.Length:N0} characters, {draft.ChapterCount} chapter(s).");
            }, "Load failed");

        // Runs a cancellable LLM job; Cancel leaves the stored script untouched.
        async Task RunJobAsync(string busyStatus, string errorPrefix, Func<CancellationToken, Task> job)
        {
            if (ScriptAnnotationService.TryStart(store, project.Id) is not { } cts)
            {
                setStatus("A script job is already running for this project.");
                return;
            }

            var ct = cts.Token;
            try
            {
                await ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, busyStatus, async () =>
                {
                    try
                    {
                        await job(ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        setStatus("Cancelled. The script was not changed.");
                    }
                }, errorPrefix);
            }
            finally
            {
                ScriptAnnotationService.Finish(store, project.Id);
                Rerender();
            }
        }

        // onlyChapter null means the whole book.
        async Task GenerateAsync(int? onlyChapter)
        {
            if (!draft.IsLoaded || string.IsNullOrWhiteSpace(draft.FullText))
            {
                setStatus("Enter book text first.");
                return;
            }

            await RunJobAsync("Annotating script...", "Generate failed", async ct =>
            {
                await SaveDraftAsync();
                var text = draft.FullText;
                var chapters = BookChapters.Split(text);
                var targets = onlyChapter is int only ? chapters.Where(c => c.Index == only).ToList() : chapters.ToList();

                var cfg = services.Config;
                var (customSys, customUsr) = PromptService.Resolve(cfg.AnnotatePromptPath, "", "");
                // The custom template is a style preamble on each per-scene prompt;
                // the JSON contract must stay because the parser validates it.
                var preamble = customUsr is { Length: > 0 } && !string.IsNullOrWhiteSpace(customSys)
                    ? $"{customSys.Trim()}\n\n{customUsr.Trim()}"
                    : string.IsNullOrWhiteSpace(customUsr) ? null : customUsr.Trim();
                var settings = new AnnotationSettings(
                    preamble,
                    string.IsNullOrWhiteSpace(customSys) ? DefaultAnnotateSystem : customSys,
                    string.IsNullOrWhiteSpace(preamble) ? DefaultAnnotateUser : preamble + "\n\n" + DefaultAnnotateUser,
                    cfg.UseFullLlmAnnotation);

                // Series memory (M3): a series-bound project with no saved cast yet is
                // seeded from the series' stored memory, so volume N+1 continues the
                // story state of volumes 1..N instead of annotating cold.
                var memory = new AudioNovelify.Infrastructure.Series.SeriesMemoryStore(services.DbFactory);
                var seed = project.SeriesId is int
                    ? await memory.SeedAnnotationAsync(project.Id, ct)
                    : null;

                // Tell the model the cast the project already has, so it does not invent variants.
                var cast = (await services.Projects.GetCharactersAsync(project.Id)).Select(c => c.Name).ToList();
                var known = seed ?? new SceneSummaryAccumulator();
                known.AddCharacters(cast);

                // Splitting and parsing a novel is CPU work; keep it off the UI thread.
                IProgress<string> progress = new Progress<string>(setStatus);
                var result = await Task.Run(() => ScriptAnnotationService.AnnotateAsync(
                    services.Llm, text, targets, settings, known, progress.Report, ct), ct);
                ct.ThrowIfCancellationRequested();
                if (result.Chunks.Count == 0)
                    throw new InvalidOperationException("Annotation produced no chunks; the script was not changed.");

                var chunks = result.Chunks;
                var chapterIndexes = result.ChapterIndexes;
                var cues = result.Cues;
                var projectRoot = StoragePaths.ProjectRootDir(services.ProjectsDir, project.Id);
                if (onlyChapter is int chapter)
                {
                    var existing = await services.Projects.GetScriptRowsAsync(project.Id);
                    (chunks, chapterIndexes) = ScriptAnnotationService.MergeChapter(existing, chapter, result.Chunks);
                    if (chapters.Count > 1)
                    {
                        var kept = await new SceneCueStore().LoadAsync(projectRoot);
                        cues = kept.Where(c => c.SectionIndex != chapter).Concat(result.Cues)
                            .OrderBy(c => c.SectionIndex).ToList();
                    }
                }

                // Diff-and-update replace: ProjectStore keeps row Ids and Status for
                // unchanged content, so rendered audio and manual edits survive
                // re-annotation. The source text is never written from here: it may
                // have been edited since this run started.
                var updated = await services.Projects.ReplaceScriptAsync(
                    project.Id, chunks, chapterIndexes: chapterIndexes);
                await new SceneCueStore().SaveAsync(projectRoot, cues);

                // Save the extended memory back so the NEXT volume seeds from this one.
                // Never fatal: the annotation itself already succeeded.
                if (seed is not null && project.SeriesId is int seriesId)
                {
                    try
                    {
                        await memory.SaveMemoryAsync(seriesId, project.Id, result.Accumulator);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        System.Diagnostics.Trace.TraceWarning(
                            $"Script annotation: series memory save failed for series {seriesId}: {ex.Message}");
                    }
                }

                await ShowRowsAsync(updated);
                setSceneCueCount(cues.Count);
                projectCtx.RefreshProjects();

                var notes = result.SingleShotChapterCount > 0
                    ? $" ({result.SingleShotChapterCount} chapter(s) used single-shot fallback)"
                    : result.FailedSectionCount > 0
                        ? $" ({result.FailedSectionCount} section(s) fell back to unannotated chunks)"
                        : "";
                var attribution = result.Stats.UsedDeterministicRouting
                    ? " " + result.Stats.ToStatusNote()
                    : "";
                services.LogError(
                    $"Annotation run [project={project.Id}]: {result.SectionCount} sections, "
                    + $"{result.Chunks.Count} chunks, {attribution.Trim()}, fullLlm={cfg.UseFullLlmAnnotation}.");
                var added = (await services.Projects.GetCharactersAsync(project.Id))
                    .Count(c => !cast.Contains(c.Name, StringComparer.OrdinalIgnoreCase));
                setStatus($"Generated {result.Chunks.Count} chunks for '{project.Name}' across {result.SectionCount} scene(s), "
                    + $"{added} new character(s). Next: step 3, review characters and assign voices.{notes}{attribution}");
            });
        }

        void AnnotateCurrentChapter()
        {
            // Re-split first so headings typed since the last page change are counted.
            draft.GoToPage(draft.PageIndex);
            Rerender();
            _ = GenerateAsync(draft.ChapterIndex);
        }

        Task ReviewAsync() =>
            RunJobAsync("Reviewing script...", "Review failed", async ct =>
            {
                var existing = await services.Projects.GetScriptRowsAsync(project.Id, ct);
                if (existing.Count == 0)
                {
                    setStatus("No script rows to review.");
                    return;
                }

                var (reviewSys, _) = PromptService.Resolve(services.Config.ReviewPromptPath, "", "");
                IProgress<string> progress = new Progress<string>(setStatus);
                var reviewed = await Task.Run(() => ScriptAnnotationService.ReviewAsync(
                    services.Llm, existing,
                    string.IsNullOrWhiteSpace(reviewSys) ? null : reviewSys,
                    progress.Report, ct), ct);
                await services.Projects.ApplyReviewedScriptAsync(project.Id, reviewed);
                await ShowRowsAsync(await services.Projects.GetScriptRowsAsync(project.Id));
                projectCtx.RefreshProjects();
                setStatus("Reviewed.");
            });

        var jobRunning = ScriptAnnotationService.IsRunning(store, project.Id);
        var idle = !isBusy && !jobRunning;

        var actions = HStack(8,
            idle ? Empty() : ProgressIndeterminate().Width(100),
            jobRunning
                ? Button("Cancel", () =>
                {
                    ScriptAnnotationService.Cancel(store, project.Id);
                    setStatus("Cancelling...");
                }).SecondaryButton()
                : Empty(),
            ReactorHelpers.BrowseFileButton("Import book...", path => _ = ImportAsync(path), isEnabled: idle && draft.IsLoaded),
            Button("Save Text", () => _ = SaveSourceTextAsync()).SecondaryButton().IsEnabled(idle && draft.IsLoaded),
            Button("Review Emotions (optional)", () => _ = ReviewAsync()).SecondaryButton().IsEnabled(idle),
            Button("Generate Annotated Script", () => _ = GenerateAsync(null)).PrimaryButton().IsEnabled(idle && draft.IsLoaded));

        // The box is rebuilt for each generation, so its callback can only write to the page it shows.
        var generation = draft.Generation;
        if (chaptersRef.Current.Generation != generation)
            chaptersRef.Current = (generation, BookChapters.Split(draft.FullText));
        var sourceChapters = chaptersRef.Current.List;

        void GoToPage(int page)
        {
            draft.GoToPage(page);
            Rerender();
        }

        Element navigation = draft.PageCount == 1
            ? Empty()
            : VStack(6,
                StudioUI.Columns(8,
                    (GridSize.Star(1), sourceChapters.Count > 1
                        ? ComboBox(sourceChapters.Select(c => $"{c.Index + 1}. {c.Title}").ToArray(), draft.ChapterIndex, index =>
                            {
                                if (index < 0 || index == draft.ChapterIndex)
                                    return;
                                draft.GoToChapter(index);
                                Rerender();
                            }).StudioInput().HAlign(HorizontalAlignment.Stretch)
                        : Empty()),
                    (GridSize.Auto, sourceChapters.Count > 1
                        ? Button("Annotate Chapter", AnnotateCurrentChapter).SecondaryButton().IsEnabled(idle)
                        : Empty())),
                StudioUI.Columns(8,
                    (GridSize.Auto, Button("Previous page", () => GoToPage(draft.PageIndex - 1))
                        .SecondaryButton().IsEnabled(draft.PageIndex > 0)),
                    (GridSize.Star(1), StudioUI.MutedText($"Page {draft.PageIndex + 1} of {draft.PageCount}")),
                    (GridSize.Auto, Button("Next page", () => GoToPage(draft.PageIndex + 1))
                        .SecondaryButton().IsEnabled(draft.PageIndex < draft.PageCount - 1))));

        var leftPane = StudioUI.Panel(
            StudioUI.Rows(10,
                (GridSize.Auto, StudioUI.Columns(8,
                    (GridSize.Star(1), StudioUI.SectionTitle("Source Text")),
                    (GridSize.Auto, StudioUI.Badge($"{draft.Length:N0} chars")))),
                (GridSize.Auto, navigation),
                (GridSize.Star(1), TextBox(draft.PageText, v =>
                    {
                        if (draft.Edit(generation, v))
                            Rerender();
                    }, placeholderText: draft.IsLoaded ? "Paste book text, or use Import book..." : "Loading...")
                    .StudioInput()
                    .IsReadOnly(!draft.IsLoaded)
                    .VAlign(VerticalAlignment.Stretch)
                    .OnMount(el =>
                    {
                        var tb = (WinUI.TextBox)el;
                        tb.AcceptsReturn = true;
                        tb.TextWrapping = TextWrapping.Wrap;
                        // Reactor assigns Text before this runs, while AcceptsReturn is still
                        // false, which cuts it to the first line. Assign the page again.
                        if (generation == draft.Generation)
                        {
                            tb.Text = draft.PageText;
                            draft.Shown(generation);
                        }
                    })
                    .WithKey($"source-{generation}"))));

        // Rows, one chapter and one page at a time.
        var shownChapter = Math.Clamp(rowChapter, 0, Math.Max(0, view.Chapters.Count - 1));
        var chapterRows = view.Chapters.Count > 1
            ? view.Rows.Where(r => r.ChapterIndex == view.Chapters[shownChapter].ChapterIndex).ToList()
            : view.Rows;
        var rowPageCount = Math.Max(1, (chapterRows.Count + RowsPerPage - 1) / RowsPerPage);
        var shownPage = Math.Clamp(rowPage, 0, rowPageCount - 1);

        Element chapterPicker = view.Chapters.Count > 1
            ? ComboBox(view.Chapters.Select(c => c.Title).ToArray(), shownChapter, index =>
                {
                    if (index < 0 || index == shownChapter)
                        return;
                    setRowChapter(index);
                    setRowPage(0);
                }).StudioInput().HAlign(HorizontalAlignment.Stretch)
            : Empty();

        Element rowPager = rowPageCount > 1
            ? StudioUI.Columns(8,
                (GridSize.Auto, Button("Previous", () => setRowPage(shownPage - 1))
                    .SecondaryButton().IsEnabled(shownPage > 0)),
                (GridSize.Star(1), StudioUI.MutedText($"Chunks {shownPage * RowsPerPage + 1}–{Math.Min(chapterRows.Count, (shownPage + 1) * RowsPerPage)} of {chapterRows.Count}")),
                (GridSize.Auto, Button("Next", () => setRowPage(shownPage + 1))
                    .SecondaryButton().IsEnabled(shownPage < rowPageCount - 1)))
            : Empty();

        Element chunkListContent = view.Rows.Count == 0
            ? StudioUI.EmptyState("No annotated chunks yet", "Paste or import book prose on the left, then click Generate Annotated Script.")
            : StudioUI.VScroll(VStack(8,
                ForEach(chapterRows.Skip(shownPage * RowsPerPage).Take(RowsPerPage).ToList(), r =>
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
                    (GridSize.Auto, StudioUI.Badge($"{view.Rows.Count} chunks", view.Rows.Count > 0 ? BadgeTone.Accent : BadgeTone.Neutral)),
                    (GridSize.Auto, sceneCueCount > 0
                        ? StudioUI.Badge($"{sceneCueCount} scene cues", BadgeTone.Accent)
                        : Empty()))),
                (GridSize.Auto, VStack(6, chapterPicker, rowPager)),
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
