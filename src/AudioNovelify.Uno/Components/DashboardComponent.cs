using System.Globalization;
using AudioNovelify.CostStudio;
using AudioNovelify.Infrastructure.Takes;
using AudioNovelify.Uno.Services;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

/// <summary>Read-only operations view for the active project.</summary>
public sealed class DashboardComponent : Component
{
    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var projectCtx = UseContext(AppContexts.Project);
        if (projectCtx.ActiveProject is not { } project)
            return ReactorHelpers.NoProjectSelected("Dashboard", projectCtx.NavigateTo, projectCtx.OpenCreateProject);

        var (snapshot, setSnapshot) = UseState<DashboardSnapshot?>(null);
        var (status, setStatus) = UseState("");
        var (tick, setTick) = UseState(0);

        UseEffect(() =>
        {
            var disposed = false;
            async Task LoadAsync()
            {
                try
                {
                    var loaded = await Task.Run(() => BuildAsync(services, project.Id));
                    if (disposed)
                        return;
                    setSnapshot(loaded);
                    setStatus("");
                }
                catch (Exception ex)
                {
                    services.LogError($"Dashboard load failed [project={project.Id}]: {ex}");
                    if (!disposed)
                        setStatus($"Failed to load dashboard: {ex.Message}");
                }
            }
            _ = LoadAsync();
            return () => disposed = true;
        }, [project.Id, tick]);

        var actions = Button("Refresh", () => setTick(tick + 1)).SecondaryButton();

        Element body = snapshot is null
            ? StudioUI.MutedText(status.Length == 0 ? "Loading..." : "No data.")
            : Body(snapshot);

        return StudioUI.ProjectWorkspacePage(
            projectCtx, project, "Dashboard", "Render progress, quality checks, spend and pipeline runs.",
            actions, status, body);
    }

    private static async Task<DashboardSnapshot> BuildAsync(AppServices services, int projectId)
    {
        var service = new BatchDashboardService(
            services.DbFactory,
            services.Projects,
            new TakeStore(services.DbFactory),
            new CostLedger(Path.Combine(services.DataDir, "cost-ledger.jsonl")))
        {
            // The render pipeline writes one app-wide QA report under the data dir.
            ProjectDataDir = _ => services.DataDir,
        };

        var snapshot = await service.BuildAsync(projectId);

        // That report spans every project, so keep only this project's chunks.
        var ids = (await services.Projects.GetScriptRowsAsync(projectId)).Select(r => r.Id).ToHashSet();
        var entries = snapshot.QaEntries.Where(e => ids.Contains(e.ChunkId)).ToList();
        return snapshot with { QaEntries = entries, Qa = DashboardMath.SummarizeQa(entries) };
    }

    private static Element Body(DashboardSnapshot s)
    {
        static string Money(double value) => "$" + value.ToString("0.00", CultureInfo.InvariantCulture);

        static Element Card(string title, params string[] lines) =>
            StudioUI.Panel(VStack(6,
                new Element[] { StudioUI.CardTitle(title) }
                    .Concat(lines.Select(l => (Element)StudioUI.BodyText(l)))
                    .ToArray()));

        var offenders = DashboardMath.WorstQaOffenders(s);
        var offenderRows = offenders.Count == 0
            ? new Element[] { StudioUI.MutedText("No flagged chunks.") }
            : offenders.Select(o => (Element)StudioUI.ListRow(StudioUI.BodyText(
                $"Chunk {o.ChunkId}: {o.Status.ToString().ToUpperInvariant()} - {string.Join(", ", o.Flags)}"))).ToArray();

        var runRows = s.PipelineRuns.Count == 0
            ? new Element[] { StudioUI.MutedText("No pipeline runs yet.") }
            : s.PipelineRuns.Take(20).Select(r => (Element)StudioUI.ListRow(StudioUI.BodyText(
                $"Run {r.RunId}: {r.Status}, stage {r.CurrentStage}, spent {Money(r.CostSpent)}, " +
                $"{r.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}"))).ToArray();

        var children = new List<Element>
        {
            StudioUI.SectionTitle(DashboardMath.Headline(s)).AutomationId("dashboard-headline"),
            StudioUI.Columns(12,
                (GridSize.Star(1), Card("Chunks",
                    $"Done: {s.Chunks.Done} of {s.Chunks.Total} ({DashboardMath.DoneRatio(s):P0})",
                    $"Pending: {s.Chunks.Pending}",
                    $"Generating: {s.Chunks.Generating}",
                    $"Error: {s.Chunks.Error}",
                    $"Other: {s.Chunks.Other}")),
                (GridSize.Star(1), Card("Quality checks",
                    $"OK: {s.Qa.Ok}",
                    $"Flagged: {s.Qa.Flag}",
                    $"Error: {s.Qa.Error}",
                    $"Skipped: {s.Qa.Skipped}")),
                (GridSize.Star(1), Card("Spend and takes",
                    $"Ledger total: {Money(DashboardMath.TotalCost(s))}",
                    $"Pipeline run spend: {Money(DashboardMath.PipelineRunSpend(s))}",
                    $"Takes (all projects): {s.TakeCount}",
                    $"Active takes (all projects): {s.ActiveTakeCount}"))),
            StudioUI.SectionTitle("Worst QA offenders"),
        };
        children.AddRange(offenderRows);
        children.Add(StudioUI.SectionTitle("Pipeline runs"));
        children.AddRange(runRows);
        return VStack(10, children.ToArray());
    }
}
