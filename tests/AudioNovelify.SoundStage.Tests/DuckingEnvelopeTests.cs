using AudioNovelify.SoundStage;
using Xunit;

namespace AudioNovelify.SoundStage.Tests;

public class DuckingEnvelopeTests
{
    [Fact]
    public void MergeIntervals_OverlappingSpans_AreMerged()
    {
        var merged = DuckingEnvelope.MergeIntervals(new[]
        {
            (1000, 3000),
            (2000, 4500),
            (6000, 7000),
        });
        Assert.Equal(new[] { (1000, 4500), (6000, 7000) }, merged);
    }

    [Fact]
    public void MergeIntervals_DegenerateSpans_AreDropped()
    {
        var merged = DuckingEnvelope.MergeIntervals(new[]
        {
            (500, 500),   // zero length
            (900, 400),   // inverted
            (100, 200),
        });
        Assert.Equal(new[] { (100, 200) }, merged);
    }

    [Fact]
    public void Compute_NoVoice_HoldsBedLevel()
    {
        var gain = DuckingEnvelope.Compute(4410, 44100, Array.Empty<(int, int)>(), bedLinear: 0.5);
        Assert.All(gain, g => Assert.Equal(0.5f, g, 3));
    }

    [Fact]
    public void Compute_VoiceActive_ConvergesToDuckFloor()
    {
        // 2s voice span starting at 1s; check deep into the span.
        var gain = DuckingEnvelope.Compute(
            44100 * 4, 44100, new[] { (1000, 3000) },
            bedLinear: 0.5, duckFloorLinear: 0.125,
            attackSeconds: 0.15, releaseSeconds: 0.6);

        // Before voice: bed level.
        Assert.Equal(0.5f, gain[0], 2);
        // Deep inside the ducked region: at/below the floor (attack is fast).
        var mid = gain[44100 * 2];
        Assert.InRange(mid, 0.10f, 0.16f);
    }

    [Fact]
    public void Compute_AfterVoice_ReleasesBackTowardsBed()
    {
        var gain = DuckingEnvelope.Compute(
            44100 * 4, 44100, new[] { (0, 1000) },
            bedLinear: 0.5, duckFloorLinear: 0.125,
            attackSeconds: 0.15, releaseSeconds: 0.6);

        // Right after voice stops it is still low; after several time constants
        // of release it approaches the bed level but never exceeds it.
        Assert.True(gain[44100] < 0.3f);
        Assert.True(gain[^1] > 0.45f);
        Assert.All(gain, g => Assert.True(g <= 0.5001f));
    }

    [Fact]
    public void Compute_GainIsMonotonicTowardTarget_DuringAttack()
    {
        var gain = DuckingEnvelope.Compute(
            4410, 44100, new[] { (0, 1000) },
            bedLinear: 0.5, duckFloorLinear: 0.125,
            attackSeconds: 0.15, releaseSeconds: 0.6);
        // While ducking, gain should decrease monotonically toward the floor.
        for (var i = 1; i < 4410; i++)
            Assert.True(gain[i] <= gain[i - 1] + 1e-6f);
    }

    [Fact]
    public void Compute_EmptyBuffer_ReturnsEmpty()
    {
        var gain = DuckingEnvelope.Compute(0, 44100, new[] { (0, 100) });
        Assert.Empty(gain);
    }

    [Fact]
    public void Compute_RejectsNegativeLength()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => DuckingEnvelope.Compute(-1, 44100, Array.Empty<(int, int)>()));
    }

    [Fact]
    public void CrossfadeWeights_AreEqualPower_AndSumToUnit()
    {
        const int n = 5;
        var a = new float[n];
        var b = new float[n];
        for (var t = 0.0; t < 1.0001; t += 0.25)
        {
            // Fresh arrays each step: CrossfadeWeights only writes n entries.
            DuckingEnvelope.CrossfadeWeights(a, b, n, t);
            for (var i = 0; i < a.Length; i++)
            {
                Assert.InRange(a[i], 0f, 1f);
                Assert.InRange(b[i], 0f, 1f);
                Assert.Equal(1.0, a[i] * a[i] + b[i] * b[i], 3); // cos^2 + sin^2 = 1
            }
        }
        DuckingEnvelope.CrossfadeWeights(a, b, a.Length, 0.0);
        Assert.Equal(1f, a[0], 3);
        Assert.Equal(0f, b[0], 3);
        DuckingEnvelope.CrossfadeWeights(a, b, a.Length, 1.0);
        Assert.Equal(0f, a[0], 3);
        Assert.Equal(1f, b[0], 3);
    }
}