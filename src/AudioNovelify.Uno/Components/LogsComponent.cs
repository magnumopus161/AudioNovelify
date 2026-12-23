using AudioNovelify.LogViewer;
using AudioNovelify.Uno.Services;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using static Microsoft.UI.Reactor.Factories;
using LogLevel = AudioNovelify.LogViewer.LogLevel;

namespace AudioNovelify.Uno.Components;

/// <summary>Searchable view of the app's own log files, newest first.</summary>
public sealed class LogsComponent : Component
{
    private const int PageSize = 200;

    private static readonly string[] LevelChoices = ["All levels", "Warnings and errors", "Errors only"];

    private sealed record View(LogPage Page, LogSummary Summary, string[] Files);

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var (level, setLevel) = UseState(0);
        var (search, setSearch) = UseState("");
        var (file, setFile) = UseState("");
        var (pages, setPages) = UseState(1);
        var (tick, setTick) = UseState(0);
        var (view, setView) = UseState<View?>(null);
        var (status, setStatus) = UseState("");

        UseEffect(() =>
        {
            var disposed = false;
            async Task LoadAsync()
            {
                try
                {
                    var loaded = await Task.Run(async () =>
                    {
                        var viewer = new LogViewerService(services.DataDir);
                        var names = viewer.DiscoverFiles().Select(f => f.FileName).ToArray();
                        var page = await viewer.QueryAsync(
                            minLevel: level == 0 ? null : level == 1 ? LogLevel.Warn : LogLevel.Error,
                            contains: search.Length == 0 ? null : search,
                            files: file.Length == 0 ? null : [file],
                            pageSize: PageSize * pages);
                        // One pass over everything within the byte cap for the summary.
                        var all = await viewer.QueryAsync(pageSize: int.MaxValue);
                        return new View(page, LogDiagnostics.Summarize(all.Entries), names);
                    });
                    if (disposed)
                        return;
                    setView(loaded);
                    setStatus("");
                }
                catch (Exception ex)
                {
                    if (!disposed)
                        setStatus($"Failed to read logs: {ex.Message}");
                }
            }
            _ = LoadAsync();
            return () => disposed = true;
        }, [level, search, file, pages, tick]);

        string[] fileChoices = ["All files", .. view?.Files ?? []];

        var filters = StudioUI.Columns(8,
            (GridSize.Px(200), ComboBox(LevelChoices, level, i => { if (i >= 0) { setLevel(i); setPages(1); } })
                .AutomationName("Log level").AutomationId("logs-level").StudioInput()),
            (GridSize.Px(220), ComboBox(fileChoices, Math.Max(0, Array.IndexOf(fileChoices, file)), i =>
                {
                    if (i >= 0 && i < fileChoices.Length)
                    {
                        setFile(i == 0 ? "" : fileChoices[i]);
                        setPages(1);
                    }
                })
                .AutomationName("Log file").AutomationId("logs-file").StudioInput()),
            (GridSize.Star(1), TextBox(search, q => { setSearch(q); setPages(1); }, placeholderText: "Search messages")
                .AutomationName("Search logs").AutomationId("logs-search").StudioInput()));

        var children = new List<Element> { filters };

        if (view is null)
        {
            children.Add(StudioUI.MutedText(status.Length == 0 ? "Loading..." : "No data."));
        }
        else
        {
            var summary = view.Summary;
            var summaryLines = new List<Element>
            {
                StudioUI.CardTitle($"{summary.ErrorCount} errors · {summary.WarnCount} warnings · {summary.InfoCount} info lines"),
            };
            summaryLines.AddRange(summary.Exceptions.Take(5)
                .Select(e => (Element)StudioUI.MutedText($"{e.ExceptionType}: {e.Count}")));
            if (summary.LastFatal is { } fatal)
                summaryLines.Add(StudioUI.BodyText($"Latest error ({fatal.File}, line {fatal.LineNumber}): {fatal.Message}"));
            children.Add(StudioUI.Panel(VStack(4, summaryLines.ToArray())));

            children.Add(StudioUI.MicroText(
                $"Showing {view.Page.Entries.Count} of {view.Page.TotalMatches} matching lines, newest first."));
            if (view.Page.Entries.Count == 0)
                children.Add(StudioUI.EmptyState("No log lines", "Nothing matches these filters."));
            children.AddRange(view.Page.Entries.Select(e => (Element)StudioUI.ListRow(VStack(2,
                StudioUI.MicroText(
                    $"{e.Level.ToString().ToUpperInvariant()} · {e.Timestamp?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "no time"} · {e.File}:{e.LineNumber}"),
                StudioUI.BodyText(e.Message)))));
            if (view.Page.HasMore)
                children.Add(Button("Load more", () => setPages(pages + 1)).SecondaryButton().AutomationId("logs-load-more"));
        }

        return StudioUI.WorkspacePage(
            "Logs", "Startup and error logs written by this app.",
            Button("Refresh", () => setTick(tick + 1)).SecondaryButton(),
            status,
            VStack(8, children.ToArray()));
    }
}
