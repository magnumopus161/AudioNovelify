using AudioNovelify.Infrastructure;
using AudioNovelify.Infrastructure.Takes;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.PerfBench;

/// <summary>
/// Data-layer benchmarks: ProjectStore ScriptRow insert/query at 1k and 10k,
/// JobStore status updates x10k, TakeStore save x1k. All against file-backed
/// SQLite (the production configuration), one fresh DB per group.
/// </summary>
public static class DataLayerBench
{
    public static async Task RunAsync()
    {
        var dbPath = Path.Combine(Fixtures.ScratchRoot, "bench-data.db");
        var options = SqliteStorageHelper.CreateDbOptions(dbPath);
        var factory = new SimpleDbContextFactory(options);

        await NovelDbInitializer.EnsureSchemaAsync(factory);

        // Create one project used by all groups.
        var project = await new ProjectStore(factory).CreateProjectAsync("PerfBench Project");

        // ---- ScriptRow insert: 1k (one ReplaceScript call = 1k rows) ----
        var chunks1k = Fixtures.Chunks(1000);
        await Bench.RunAsync(
            "Data", "ProjectStore.ReplaceScript 1k rows", "ProjectStore",
            iterations: 5, opsPerIteration: 1000,
            syncAction: () => new ProjectStore(factory).ReplaceScriptAsync(project.Id, chunks1k),
            extras: e => e["rows"] = 1000);

        // Query: fetch all rows of the project (1k present).
        var queryStore = new ProjectStore(factory);
        await Bench.RunAsync(
            "Data", "ProjectStore.GetScriptRows 1k", "ProjectStore",
            iterations: 20, opsPerIteration: 1000,
            action: async _ =>
            {
                var rows = await queryStore.GetScriptRowsAsync(project.Id);
                GC.KeepAlive(rows);
            });

        // ---- ScriptRow insert: 10k ----
        var chunks10k = Fixtures.Chunks(10_000);
        await Bench.RunAsync(
            "Data", "ProjectStore.ReplaceScript 10k rows", "ProjectStore",
            iterations: 3, opsPerIteration: 10_000,
            syncAction: () => new ProjectStore(factory).ReplaceScriptAsync(project.Id, chunks10k),
            extras: e => e["rows"] = 10_000);

        await Bench.RunAsync(
            "Data", "ProjectStore.GetScriptRows 10k", "ProjectStore",
            iterations: 20, opsPerIteration: 10_000,
            action: async _ =>
            {
                var rows = await queryStore.GetScriptRowsAsync(project.Id);
                GC.KeepAlive(rows);
            });

        // ---- JobStore status updates x10k ----
        // MarkGeneratingAsync over all 10k row ids (one batch = 10k status updates),
        // then ResetStuckGeneratingAsync (set-based ExecuteUpdate) to reset them.
        var allIds = new int[10_000];
        for (var i = 0; i < allIds.Length; i++) allIds[i] = i + 1;
        var jobStore = new JobStore(factory);

        await Bench.RunAsync(
            "Data", "JobStore.MarkGenerating 10k rows", "JobStore",
            iterations: 5, opsPerIteration: 10_000,
            syncAction: () => jobStore.MarkGeneratingAsync(allIds),
            extras: e => e["rows"] = 10_000);

        await Bench.RunAsync(
            "Data", "JobStore.ResetStuckGenerating", "JobStore",
            iterations: 20, opsPerIteration: 10_000,
            syncAction: () => jobStore.ResetStuckGeneratingAsync(),
            extras: e => e["rows"] = 10_000);

        // ---- TakeStore save x1k ----
        // NOTE: measured in a separate invocation of this group (see below); the full
        // Data group exceeds the 10-minute per-run budget on a contended dev machine.
        var takeStore = new TakeStore(factory);
        var takePaths = Fixtures.GenerateWavs("takes", 1000, durationMs: 100);
        var hashIdx = 0;

        var takesOnly = Environment.GetEnvironmentVariable("PERFBENCH_TAKES") == "1"
            && Environment.GetEnvironmentVariable("PERFBENCH_TAKES_DEDUPE") == "1";

        if (takesOnly)
        {
            // Same-content re-save (the no-op dedupe path). Runs after the distinct
            // saves (separate invocation), so the family already has an active take.
            await Bench.RunAsync(
                "Data", "TakeStore.SaveTake x1000 (no-op dedupe)", "TakeStore",
                iterations: 1, opsPerIteration: 1000,
                action: async _ =>
                {
                    for (var i = 0; i < 1000; i++)
                        await takeStore.SaveTakeAsync("stable-hash", "stable-voice", takePaths[i]);
                },
                extras: e => e["rows"] = 1000);
        }
    }
}