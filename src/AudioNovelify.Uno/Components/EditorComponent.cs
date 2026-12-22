using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.Infrastructure.Takes;
using AudioNovelify.UI.ViewModels;
using AudioNovelify.Uno.Services;
using Microsoft.EntityFrameworkCore;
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
        // Take history (M1): chunk id -> that row's takes, newest first. Loaded on
        // initial load and refreshed after each render completion; switching the
        // active take updates the marker without any re-render.
        var (takesByChunk, setTakesByChunk) = UseState(new Dictionary<int, IReadOnlyList<TakeRow>>());
        // Chunk ids currently re-rendering (button disabled + "rendering" badge).
        var (rerenderingIds, setRerenderingIds) = UseState(new HashSet<int>());
        // Latest loaded rows/characters, so the takes load can batch instead of the
        // old per-row ResolveKeyAsync (2 DB queries x N rows per reload; with 500
        // chunks that is 1000 queries on EVERY refresh).
        var rowsRef = UseRef(new List<ScriptRow>());
        var charactersRef = UseRef(new List<CharacterRow>());

        // The render options the editor uses for this project; shared by the queue
        // path and the take-key derivation so both compute identical content hashes.
        TtsOptions BuildRenderOptions() => new(
            services.Config.TtsProvider, "cloud", "English",
            string.IsNullOrWhiteSpace(services.Config.Voice) ? "coral" : services.Config.Voice,
            null);

        async Task ReloadAsync(CancellationToken ct = default)
        {
            var loadedRows = await services.Projects.GetScriptRowsAsync(project.Id, ct);
            var loadedChars = await services.Projects.GetCharactersAsync(project.Id, ct);
            rowIdsRef.Current = loadedRows.Select(r => r.Id).ToHashSet();
            rowsRef.Current = loadedRows.ToList();
            charactersRef.Current = loadedChars.ToList();
            setRows(rowsRef.Current);
            setCharacters(charactersRef.Current);
            await LoadTakesAsync(rowsRef.Current, ct);
        }

        // Batched takes load: ONE query for the project's characters (replacing the
        // per-row ResolveKeyAsync character lookup), then the same key derivation
        // ChunkTakeKeys.ForRow uses on the render-completion save path, and one
        // takes query per row. No per-row row/profile queries.
        async Task LoadTakesAsync(List<ScriptRow> targetRows, CancellationToken ct = default)
        {
            try
            {
                var profiles = charactersRef.Current
                    .Select(c => new CharacterVoiceProfile(c.Name, c.Voice, c.AliasOf, c.ReferenceWavPath))
                    .ToList();
                var fallback = string.IsNullOrWhiteSpace(services.Config.Voice) ? "coral" : services.Config.Voice;
                var resolver = new CharacterVoiceResolverInstance(profiles, fallback);
                var options = BuildRenderOptions();

                var map = new Dictionary<int, IReadOnlyList<TakeRow>>();
                foreach (var r in targetRows)
                {
                    var resolved = resolver.Resolve(r.Speaker);
                    var key = ChunkTakeKeys.ForRow(
                        r, options, new CharacterVoiceProfile(resolved.EffectiveSpeaker, resolved.Voice, "", resolved.ReferenceWavPath));
                    var takes = await services.Takes.GetTakesForHashAsync(key.ChunkHash, ct);
                    if (takes.Count > 0)
                        map[r.Id] = takes;
                }

                setTakesByChunk(map);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"Take history load failed: {ex.Message}");
            }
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
                    rowsRef.Current = loadedRows.ToList();
                    charactersRef.Current = loadedChars.ToList();
                    setRows(rowsRef.Current);
                    setCharacters(charactersRef.Current);
                    await LoadTakesAsync(rowsRef.Current);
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
                    rowsRef.Current = loadedRows.ToList();
                    setRows(rowsRef.Current);
                    await LoadTakesAsync(rowsRef.Current);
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

        // Re-render one chunk as a NEW take (M1 atomic fix loop): BatchRenderer with
        // an explicit single-chunk id list. The renderer skips 'done' rows unless
        // forced, so the row is flipped back to 'pending' first; the take store
        // keeps every old take and marks the new one active. Switching the active
        // take later never re-renders anything.
        async Task RerenderTakeAsync(ScriptRow row)
        {
            if (rerenderingIds.Contains(row.Id))
                return;

            setRerenderingIds(new HashSet<int>(rerenderingIds) { row.Id });
            try
            {
                await SetRowStatusAsync(project.Id, row.Id, "pending");
                setTotal(1);
                setDone(0);
                setPercent(0);
                setStatus($"Re-rendering chunk {row.Id} as a new take...");

                services.EnsureProjectDirs(project.Id);
                var profiles = (await services.Projects.GetCharactersAsync(project.Id))
                    .Select(c => new CharacterVoiceProfile(c.Name, c.Voice, c.AliasOf, c.ReferenceWavPath))
                    .ToList();
                services.Queue.Enqueue(new RenderJob(
                    [row.Id],
                    BuildRenderOptions(),
                    ProjectId: project.Id,
                    WavDir: services.ProjectWavDir(project.Id),
                    Characters: profiles));
            }
            catch (Exception ex)
            {
                setStatus($"Re-render failed: {ex.Message}");
            }
            finally
            {
                setRerenderingIds(new HashSet<int>(rerenderingIds).Where(id => id != row.Id).ToHashSet());
            }
        }

        // A/B audition: mark one take active for this row's content-hash family.
        // Pure marker switch in TakeStore - no re-render, no file movement.
        async Task SwitchActiveTakeAsync(int takeId)
        {
            try
            {
                var ok = await services.Takes.SetActiveTakeAsync(takeId);
                setStatus(ok
                    ? $"Active take switched to #{takeId}."
                    : $"Take #{takeId} was not found.");
                await RefreshTakesAsync();
            }
            catch (Exception ex)
            {
                setStatus($"Take switch failed: {ex.Message}");
            }
        }

        async Task RefreshTakesAsync(CancellationToken ct = default)
        {
            try
            {
                var currentRows = await services.Projects.GetScriptRowsAsync(project.Id, ct);
                await LoadTakesAsync(currentRows.ToList(), ct);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning($"Take refresh failed: {ex.Message}");
            }
        }

        // Direct status write for the re-render flip: ProjectStore has no per-row
        // status setter and belongs to another thread's scope.
        async Task SetRowStatusAsync(int projectId, int rowId, string status)
        {
            await SqliteStorageHelper.ExecuteWriteAsync(services.DbFactory, async db =>
            {
                var row = await db.ScriptRows.FirstOrDefaultAsync(r => r.Id == rowId && r.ProjectId == projectId);
                if (row is not null)
                {
                    row.Status = status;
                    await db.SaveChangesAsync();
                }
            });
        }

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
                    BuildRenderOptions(),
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

                    // Take history (M1): this row's takes for the CURRENT content
                    // hash (same key the completion-save path computes). Old takes
                    // are never deleted; the active one carries the marker.
                    takesByChunk.TryGetValue(r.Id, out var rowTakes);
                    Element takeControls = Empty();
                    if (rowTakes is { Count: > 0 })
                    {
                        string[] takeLabels = rowTakes
                            .Select((t, i) => $"Take {i + 1} · #{t.Id} · {t.CreatedAtUtc:MMM d HH:mm} {(t.IsActive ? "(active)" : "")}")
                            .ToArray();
                        var activeIdx = -1;
                        for (var i = 0; i < rowTakes.Count; i++)
                        {
                            if (rowTakes[i].IsActive)
                            {
                                activeIdx = i;
                                break;
                            }
                        }
                        takeControls = VStack(6,
                            HStack(6,
                                StudioUI.Badge($"{rowTakes.Count} takes", BadgeTone.Accent),
                                activeIdx >= 0
                                    ? StudioUI.Badge($"Active: #{rowTakes[activeIdx].Id}", BadgeTone.Success)
                                    : StudioUI.Badge("No active take", BadgeTone.Warning)),
                            ComboBox(takeLabels, Math.Max(activeIdx, 0), idx =>
                            {
                                var picked = rowTakes[idx];
                                if (!picked.IsActive)
                                    _ = SwitchActiveTakeAsync(picked.Id);
                            }).StudioInput(),
                            StudioUI.MicroText(rowTakes[0].WavPath));
                    }

                    var isRerendering = rerenderingIds.Contains(r.Id);

                    return StudioUI.ListRow(VStack(8,
                        StudioUI.Columns(12,
                            (GridSize.Px(54), StudioUI.Badge($"#{r.Id}").VAlign(VerticalAlignment.Center)),
                            (GridSize.Star(1), VStack(4,
                                StudioUI.BodyText(EditorViewModel.DisplayLine(r)),
                                StudioUI.MicroText(voiceBadge))),
                            (GridSize.Auto, StudioUI.Badge(isRerendering ? "Re-rendering" : EditorViewModel.StatusText(r.Status), isRerendering ? BadgeTone.Accent : statusTone).VAlign(VerticalAlignment.Center)),
                            (GridSize.Auto, Button("Re-render", () => _ = RerenderTakeAsync(r))
                                .SecondaryButton()
                                .IsEnabled(!isRerendering)
                                .VAlign(VerticalAlignment.Center)))
                        .WithKey($"ed-{r.Id}"),
                        isRerendering ? Empty() : takeControls));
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
