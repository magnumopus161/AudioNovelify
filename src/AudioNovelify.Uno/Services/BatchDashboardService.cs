using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AudioNovelify.CostStudio;
using AudioNovelify.Infrastructure;
using AudioNovelify.Infrastructure.Qa;
using AudioNovelify.Infrastructure.Takes;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Uno.Services;

// ============================================================================
// Per-project operations dashboard (new surface, M1-adjacent).
//
// Read-only aggregation over the EXISTING stores:
//   - ProjectStore.GetScriptRowsAsync        -> chunk status counts
//   - QaReportStore.Load                     -> QA verdict summary
//   - TakeStore.ListRecentAsync              -> take counts (Takes is global; the
//                                               dashboard scopes to the newest
//                                               N takes and reports as-is)
//   - CostLedger.ReadAllAsync                -> per-project cost totals
//   - NovelDbContext.PipelineRuns            -> pipeline run history
//
// All dashboard-visible math (counts, percentages, worst offenders, totals,
// combined-report text/JSON) lives in DashboardMath as pure functions over
// DashboardSnapshot, so every number is unit-testable without a database.
// ============================================================================

/// <summary>Chunk render status counts for one project.</summary>
/// <param name="Done">Rows with status "done".</param>
/// <param name="Error">Rows with status "error".</param>
/// <param name="Pending">Rows with status "pending".</param>
/// <param name="Generating">Rows with status "generating".</param>
/// <param name="Other">Rows with any other (unknown/legacy) status value.</param>
public sealed record ChunkStatusCounts(int Done, int Error, int Pending, int Generating, int Other)
{
    /// <summary>Total script rows across every status bucket.</summary>
    public int Total => Done + Error + Pending + Generating + Other;
}

/// <summary>QA verdict summary over one project's persisted QA report.</summary>
/// <param name="Ok">Verdicts with status Ok.</param>
/// <param name="Flag">Verdicts with status Flag.</param>
/// <param name="Error">Verdicts with status Error (unreadable wav).</param>
/// <param name="Skipped">Verdicts with status Skipped (QA could not run).</param>
public sealed record QaSummary(int Ok, int Flag, int Error, int Skipped)
{
    /// <summary>Total persisted QA verdicts.</summary>
    public int Total => Ok + Flag + Error + Skipped;

    /// <summary>Share (0..1) of verdicts that are NOT Ok; 0 when nothing was recorded.</summary>
    public double FlagRate => Total == 0 ? 0.0 : (double)(Flag + Error) / Total;
}

/// <summary>One row of the per-project pipeline run history.</summary>
public sealed record PipelineRunEntry(
    int RunId,
    string Status,
    string CurrentStage,
    double CostSpent,
    DateTime CreatedAtUtc);

/// <summary>The full per-project operations snapshot.</summary>
/// <param name="ProjectId">Project the snapshot describes.</param>
/// <param name="ProjectName">Project display name ("(deleted project)" when absent).</param>
/// <param name="Chunks">Chunk status counts from ProjectStore.</param>
/// <param name="Qa">QA verdict summary from QaReportStore.</param>
/// <param name="QaEntries">The underlying QA verdict entries (for worst-offender math).</param>
/// <param name="TakeCount">Total take rows visible via TakeStore.</param>
/// <param name="ActiveTakeCount">Takes currently marked active.</param>
/// <param name="Cost">Per-project cost totals from the CostStudio ledger (empty when no ledger).</param>
/// <param name="PipelineRuns">Pipeline run history for this project, newest first.</param>
public sealed record DashboardSnapshot(
    int ProjectId,
    string ProjectName,
    ChunkStatusCounts Chunks,
    QaSummary Qa,
    IReadOnlyList<QaReportEntry> QaEntries,
    int TakeCount,
    int ActiveTakeCount,
    CostTotals Cost,
    IReadOnlyList<PipelineRunEntry> PipelineRuns);

/// <summary>
/// Read-only per-project dashboard aggregator. Pure reader over existing stores:
/// it never writes to the database, the QA report or the cost ledger.
/// </summary>
public sealed class BatchDashboardService
{
    private readonly IDbContextFactory<NovelDbContext> _dbFactory;
    private readonly ProjectStore _projects;
    private readonly TakeStore _takes;
    private readonly CostLedger? _ledger;

    /// <summary>
    /// How many recent take rows the snapshot reports (TakeStore has no
    /// per-project query; the dashboard scopes takes to the newest N).
    /// </summary>
    public int TakeScanLimit { get; }

    public BatchDashboardService(
        IDbContextFactory<NovelDbContext> dbFactory,
        ProjectStore projects,
        TakeStore takes,
        CostLedger? ledger = null,
        int takeScanLimit = 10_000)
    {
        _dbFactory = dbFactory ?? throw new ArgumentNullException(nameof(dbFactory));
        _projects = projects ?? throw new ArgumentNullException(nameof(projects));
        _takes = takes ?? throw new ArgumentNullException(nameof(takes));
        _ledger = ledger;
        TakeScanLimit = Math.Max(1, takeScanLimit);
    }

    /// <summary>Builds the snapshot for one project. Never mutates any store.</summary>
    public async Task<DashboardSnapshot> BuildAsync(int projectId, CancellationToken ct = default)
    {
        var project = await _projects.GetProjectAsync(projectId, ct);
        var rows = await _projects.GetScriptRowsAsync(projectId, ct);

        // QA verdicts live under <dataDir>\qa\qa-report.json; the caller wires the
        // project data dir (see integration-notes.md). Absent file => empty report.
        var qaDir = ProjectDataDir(projectId);
        var qaEntries = qaDir is null ? [] : new QaReportStore(qaDir).Load();

        var recentTakes = await _takes.ListRecentAsync(TakeScanLimit, ct);

        CostTotals cost;
        if (_ledger is null)
        {
            cost = new CostTotals(0, 0, new Dictionary<string, double>(), new Dictionary<string, double>(), new Dictionary<string, double>());
        }
        else
        {
            var read = await _ledger.ReadAllAsync(ct);
            cost = CostLedger.AggregateForProject(read.Entries, projectId.ToString(CultureInfo.InvariantCulture));
        }

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var runs = await db.PipelineRuns.AsNoTracking()
            .Where(r => r.ProjectId == projectId)
            .OrderByDescending(r => r.Id)
            .Select(r => new PipelineRunEntry(r.Id, r.Status, r.CurrentStage, r.CostSpent, r.CreatedAtUtc))
            .ToListAsync(ct);

        return new DashboardSnapshot(
            projectId,
            project?.Name ?? "(deleted project)",
            DashboardMath.CountChunkStatuses(rows),
            DashboardMath.SummarizeQa(qaEntries),
            qaEntries,
            recentTakes.Count,
            recentTakes.Count(t => t.IsActive),
            cost,
            runs);
    }

    /// <summary>
    /// Per-project data dir used for QA reports (<c>&lt;dataDir&gt;\projects\project_&lt;id&gt;</c>
    /// pattern). Set by the host when wiring; null disables the QA section.
    /// </summary>
    public Func<int, string?> ProjectDataDir { get; set; } = _ => null;
}

/// <summary>
/// Pure dashboard math: chunk counts, QA summaries, worst offenders, totals and
/// the combined bulk-QA report. No database, no files: every function here is
/// directly unit-testable.
/// </summary>
public static class DashboardMath
{
    /// <summary>Known script-row status values (BatchRenderer writes these).</summary>
    public static ChunkStatusCounts CountChunkStatuses(IEnumerable<ScriptRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var done = 0; var error = 0; var pending = 0; var generating = 0; var other = 0;
        foreach (var row in rows)
        {
            switch (row.Status)
            {
                case "done": done++; break;
                case "error": error++; break;
                case "pending": pending++; break;
                case "generating": generating++; break;
                default: other++; break;
            }
        }
        return new ChunkStatusCounts(done, error, pending, generating, other);
    }

    /// <summary>Summarizes persisted QA verdicts by status.</summary>
    public static QaSummary SummarizeQa(IEnumerable<QaReportEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var ok = 0; var flag = 0; var error = 0; var skipped = 0;
        foreach (var e in entries)
        {
            switch (e.Verdict.Status)
            {
                case QaStatus.Ok: ok++; break;
                case QaStatus.Flag: flag++; break;
                case QaStatus.Error: error++; break;
                case QaStatus.Skipped: skipped++; break;
            }
        }
        return new QaSummary(ok, flag, error, skipped);
    }

    /// <summary>
    /// Worst QA offenders: flagged/errored chunks sorted by flag count (desc),
    /// then by chunk id (asc). Capped at <paramref name="count"/>.
    /// </summary>
    public static IReadOnlyList<QaFlaggedChunk> WorstQaOffenders(
        DashboardSnapshot snapshot,
        int count = 10)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        return snapshot.QaEntries
            .Where(e => e.Verdict.Status is QaStatus.Flag or QaStatus.Error)
            .Select(e => new QaFlaggedChunk(e.ChunkId, e.Verdict.Status, e.Verdict.Flags, e.Verdict.MeasuredDurationMs))
            .OrderByDescending(f => f.ReasonCount)
            .ThenBy(f => f.ChunkId)
            .Take(count)
            .ToList();
    }

    /// <summary>Share (0..1) of the project's chunks with status "done".</summary>
    public static double DoneRatio(DashboardSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.Chunks.Total == 0 ? 0.0 : (double)snapshot.Chunks.Done / snapshot.Chunks.Total;
    }

    /// <summary>Total estimated cost in USD across the project's ledger entries.</summary>
    public static double TotalCost(DashboardSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.Cost.TotalCost;
    }

    /// <summary>Total spend recorded on the project's pipeline runs (USD).</summary>
    public static double PipelineRunSpend(DashboardSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.PipelineRuns.Sum(r => r.CostSpent);
    }

    /// <summary>
    /// Renders a one-line human-readable headline for the dashboard card:
    /// "12/20 done - 3 error - QA 2/8 flagged - $1.24".
    /// </summary>
    public static string Headline(DashboardSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var flagged = snapshot.Qa.Flag + snapshot.Qa.Error;
        var sb = new StringBuilder();
        sb.Append(snapshot.Chunks.Done)
          .Append('/').Append(snapshot.Chunks.Total)
          .Append(" done - ").Append(snapshot.Chunks.Error).Append(" error");
        sb.Append(" - QA ").Append(flagged).Append('/').Append(snapshot.Qa.Total).Append(" flagged");
        sb.Append(" - $").Append(TotalCost(snapshot).ToString("0.00", CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    /// <summary>
    /// Builds the combined bulk-QA report (the JSON written to disk by
    /// BulkQaRunner): one section per chunk with its verdict flags, plus totals.
    /// </summary>
    public static BulkQaReport BuildBulkReport(
        int projectId,
        DateTimeOffset runStartedUtc,
        IReadOnlyList<BulkQaChunkResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        var flagged = results
            .Where(r => r.Verdict.Status is QaStatus.Flag or QaStatus.Error)
            .Select(r => new QaFlaggedChunk(r.ChunkId, r.Verdict.Status, r.Verdict.Flags, r.Verdict.MeasuredDurationMs))
            .OrderByDescending(f => f.ReasonCount)
            .ThenBy(f => f.ChunkId)
            .ToList();

        return new BulkQaReport(
            projectId,
            runStartedUtc,
            results.Count,
            results.Count(r => r.Verdict.Status == QaStatus.Ok),
            results.Count(r => r.Verdict.Status == QaStatus.Flag),
            results.Count(r => r.Verdict.Status == QaStatus.Error),
            results.Count(r => r.Verdict.Status == QaStatus.Skipped),
            flagged,
            results);
    }
}

/// <summary>One flagged chunk with its reasons (dashboard list row).</summary>
/// <param name="ChunkId">Script row id.</param>
/// <param name="Status">QA status (Flag or Error).</param>
/// <param name="Flags">Reason labels from the QA pass.</param>
/// <param name="MeasuredDurationMs">Measured audio duration.</param>
public sealed record QaFlaggedChunk(
    int ChunkId,
    QaStatus Status,
    IReadOnlyList<string> Flags,
    double MeasuredDurationMs)
{
    /// <summary>How many reasons this chunk carries.</summary>
    public int ReasonCount => Flags.Count;
}

/// <summary>One chunk's result in a bulk QA run.</summary>
public sealed record BulkQaChunkResult(
    int ChunkId,
    string WavPath,
    QaVerdict Verdict);

/// <summary>The combined bulk-QA report persisted as JSON.</summary>
public sealed record BulkQaReport(
    int ProjectId,
    DateTimeOffset RunStartedUtc,
    int TotalChunks,
    int OkCount,
    int FlagCount,
    int ErrorCount,
    int SkippedCount,
    IReadOnlyList<QaFlaggedChunk> Flagged,
    IReadOnlyList<BulkQaChunkResult> Results)
{
    /// <summary>
    /// Serializes the report with the same JSON options the rest of the app uses
    /// (camelCase, string enums, indented).
    /// </summary>
    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
}

/// <summary>
/// The single inspection operation the bulk runner needs. <see cref="ChunkQaService"/>
/// satisfies it; tests supply fakes that record overlap.
/// </summary>
public interface IChunkInspector
{
    QaVerdict Inspect(string wavPath, string? text, CancellationToken ct = default);
}

/// <summary>Adapts the production <see cref="ChunkQaService"/> to <see cref="IChunkInspector"/>.</summary>
public sealed class ChunkQaServiceInspector(ChunkQaService? inner = null) : IChunkInspector
{
    private readonly ChunkQaService _inner = inner ?? new ChunkQaService();

    public QaVerdict Inspect(string wavPath, string? text, CancellationToken ct = default) =>
        _inner.Inspect(wavPath, text, ct);
}

/// <summary>
/// Bulk QA runner: QA all rendered wavs of a project in a bounded-parallel loop
/// (default max 4 concurrent), persist a combined report JSON, and return the
/// flagged chunks with reasons.
/// </summary>
/// <remarks>
/// Concurrency contract: never more than <see cref="DefaultMaxConcurrency"/>
/// inspections run simultaneously, regardless of how many wavs are queued. The
/// gate is a semaphore acquired before each inspection and released exactly once
/// after. Inspection is delegated through <see cref="IChunkInspector"/> so tests
/// can probe the actual overlap with a fake.
/// </remarks>
public sealed class BulkQaRunner
{
    /// <summary>Default concurrency cap (bounded-parallel requirement).</summary>
    public const int DefaultMaxConcurrency = 4;

    private readonly IChunkInspector _qa;

    public BulkQaRunner(IChunkInspector? qa = null)
    {
        _qa = qa ?? new ChunkQaServiceInspector();
    }

    /// <summary>
    /// Runs QA over every (chunkId, wavPath) pair. Inspections run at most
    /// <paramref name="maxConcurrency"/> at a time.
    /// </summary>
    public async Task<BulkQaReport> RunAsync(
        int projectId,
        IReadOnlyList<(int ChunkId, string WavPath)> wavs,
        Func<int, string?>? textResolver = null,
        int maxConcurrency = DefaultMaxConcurrency,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(wavs);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrency, 1);

        var gate = new SemaphoreSlim(maxConcurrency);
        var results = new BulkQaChunkResult?[wavs.Count];
        var startedUtc = DateTimeOffset.UtcNow;

        var tasks = new List<Task>(wavs.Count);
        for (var i = 0; i < wavs.Count; i++)
        {
            var (chunkId, wavPath) = wavs[i];
            var index = i;
            await gate.WaitAsync(ct).ConfigureAwait(false);
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    var text = textResolver?.Invoke(chunkId);
                    var verdict = await Task.Run(() => _qa.Inspect(wavPath, text, ct), ct).ConfigureAwait(false);
                    results[index] = new BulkQaChunkResult(chunkId, wavPath, verdict);
                }
                finally
                {
                    gate.Release();
                }
            }, ct));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        return DashboardMath.BuildBulkReport(
            projectId,
            startedUtc,
            results.Where(r => r is not null).Select(r => r!).ToList());
    }

    /// <summary>
    /// Writes the combined report to <c>&lt;outputPath&gt;</c> (atomically: tmp then
    /// move) and returns the parsed report.
    /// </summary>
    public static async Task<BulkQaReport> WriteReportAsync(
        BulkQaReport report,
        string outputPath,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        var tmp = outputPath + ".tmp";
        await File.WriteAllTextAsync(tmp, report.ToJson(), ct).ConfigureAwait(false);
        File.Move(tmp, outputPath, overwrite: true);
        return report;
    }
}