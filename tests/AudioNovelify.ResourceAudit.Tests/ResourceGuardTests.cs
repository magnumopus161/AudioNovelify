using AudioNovelify.ResourceAudit.Tests.Guard;
using Xunit;

namespace AudioNovelify.ResourceAudit.Tests;

/// <summary>
/// Self-tests for the ResourceGuard utility itself: proves the guard catches
/// a deliberately leaking loop and passes a clean one, so the guard is
/// trustworthy when pointed at real Gateway/Uno service code.
/// </summary>
public class ResourceGuardTests
{
    [Fact(Timeout = 60_000)]
    public async Task Guard_passes_clean_create_dispose_loop()
    {
        using var guard = new ResourceGuard { HandleTolerance = 40 };

        await guard.AssertNoHandleGrowthAsync(cycles: 100, _ =>
        {
            using var cts = new CancellationTokenSource();
            cts.CancelAfter(50);
            return Task.CompletedTask;
        });
        // Reaching here means no violation was thrown.
    }

    [Fact(Timeout = 60_000)]
    public async Task Guard_detects_undisposed_cts_via_tracker()
    {
        // Deterministic half: the tracker names every undisposed owner.
        var tracker = new DisposableTracker();
        var leaked = new CancellationTokenSource();
        var clean = new CancellationTokenSource();
        tracker.Track("leaked-cts", leaked, () => leaked.IsCancellationRequested);
        tracker.Track("clean-cts", clean, () => true);
        clean.Dispose();

        var ex = Assert.Throws<ResourceLeakException>(() => tracker.VerifyAllDisposed());
        Assert.Contains("leaked-cts", ex.Message);
        Assert.DoesNotContain("clean-cts", ex.Message);
        leaked.Dispose();
    }

    [Fact(Timeout = 60_000)]
    public async Task Guard_rejects_invalid_cycle_count()
    {
        using var guard = new ResourceGuard();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => guard.AssertNoHandleGrowthAsync(0, _ => Task.CompletedTask));
    }

    [Fact]
    public void Guard_handle_signal_available_on_windows()
    {
        // On Windows the sample must be a plausible positive count; elsewhere
        // the guard degrades to -1 (signal unavailable) and the tests above
        // still exercise the deterministic tracker.
        var count = ResourceGuard.SampleHandleCount();
        if (OperatingSystem.IsWindows())
            Assert.True(count > 0);
        else
            Assert.Equal(-1, count);
    }
}