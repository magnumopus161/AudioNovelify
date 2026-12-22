using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace AudioNovelify.PerfBench;

/// <summary>One measured benchmark result.</summary>
public sealed class BenchResult
{
    public required string Category { get; init; }
    public required string Name { get; init; }
    public required string Target { get; init; }
    public required int Iterations { get; init; }
    public required int OpsPerIteration { get; init; }
    public required double TotalMs { get; init; }
    public required double WarmupTotalMs { get; init; }
    public required string? Error { get; init; }
    public required Dictionary<string, double> Extra { get; init; }

    /// <summary>Total ops measured (iterations * opsPerIteration).</summary>
    public long TotalOps => (long)Iterations * OpsPerIteration;

    /// <summary>Milliseconds per single op. For batched ops this is amortized per sub-op.</summary>
    public double MsPerOp => TotalOps == 0 ? double.NaN : TotalMs / TotalOps;

    /// <summary>Milliseconds for one full iteration (one batch).</summary>
    public double MsPerIteration => Iterations == 0 ? double.NaN : TotalMs / Iterations;
}

/// <summary>
/// Hand-rolled stop-watch harness: 5 warmup iterations + 20 measured iterations
/// (BenchmarkDotNet deliberately avoided: it would trigger a multi-minute restore
/// while 25 sibling threads hammer the same NuGet cache).
/// </summary>
public static class Bench
{
    public const int WarmupIterations = 5;
    public const int MeasuredIterations = 20;

    public static readonly List<BenchResult> Results = new();

    public static async Task RunAsync(
        string category,
        string name,
        string target,
        int iterations,
        int opsPerIteration,
        Func<CancellationToken, Task>? action = null,
        Action? syncAction = null,
        Action<Dictionary<string, double>>? extras = null)
    {
        // Every benchmark supplies exactly one of action / syncAction; sync ones get
        // wrapped so timing and error handling stay identical for both.
        Task Work() => syncAction is not null
            ? Task.Run(syncAction)
            : action!(CancellationToken.None);

        Dictionary<string, double> extra = new();
        double warmupMs = 0;
        var sw = new Stopwatch();

        try
        {
            for (var w = 0; w < WarmupIterations; w++)
            {
                var wsw = Stopwatch.StartNew();
                await Work().ConfigureAwait(false);
                wsw.Stop();
                warmupMs += wsw.Elapsed.TotalMilliseconds;
            }

            sw.Start();
            for (var i = 0; i < iterations; i++)
                await Work().ConfigureAwait(false);
            sw.Stop();

            extras?.Invoke(extra);
            Results.Add(new BenchResult
            {
                Category = category,
                Name = name,
                Target = target,
                Iterations = iterations,
                OpsPerIteration = opsPerIteration,
                TotalMs = sw.Elapsed.TotalMilliseconds,
                WarmupTotalMs = warmupMs,
                Error = null,
                Extra = extra,
            });
            Console.WriteLine(
                $"[ok]   {category}/{name}: {TotalMsString(sw.Elapsed.TotalMilliseconds)} " +
                $"({iterations} iters x {opsPerIteration} ops)");
        }
        catch (Exception ex)
        {
            Results.Add(new BenchResult
            {
                Category = category,
                Name = name,
                Target = target,
                Iterations = iterations,
                OpsPerIteration = opsPerIteration,
                TotalMs = sw.Elapsed.TotalMilliseconds,
                WarmupTotalMs = warmupMs,
                Error = $"{ex.GetType().Name}: {ex.Message}",
                Extra = extra,
            });
            Console.WriteLine($"[FAIL] {category}/{name}: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string TotalMsString(double ms) => ms.ToString("F1", CultureInfo.InvariantCulture) + " ms";

    // ---- Output ----

    public static void WriteOutputs(string resultsDir)
    {
        Directory.CreateDirectory(resultsDir);
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

        // JSON
        var jsonPath = Path.Combine(resultsDir, $"perf-{stamp}.json");
        var jsonOptions = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(new
        {
            generatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            machine = Environment.MachineName,
            os = RuntimeInformation.OSDescription,
            dotnet = RuntimeInformation.FrameworkDescription,
            processorCount = Environment.ProcessorCount,
            warmupIterations = WarmupIterations,
            measuredIterations = MeasuredIterations,
            results = Results,
        }, jsonOptions));

        // Markdown
        var mdPath = Path.Combine(resultsDir, $"perf-{stamp}.md");
        var sb = new StringBuilder();
        sb.AppendLine("# AudioNovelify PerfBench results");
        sb.AppendLine();
        sb.AppendLine($"Generated: {DateTime.UtcNow:O} | {Environment.MachineName} | " +
                      $"{RuntimeInformation.FrameworkDescription} | {Environment.ProcessorCount} cores");
        sb.AppendLine($"Harness: {WarmupIterations} warmup + {MeasuredIterations} measured iterations.");
        sb.AppendLine();
        sb.AppendLine("| Category | Benchmark | Target | Ops/iter | Iters | Total (ms) | ms/op | Extra |");
        sb.AppendLine("|---|---|---|---:|---:|---:|---:|---|");
        foreach (var r in Results)
        {
            var msOp = r.Error is null ? r.MsPerOp.ToString("F6", CultureInfo.InvariantCulture) : "—";
            var total = r.Error is null ? r.TotalMs.ToString("F1", CultureInfo.InvariantCulture) : "—";
            var extraStr = r.Extra.Count == 0
                ? ""
                : string.Join("; ", r.Extra.Select(kv => $"{kv.Key}={kv.Value:F1}"));
            if (r.Error is not null)
                extraStr = (extraStr.Length > 0 ? extraStr + "; " : "") + "ERROR: " + r.Error;
            sb.AppendLine($"| {r.Category} | {r.Name} | {r.Target} | {r.OpsPerIteration} | {r.Iterations} | {total} | {msOp} | {extraStr} |");
        }

        File.WriteAllText(mdPath, sb.ToString());
        Console.WriteLine();
        Console.WriteLine($"Wrote {jsonPath}");
        Console.WriteLine($"Wrote {mdPath}");
    }
}