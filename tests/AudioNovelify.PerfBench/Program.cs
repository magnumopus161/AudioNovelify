using System.Reflection;
using System.Runtime.InteropServices;

namespace AudioNovelify.PerfBench;

/// <summary>
/// AudioNovelify.PerfBench — hand-rolled stop-watch benchmark harness
/// (5 warmup + 20 measured iterations; BenchmarkDotNet skipped to avoid a
/// multi-minute restore against a NuGet cache shared by 25 sibling threads).
///
/// Usage:
///   dotnet run --project tests/AudioNovelify.PerfBench            # all groups
///   dotnet run --project tests/AudioNovelify.PerfBench -- Data    # one group
///
/// Output: results/*.json + results/*.md next to this project, plus findings.md.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var groupFilter = args.Length > 0 ? args[0].ToLowerInvariant() : null;

        var projectDir = FindProjectDir();
        var resultsDir = Path.Combine(projectDir, "results");
        Directory.CreateDirectory(resultsDir);

        Fixtures.InitScratch();
        Console.WriteLine($"AudioNovelify.PerfBench — {RuntimeInformation.FrameworkDescription} on {Environment.MachineName}");
        Console.WriteLine($"Scratch: {Fixtures.ScratchRoot}");
        Console.WriteLine($"Results: {resultsDir}");
        Console.WriteLine();

        var groups = new (string Name, Func<Task> Run)[]
        {
            ("Data", DataLayerBench.RunAsync),
            ("Annotation", AnnotationBench.RunAsync),
            ("Audio", AudioBench.RunAsync),
            ("UiRender", UiRenderBench.RunAsync),
        };

        var failedGroups = new List<string>();
        foreach (var (name, run) in groups)
        {
            if (groupFilter is not null && !name.ToLowerInvariant().Contains(groupFilter))
                continue;

            Console.WriteLine($"=== {name} ===");
            try
            {
                await run();
            }
            catch (Exception ex)
            {
                failedGroups.Add(name);
                Console.WriteLine($"[GROUP FAIL] {name}: {ex.GetType().Name}: {ex.Message}");
            }
            Console.WriteLine();
        }

        if (Bench.Results.Count == 0)
        {
            Console.WriteLine("No results produced.");
            return 1;
        }

        Bench.WriteOutputs(resultsDir);

        Fixtures.CleanupScratch();

        var failures = Bench.Results.Count(r => r.Error is not null);
        Console.WriteLine();
        Console.WriteLine($"Done. {Bench.Results.Count} benchmarks, {failures} failed." +
                          (failedGroups.Count > 0 ? $" Failed groups: {string.Join(", ", failedGroups)}" : ""));
        return failures > 0 || failedGroups.Count > 0 ? 2 : 0;
    }

    /// <summary>Locates the PerfBench project directory from the assembly location or CWD.</summary>
    private static string FindProjectDir()
    {
        // When run via `dotnet run`, CWD is the project dir by default.
        var cwd = Directory.GetCurrentDirectory();
        if (File.Exists(Path.Combine(cwd, "AudioNovelify.PerfBench.csproj")))
            return cwd;

        // Walk up from the assembly location.
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir is not null; i++)
        {
            if (File.Exists(Path.Combine(dir, "AudioNovelify.PerfBench.csproj")))
                return dir;
            dir = Path.GetDirectoryName(dir);
        }

        return cwd;
    }
}