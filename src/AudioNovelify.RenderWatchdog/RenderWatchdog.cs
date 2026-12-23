using AudioNovelify.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.RenderWatchdog;

/// <summary>
/// Pure watchdog threshold math (no I/O, fully unit-testable).
///
/// A chunk that stays 'generating' is expected to finish around its estimated
/// duration. The timeout threshold is <see cref="Multiplier"/> x the expected
/// duration, with floors and caps so tiny chunks cannot be failed on noise and
/// very large ones still fail in bounded time. Chunks with no usable estimate
/// fall back to <see cref="JobStore.StaleGeneratingAge"/>, matching the M0
/// stuck-row recovery lease.
/// </summary>
public static class RenderWatchdogThreshold
{
    /// <summary>Timeout is this many times the expected duration of the chunk.</summary>
    public const double Multiplier = 10.0;

    /// <summary>Never fail a chunk faster than this, no matter how short the text.</summary>
    public static readonly TimeSpan Minimum = TimeSpan.FromMinutes(2);

    /// <summary>Hard cap so an absurd estimate cannot produce an unbounded timeout.</summary>
    public static readonly TimeSpan Maximum = TimeSpan.FromHours(6);

    /// <summary>
    /// Approximate speech rate used for the expected-duration estimate:
    /// characters of script per second of rendered audio. Deliberately slow so
    /// the estimate over-shoots rather than under-shoots real sidecar renders.
    /// </summary>
    public const double CharsPerSecond = 12.0;

    /// <summary>
    /// Expected duration for a chunk of <paramref name="textLength"/> characters.
    /// Returns null when no positive estimate can be derived.
    /// </summary>
    public static TimeSpan? ExpectedDuration(int textLength)
    {
        if (textLength <= 0)
            return null;
        return TimeSpan.FromSeconds(textLength / CharsPerSecond);
    }

    /// <summary>
    /// The watchdog timeout for a chunk: 10x its expected duration, clamped to
    /// [Minimum, Maximum]; chunks with no derivable estimate get
    /// <see cref="JobStore.StaleGeneratingAge"/>.
    /// </summary>
    public static TimeSpan Compute(int textLength)
    {
        var expected = ExpectedDuration(textLength);
        if (expected is null)
            return JobStore.StaleGeneratingAge;

        // Math.Ceiling so the 10x boundary is exact, not a tick short (a
        // duration within one tick under the 10x mark would otherwise be floored).
        var scaled = TimeSpan.FromTicks((long)Math.Ceiling(expected.Value.Ticks * Multiplier));
        if (scaled < Minimum)
            return Minimum;
        if (scaled > Maximum)
            return Maximum;
        return scaled;
    }
}

/// <summary>One chunk flagged by the watchdog.</summary>
/// <param name="RowId">scripts.Id of the flagged chunk.</param>
/// <param name="Expected">Timeout threshold that was applied.</param>
public sealed record WatchdogFinding(int RowId, TimeSpan Expected);

/// <summary>
/// Render watchdog: sweeps chunks left in 'generating' beyond their watchdog
/// threshold (10x expected duration, measured from the M0 StartedAtUtc lease)
/// and marks them 'error', so stuck chunks stop blocking re-render queues and
/// "Retry Errors" can pick them up. The row's content (including Instruct, which
/// is sent to the TTS provider) is never modified.
///
/// Chunks whose StartedAtUtc is null are left alone: those never entered a
/// render pass and are JobStore.ResetStuckGeneratingAsync territory.
/// </summary>
public sealed class RenderWatchdog
{
    private readonly IDbContextFactory<NovelDbContext> _factory;

    public RenderWatchdog(IDbContextFactory<NovelDbContext> factory) => _factory = factory;

    /// <summary>
    /// Marks every overdue 'generating' chunk as 'error'.
    /// Returns one finding per flagged row. The sweep is a single atomic
    /// conditional UPDATE per threshold bucket, so it cannot race with a worker
    /// that finishes inside its own threshold.
    /// </summary>
    public async Task<IReadOnlyList<WatchdogFinding>> SweepAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;

        // Snapshot the overdue candidates first (id, text length, lease) so the
        // finding list can carry the applied threshold.
        var candidates = await ReadOverdueCandidatesAsync(now, ct);
        if (candidates.Count == 0)
            return Array.Empty<WatchdogFinding>();

        var flagged = new List<WatchdogFinding>(candidates.Count);
        foreach (var group in candidates
                     .GroupBy(c => RenderWatchdogThreshold.Compute(c.TextLength))
                     .OrderBy(g => g.Key))
        {
            var threshold = group.Key;
            var ids = group.Select(c => c.RowId).ToList();
            var cutoff = now - threshold;

            // Conditional UPDATE: only rows still 'generating' with the same
            // (stale) lease are flipped, so a row a worker just re-claimed is
            // never flagged.
            var updated = await SqliteStorageHelper.ExecuteWriteAsync(_factory, async db =>
                await db.ScriptRows
                    .Where(r => ids.Contains(r.Id)
                        && r.Status == "generating"
                        && r.StartedAtUtc != null
                        && r.StartedAtUtc < cutoff)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(r => r.Status, "error")
                        .SetProperty(r => r.StartedAtUtc, (DateTime?)null), ct), ct);

            // Rows that survived the conditional update between snapshot and
            // sweep (already finished or re-claimed) are not findings.
            if (updated > 0)
            {
                foreach (var id in await ReadFlaggedRowsAsync(ids, ct))
                    flagged.Add(new WatchdogFinding(id, threshold));
            }
        }

        return flagged;
    }

    private async Task<List<Candidate>> ReadOverdueCandidatesAsync(DateTime now, CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        // Project length only: the full text is unnecessary and Sqlite's length()
        // is not translatable through a materialized anonymous projection here.
        var rows = await db.ScriptRows.AsNoTracking()
            .Where(r => r.Status == "generating" && r.StartedAtUtc != null)
            .Select(r => new { r.Id, Length = r.Text.Length, r.StartedAtUtc })
            .ToListAsync(ct);

        var candidates = new List<Candidate>();
        foreach (var r in rows)
        {
            var age = now - r.StartedAtUtc!.Value;
            if (age > RenderWatchdogThreshold.Compute(r.Length))
                candidates.Add(new Candidate(r.Id, r.Length));
        }
        return candidates;
    }

    private async Task<List<int>> ReadFlaggedRowsAsync(List<int> ids, CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        return await db.ScriptRows.AsNoTracking()
            .Where(r => ids.Contains(r.Id) && r.Status == "error")
            .Select(r => r.Id)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Startup recovery: puts every 'generating' row back to 'pending'. Only call
    /// before the render loop starts, when no worker can own a row.
    /// </summary>
    public Task<int> ReleaseOrphanedAsync(CancellationToken ct = default) =>
        SqliteStorageHelper.ExecuteWriteAsync(_factory, async db =>
            await db.ScriptRows
                .Where(r => r.Status == "generating")
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, "pending")
                    .SetProperty(r => r.StartedAtUtc, (DateTime?)null), ct), ct);

    private sealed record Candidate(int RowId, int TextLength);
}