using AudioNovelify.Core;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

public sealed class ResultComponent : Component
{
    private static async Task<List<(ScriptRow Row, string Wav)>> LoadOrderedWavsAsync(
        AudioNovelify.Uno.Services.AppServices services,
        int projectId)
    {
        var wavDir = services.ProjectWavDir(projectId);
        var rows = await services.Projects.GetScriptRowsAsync(projectId);
        return rows
            .Select(r => (Row: r, Wav: Path.Combine(wavDir, $"chunk_{r.Id:D4}.wav")))
            .Where(p => File.Exists(p.Wav))
            .ToList();
    }

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var projectCtx = UseContext(AppContexts.Project);
        if (projectCtx.ActiveProject is not { } project)
            return ReactorHelpers.NoProjectSelected("Result", projectCtx.NavigateTo, projectCtx.OpenCreateProject);

        var (renderedCount, setRenderedCount) = UseState(0);
        var (status, setStatus) = UseState("");
        var (isBusy, setIsBusy) = UseState(false);

        UseEffect(() =>
        {
            var disposed = false;
            async Task LoadCountAsync()
            {
                try
                {
                    var pairs = await LoadOrderedWavsAsync(services, project.Id);
                    if (!disposed)
                        setRenderedCount(pairs.Count);
                }
                catch (Exception ex)
                {
                    if (!disposed)
                        setStatus($"Failed to load rendered audio count: {ex.Message}");
                }
            }
            _ = LoadCountAsync();
            return () => disposed = true;
        }, [project.Id]);

        Task RefreshAsync() =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Refreshing...", async () =>
            {
                var pairs = await LoadOrderedWavsAsync(services, project.Id);
                setRenderedCount(pairs.Count);
                setStatus($"Refreshed: {pairs.Count} chunk(s) rendered.");
            }, "Refresh failed");

        var safeName = StoragePaths.SanitizeFileName(project.Name, $"project_{project.Id}");
        var exportsDir = services.ProjectExportsDir(project.Id);

        Task MergeAsync() =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Merging audio...", async () =>
            {
                var pairs = await LoadOrderedWavsAsync(services, project.Id);
                setRenderedCount(pairs.Count);
                if (pairs.Count == 0)
                {
                    setStatus("No rendered audio yet.");
                    return;
                }

                services.EnsureProjectDirs(project.Id);
                var chunks = pairs.Select(p => new ScriptChunk(
                    p.Row.Id, p.Row.Speaker, p.Row.Text, p.Row.Emotion,
                    p.Row.Intensity, p.Row.Instruct, p.Row.Status, p.Row.PauseAfterMs)).ToList();
                var outPath = Path.Combine(exportsDir, $"{safeName}.wav");
                await Task.Run(() => AudioMerger.CombineWithPauses(
                    pairs.Select(p => p.Wav).ToList(), chunks, outPath));
                setStatus($"Merged to {outPath}.");
            }, "Merge failed");

        Task ExportM4bAsync() =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Exporting M4B...", async () =>
            {
                var pairs = await LoadOrderedWavsAsync(services, project.Id);
                setRenderedCount(pairs.Count);
                if (pairs.Count == 0)
                {
                    setStatus("No rendered audio yet.");
                    return;
                }

                var mergedWav = Path.Combine(exportsDir, $"{safeName}.wav");
                if (!File.Exists(mergedWav))
                {
                    setStatus("Run Merge All first.");
                    return;
                }

                services.EnsureProjectDirs(project.Id);
                var chapters = pairs.Select(p => ($"Chunk {p.Row.Id}", TimeSpan.Zero)).ToList();
                var outPath = Path.Combine(exportsDir, $"{safeName}.m4b");
                await AudiobookExporter.ToM4bAsync(mergedWav, chapters, outPath);
                setStatus($"Exported {outPath}.");
            }, "M4B failed (is ffmpeg on PATH?)");

        Task ExportAudacityAsync() =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Exporting Audacity package...", async () =>
            {
                var pairs = await LoadOrderedWavsAsync(services, project.Id);
                setRenderedCount(pairs.Count);
                if (pairs.Count == 0)
                {
                    setStatus("No rendered audio yet.");
                    return;
                }

                services.EnsureProjectDirs(project.Id);
                var map = pairs.GroupBy(p => p.Row.Speaker)
                    .ToDictionary(g => StoragePaths.SanitizeFileName(g.Key, "speaker"), g => g.First().Wav);
                var labels = pairs.Select(p => (p.Row.Speaker, 0, p.Row.Text)).ToList();
                var outPath = Path.Combine(exportsDir, $"{safeName}_audacity.zip");
                await Task.Run(() => AudiobookExporter.WriteAudacityPackage(map, labels, outPath));
                setStatus($"Exported {outPath}.");
            }, "Audacity export failed");

        var actions = HStack(8,
            isBusy ? ProgressIndeterminate().Width(100) : Empty(),
            Button("Refresh", () => _ = RefreshAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Merge All", () => _ = MergeAsync()).PrimaryButton().IsEnabled(!isBusy));

        var summaryPanel = StudioUI.Panel(StudioUI.Columns(12,
            (GridSize.Star(1), VStack(4,
                StudioUI.SectionTitle("Rendered Output Summary"),
                StudioUI.MicroText($"Exports directory: {exportsDir}"))),
            (GridSize.Auto, StudioUI.Badge($"{renderedCount} chunks ready", renderedCount > 0 ? BadgeTone.Success : BadgeTone.Neutral))));

        Element ExportCard(string title, string stepLabel, BadgeTone badgeTone, string description, Element actionBtn) =>
            StudioUI.Panel(StudioUI.Rows(10,
                (GridSize.Auto, StudioUI.Columns(8,
                    (GridSize.Star(1), StudioUI.CardTitle(title)),
                    (GridSize.Auto, StudioUI.Badge(stepLabel, badgeTone)))),
                (GridSize.Star(1), StudioUI.MutedText(description)),
                (GridSize.Auto, actionBtn)));

        var pipelineCards = StudioUI.Columns(14,
            (GridSize.Star(1), ExportCard(
                "Master WAV",
                "Step 1",
                BadgeTone.Accent,
                "Concatenate all rendered chunks with chapter pause timings into a single lossless master track.",
                Button("Merge All", () => _ = MergeAsync()).PrimaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy))),
            (GridSize.Star(1), ExportCard(
                "Audiobook M4B",
                "Step 2",
                BadgeTone.Neutral,
                "Package the merged WAV into a chaptered AAC M4B audiobook file via ffmpeg.",
                Button("Export M4B", () => _ = ExportM4bAsync()).SecondaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy))),
            (GridSize.Star(1), ExportCard(
                "Audacity Bundle",
                "Step 2",
                BadgeTone.Neutral,
                "Bundle per-speaker WAV stems with label tracks and a project.lof archive for editing.",
                Button("Export Audacity", () => _ = ExportAudacityAsync()).SecondaryButton().HAlign(HorizontalAlignment.Stretch).IsEnabled(!isBusy))));

        return StudioUI.ProjectWorkspacePage(
            projectCtx,
            project,
            "Result",
            "Merge rendered chunks into WAV, package M4B chapters, or export an Audacity bundle.",
            actions,
            status,
            VStack(16, summaryPanel, pipelineCards),
            maxWidth: 1000);
    }
}
