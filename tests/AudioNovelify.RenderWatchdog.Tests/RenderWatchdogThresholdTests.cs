using AudioNovelify.Infrastructure;
using AudioNovelify.RenderWatchdog;
using Xunit;

namespace AudioNovelify.RenderWatchdog.Tests;

public sealed class RenderWatchdogThresholdTests
{
    [Fact]
    public void Compute_is_ten_times_the_expected_duration_for_mid_sized_chunks()
    {
        // 600 chars / 12 chars-per-sec = 50 s expected; 10x = 500 s.
        var threshold = RenderWatchdogThreshold.Compute(600);
        Assert.Equal(TimeSpan.FromSeconds(500), threshold);
    }

    [Fact]
    public void Compute_floors_tiny_chunks_at_the_minimum()
    {
        // 12 chars = 1 s expected; 10x = 10 s, below the 2-minute floor.
        var threshold = RenderWatchdogThreshold.Compute(12);
        Assert.Equal(RenderWatchdogThreshold.Minimum, threshold);
        Assert.Equal(TimeSpan.FromMinutes(2), threshold);
    }

    [Fact]
    public void Compute_caps_absurd_chunks_at_the_maximum()
    {
        // 10,000,000 chars = ~9.6 days expected; 10x is far beyond the 6-hour cap.
        var threshold = RenderWatchdogThreshold.Compute(10_000_000);
        Assert.Equal(RenderWatchdogThreshold.Maximum, threshold);
        Assert.Equal(TimeSpan.FromHours(6), threshold);
    }

    [Fact]
    public void Compute_falls_back_to_the_M0_stale_age_when_no_estimate_exists()
    {
        Assert.Equal(JobStore.StaleGeneratingAge, RenderWatchdogThreshold.Compute(0));
        Assert.Equal(JobStore.StaleGeneratingAge, RenderWatchdogThreshold.Compute(-5));
    }

    [Fact]
    public void Compute_sits_exactly_at_the_boundaries_of_the_clamp()
    {
        // Minimum boundary: any expected duration whose 10x lands below the
        // 2-minute floor clamps UP to the floor. Verified empirically: 8639
        // chars -> 10x = 1:59:59.17 -> clamps to exactly 2:00:00; 8640 chars ->
        // 10x = 2:00:00.00 exactly, also the floor. (An earlier draft of this
        // test wrongly asserted the unclamped value; the clamp is the contract.)
        var justBelow = RenderWatchdogThreshold.Compute(8639);
        Assert.Equal(RenderWatchdogThreshold.Minimum, justBelow);

        // 8640 chars -> expected 720.0 s -> 10x = 7200 s, exactly at the
        // 2-minute floor (ceiling rounding keeps it there, never a tick under).
        var above = RenderWatchdogThreshold.Compute(8640);
        Assert.Equal(RenderWatchdogThreshold.Minimum, above);

        // Maximum boundary: 10x expected == 6 hours exactly -> expected 36 min -> 25920 chars.
        var atCap = RenderWatchdogThreshold.Compute(25920);
        Assert.Equal(TimeSpan.FromHours(6), atCap);
        var beyondCap = RenderWatchdogThreshold.Compute(25921);
        Assert.Equal(TimeSpan.FromHours(6), beyondCap);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100)]
    [InlineData(1200)]
    [InlineData(50000)]
    public void Compute_is_monotonic_non_decreasing(int length)
    {
        var current = RenderWatchdogThreshold.Compute(length);
        var longer = RenderWatchdogThreshold.Compute(length + 1);
        Assert.True(longer >= current);
        Assert.All(
            new[] { current, longer },
            t =>
            {
                Assert.True(t >= RenderWatchdogThreshold.Minimum);
                Assert.True(t <= RenderWatchdogThreshold.Maximum);
            });
    }

    [Fact]
    public void ExpectedDuration_is_null_for_non_positive_text_and_positive_otherwise()
    {
        Assert.Null(RenderWatchdogThreshold.ExpectedDuration(0));
        Assert.Null(RenderWatchdogThreshold.ExpectedDuration(-1));
        Assert.Equal(TimeSpan.FromSeconds(10), RenderWatchdogThreshold.ExpectedDuration(120));
    }
}