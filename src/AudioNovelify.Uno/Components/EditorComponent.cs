using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI.ViewModels;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

public sealed class EditorComponent : Component
{
    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var projectCtx = UseContext(AppContexts.Project);
        if (projectCtx.ActiveProject is not { } project)
            return ReactorHelpers.NoProjectSelected("Editor", projectCtx.NavigateTo, projectCtx.OpenCreateProject);

        var (rows, setRows) = UseState(new List<ScriptRow>());
        var (characters, setCharacters) = UseState(new List<CharacterRow>());
        var (done, setDone) = UseState(0);
        var (total, setTotal) = UseState(0);
        var (percent, setPercent) = UseState(0);
        var (status, setStatus) = UseState("");
        var rowIdsRef = UseRef(new HashSet<int>());

        async Task ReloadAsync(CancellationToken ct = default)
        {
            var loadedRows = await services.Projects.GetScriptRowsAsync(project.Id, ct);
            var loadedChars = await services.Projects.GetCharactersAsync(project.Id, ct);
            rowIdsRef.Current = loadedRows.Select(r => r.Id).ToHashSet();
            setRows(loadedRows.ToList());
            setCharacters(loadedChars.ToList());
        }

        UseEffect(() =>
        {
            var disposed = false;

            async Task LoadInitialAsync()
            {
                try
                {
                    var loadedRows = await services.Projects.GetScriptRowsAsync(project.Id);
                    var loadedChars = await services.Projects.GetCharactersAsync(project.Id);
                    if (disposed)
                        return;
                    rowIdsRef.Current = loadedRows.Select(r => r.Id).ToHashSet();
                    setRows(loadedRows.ToList());
                    setCharacters(loadedChars.ToList());
                }
                catch (Exception ex)
                {
                    if (!disposed)
                        setStatus("Failed to load editor rows: " + ex.Message);
                }
            }

            _ = LoadInitialAsync();

            return () => disposed = true;
        }, [project.Id]);

        // Track RenderJob progress for THIS project only. UiProgress events carry the
        // chunk id, which is unique per row, so an event whose id is not in the current
        // project's known rows is from a stale/other RenderJob and is ignored.
        // Counters/status update immediately; the full row reload is debounced (~250ms)
        // by the completion effect below so a busy RenderJob cannot reload every row
        // on every tick.
        UseEffect(() =>
        {
            var disposed = false;

            void OnProgress(int id, string rowStatus, int d, int t)
            {
                if (disposed || !rowIdsRef.Current.Contains(id))
                    return;
                setDone(d);
                setTotal(t);
                setPercent(ProgressAggregator.Percent(d, t));
                setStatus("Chunk " + id + ": " + EditorViewModel.StatusText(rowStatus));
            }

            services.Progress.Changed += OnProgress;
            return () =>
            {
                disposed = true;
                services.Progress.Changed -= OnProgress;
            };
        }, [project.Id]);

        // Coalesced row refresh: fires only when the current job completes
        // (done >= total > 0), debounced ~250ms so back-to-back completion
        // events collapse into a single reload.
        UseEffect(() =>
        {
            var disposed = false;

            async Task RefreshOnProgressAsync()
            {
                if (total <= 0 || done < total)
                    return;
                try
                {
                    await Task.Delay(250);
                    if (disposed)
                        return;
                    var loadedRows = await services.Projects.GetScriptRowsAsync(project.Id);
                    if (disposed)
                        return;
                    rowIdsRef.Current = loadedRows.Select(r => r.Id).ToHashSet();
                    setRows(loadedRows.ToList());
                    projectCtx.RefreshProjects();
                }
                catch (Exception ex)
                {
                    if (!disposed)
                        setStatus("Failed to refresh editor rows: " + ex.Message);
                }
            }

            _ = RefreshOnProgressAsync();
            return () =>
            {
                disposed = true;
            };
        }, [done, total, project.Id]);

        async Task RenderPendingAsync()
        {
            try
            {
                var currentRows = await services.Projects.GetScriptRowsAsync(project.Id);
                var currentChars = await services.Projects.GetCharactersAsync(project.Id);
                rowIdsRef.Current = currentRows.Select(r => r.Id).ToHashSet();
                setRows(currentRows.ToList());
                setCharacters(currentChars.ToList());

                var ids = currentRows
                    .Where(r => r.Status == "pending")
                    .OrderBy(r => r.Id)
                    .Select(r => r.Id)
                    .ToList();

                if (ids.Count == 0)
                {
                    setStatus("No pending chunks to render.");
                    return;
                }

                var profiles = currentChars
                    .Select(c => new CharacterVoiceProfile(c.Name, c.Voice, c.AliasOf, c.ReferenceWavPath))
                    .ToList();
                var fallbackVoice = string.IsNullOrWhiteSpace(services.Config.Voice)
                    ? "coral"
                    : services.Config.Voice;

                services.EnsureProjectDirs(project.Id);
                setTotal(ids.Count);
                setDone(0);
                setPercent(0);
                services.Queue.Enqueue(new RenderJob(
                    ids,
                    new TtsOptions(services.Config.TtsProvider, "cloud", "English", fallbackVoice, null),
                    ProjectId: project.Id,
                    WavDir: services.ProjectWavDir(project.Id),
                    Characters: profiles));
                setStatus($"Queued {ids.Count} pending chunks for '{project.Name}'.");
            }
            catch (Exception ex)
            {
                setStatus($"Queue failed: {ex.Message}");
            }
        }

        async Task RetryErrorsAsync()
        {
            try
            {
                var count = await services.Projects.ResetFailedToPendingAsync(project.Id);
                await ReloadAsync();
                projectCtx.RefreshProjects();
                setStatus(count == 0 ? "No error chunks found." : $"Reset {count} error chunks to pending.");
            }
            catch (Exception ex)
            {
                setStatus($"Retry failed: {ex.Message}");
            }
        }

        var fallback = string.IsNullOrWhiteSpace(services.Config.Voice)
            ? "coral"
            : services.Config.Voice;
        var charProfiles = characters
            .Select(c => new CharacterVoiceProfile(c.Name, c.Voice, c.AliasOf, c.ReferenceWavPath))
            .ToList();

        var actions = HStack(8,
            Button("Refresh", () => _ = ReloadAsync()).SecondaryButton(),
            Button("Retry Errors", () => _ = RetryErrorsAsync()).SecondaryButton(),
            Button("Render Pending", () => _ = RenderPendingAsync()).PrimaryButton());

        var doneCount = rows.Count(r => r.Status == "done");
        var pendingCount = rows.Count(r => r.Status == "pending");
        var errorCount = rows.Count(r => r.Status == "error");

        var progressPanel = StudioUI.Panel(VStack(10,
            StudioUI.Columns(10,
                (GridSize.Star(1), HStack(8,
                    StudioUI.Badge($"Total: {rows.Count}"),
                    StudioUI.Badge($"Done: {doneCount}", doneCount > 0 ? BadgeTone.Success : BadgeTone.Neutral),
                    StudioUI.Badge($"Pending: {pendingCount}", pendingCount > 0 ? BadgeTone.Warning : BadgeTone.Neutral),
                    errorCount > 0 ? StudioUI.Badge($"Error: {errorCount}", BadgeTone.Danger) : Empty())),
                (GridSize.Auto, StudioUI.Badge($"{percent}% ({done}/{total})", total > 0 && done >= total ? BadgeTone.Success : BadgeTone.Accent))),
            Progress(percent)
        ));

        var voiceResolver = new CharacterVoiceResolverInstance(charProfiles, fallback);
        Element queueBody = rows.Count == 0
            ? StudioUI.EmptyState("No script chunks queued", "Annotate a script in the Script workspace before rendering audio.")
            : StudioUI.VScroll(VStack(8,
                ForEach(rows, r =>
                {
                    var resolved = voiceResolver.Resolve(r.Speaker);
                    var voiceBadge = string.IsNullOrWhiteSpace(resolved.ReferenceWavPath)
                        ? $"Voice: {resolved.Voice}"
                        : $"Voice: {resolved.Voice} ({Path.GetFileName(resolved.ReferenceWavPath)})";

                    var statusTone = r.Status switch
                    {
                        "done" => BadgeTone.Success,
                        "error" => BadgeTone.Danger,
                        "generating" => BadgeTone.Warning,
                        _ => BadgeTone.Neutral,
                    };

                    return StudioUI.ListRow(StudioUI.Columns(12,
                        (GridSize.Px(54), StudioUI.Badge($"#{r.Id}").VAlign(VerticalAlignment.Center)),
                        (GridSize.Star(1), VStack(4,
                            StudioUI.BodyText(EditorViewModel.DisplayLine(r)),
                            StudioUI.MicroText(voiceBadge))),
                        (GridSize.Auto, StudioUI.Badge(EditorViewModel.StatusText(r.Status), statusTone).VAlign(VerticalAlignment.Center))))
                        .WithKey($"ed-{r.Id}");
                })
            ));

        return StudioUI.ProjectWorkspacePage(
            projectCtx,
            project,
            "Editor",
            "Render pending script chunks and inspect per-chunk synthesis status.",
            actions,
            status,
            StudioUI.Rows(14,
                (GridSize.Auto, progressPanel),
                (GridSize.Star(1), queueBody)),
            scrollableBody: false);
    }
}
