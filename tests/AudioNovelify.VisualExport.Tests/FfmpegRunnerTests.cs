using System.Diagnostics;
using AudioNovelify.VisualExport;
using Xunit;

namespace AudioNovelify.VisualExport.Tests;

public class FfmpegRunnerTests
{
    /// <summary>
    /// The runner is process-based; to exercise timeout/cancel/exit-code paths
    /// deterministically we use a tiny cross-platform stand-in: the current dotnet
    /// host running inline commands is awkward, so instead we drive the real
    /// process plumbing with 'cmd /c' on Windows and '/bin/sh' elsewhere.
    /// </summary>
    private static (string exe, Func<string, string[]> wrap) PlatformShell()
    {
        if (OperatingSystem.IsWindows())
            return ("cmd.exe", args => new[] { "/c", args });
        return ("/bin/sh", args => new[] { "-c", args });
    }

    [Fact]
    public async Task Successful_run_returns_output()
    {
        var runner = new FfmpegRunner();
        var (exe, wrap) = PlatformShell();
        var argv = new[] { exe }.Concat(wrap("echo hello")).ToArray();

        var result = await runner.RunAsync(argv, TimeSpan.FromSeconds(15));
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("hello", result.StdOut);
    }

    [Fact]
    public async Task Nonzero_exit_throws_with_stderr_tail()
    {
        var runner = new FfmpegRunner();
        var (exe, wrap) = PlatformShell();
        string failCmd = OperatingSystem.IsWindows()
            ? "echo boom 1>&2 & exit /b 3"
            : "echo boom 1>&2; exit 3";

        var ex = await Assert.ThrowsAsync<FfmpegProcessException>(() =>
            runner.RunAsync(new[] { exe }.Concat(wrap(failCmd)).ToArray(), TimeSpan.FromSeconds(15)));

        Assert.Equal(3, ex.ExitCode);
        Assert.Contains("boom", ex.StderrTail);
        Assert.Contains("exited with code 3", ex.Message);
    }

    [Fact]
    public async Task Timeout_throws_and_kills_process()
    {
        var runner = new FfmpegRunner();
        var (exe, wrap) = PlatformShell();
        string sleepCmd = OperatingSystem.IsWindows()
            ? "ping -n 30 127.0.0.1 >nul"          // ~29s
            : "sleep 30";

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<FfmpegTimeoutException>(() =>
            runner.RunAsync(new[] { exe }.Concat(wrap(sleepCmd)).ToArray(), TimeSpan.FromMilliseconds(500)));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"kill took {sw.Elapsed}, expected < 10s");
        Assert.Contains("timed out", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task External_cancellation_throws_operation_canceled()
    {
        var runner = new FfmpegRunner();
        var (exe, wrap) = PlatformShell();
        string sleepCmd = OperatingSystem.IsWindows() ? "ping -n 30 127.0.0.1 >nul" : "sleep 30";

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunAsync(new[] { exe }.Concat(wrap(sleepCmd)).ToArray(), TimeSpan.FromMinutes(5), cts.Token));
    }

    [Fact]
    public async Task Empty_argv_rejected()
    {
        var runner = new FfmpegRunner();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            runner.RunAsync(Array.Empty<string>(), TimeSpan.FromSeconds(5)));
    }
}