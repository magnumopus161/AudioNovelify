using System.Diagnostics;

namespace AudioNovelify.ResourceAudit.Tests.Guard;

/// <summary>
/// Test utility: asserts that a unit of work does not leak OS handles across
/// N repeated cycles (e.g. N x create-use-dispose of a resource owner).
/// </summary>
/// <remarks>
/// Primary signal: the current process's handle count sampled before and after
/// the cycle loop, compared against a small tolerance (thread-pool, JIT and GC
/// bookkeeping all move the count a little; sustained growth is the leak
/// signal). This is a Windows signal; on other platforms the handle check is
/// skipped.
///
/// Secondary signal (any platform): track every disposable the cycle loop
/// creates with <see cref="DisposableTracker"/> and assert each was actually
/// disposed - the deterministic, GC-independent half of a leak check.
/// </remarks>
public sealed class ResourceGuard : IDisposable
{
    private bool _disposed;

    /// <summary>
    /// Handle-count tolerance above the pre-cycle baseline. Tune up for noisy
    /// hosts; sustained linear growth across cycles is the leak signal.
    /// </summary>
    public int HandleTolerance { get; init; } = 60;

    /// <summary>
    /// Whether the handle-count signal is available on this OS.
    /// </summary>
    public static bool HandlesObservable => OperatingSystem.IsWindows();

    /// <summary>
    /// Samples the process handle count (Windows). Returns -1 when the
    /// signal is unavailable.
    /// </summary>
    public static long SampleHandleCount()
    {
        if (!HandlesObservable)
            return -1;
        try
        {
            using var proc = Process.GetCurrentProcess();
            return proc.HandleCount;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    /// <summary>
    /// Runs one warm-up iteration of <paramref name="body"/>, samples the
    /// handle baseline, then runs <paramref name="cycles"/> more iterations
    /// (each should create and dispose one resource owner), then asserts the
    /// handle count did not grow beyond <see cref="HandleTolerance"/> above
    /// the baseline. Throws <see cref="ResourceLeakException"/> on violation.
    /// </summary>
    public async Task AssertNoHandleGrowthAsync(int cycles, Func<CancellationToken, Task> body)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (cycles < 1)
            throw new ArgumentOutOfRangeException(nameof(cycles));

        // Warm up first: first-cycle JIT/loader overhead must not count as leak.
        using var warmCts = new CancellationTokenSource();
        await body(warmCts.Token);

        var baseline = SampleHandleCount();
        if (baseline < 0)
            return; // platform without the handle signal; nothing to assert.

        using var cts = new CancellationTokenSource();
        for (var i = 0; i < cycles; i++)
        {
            cts.Token.ThrowIfCancellationRequested();
            await body(cts.Token);
        }

        // Let pending finalizers run so leaked finalizable wrappers surface.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var after = SampleHandleCount();
        var growth = after - baseline;
        if (growth > HandleTolerance)
        {
            throw new ResourceLeakException(
                $"Handle count grew by {growth} over {cycles} cycles " +
                $"(baseline {baseline}, after {after}, tolerance {HandleTolerance}).");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
    }
}

/// <summary>Raised when the guarded cycle loop leaks handles beyond tolerance.</summary>
public sealed class ResourceLeakException(string message) : Exception(message);

/// <summary>
/// Deterministic (GC-independent) leak tracker: records each disposable the
/// cycle loop creates together with a probe for its disposed state, then
/// asserts on <see cref="VerifyAllDisposed"/> that every one was disposed.
/// Use when the guarded owner exposes an observable disposed flag (or a probe
/// can be captured, e.g. a closure over an HttpClient send counter).
/// </summary>
public sealed class DisposableTracker
{
    private readonly List<(string Label, Func<bool> IsDisposedProbe)> _tracked = new();

    /// <summary>Records one disposable with an observer for its disposed state.</summary>
    public void Track(string label, IDisposable instance, Func<bool> isDisposedProbe)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(isDisposedProbe);
        _tracked.Add((label, isDisposedProbe));
    }

    /// <summary>
    /// Asserts every tracked instance reports disposed. Throws
    /// <see cref="ResourceLeakException"/> naming each undisposed owner.
    /// </summary>
    public void VerifyAllDisposed()
    {
        var leaked = _tracked.Where(t => !t.IsDisposedProbe()).Select(t => t.Label).ToList();
        if (leaked.Count > 0)
        {
            throw new ResourceLeakException(
                $"Undisposed resources after cycle loop: {string.Join(", ", leaked)}.");
        }
    }
}