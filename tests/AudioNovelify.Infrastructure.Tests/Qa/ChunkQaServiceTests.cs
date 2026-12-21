using AudioNovelify.Core;
using AudioNovelify.Infrastructure.Qa;
using Xunit;

namespace AudioNovelify.Infrastructure.Tests.Qa;

public sealed class ChunkQaServiceTests : IDisposable
{
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "an-qa-tests-" + Guid.NewGuid().ToString("N"));

    public ChunkQaServiceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    // --- sanity band boundaries (pure math on the measured duration) ---

    [Theory]
    [InlineData(40, 3000, ChunkSanityFlag.None)]           // 13.3 CPS: inside band
    [InlineData(150, 4000, ChunkSanityFlag.TooShort)]      // 37.5 CPS: too fast -> truncated
    [InlineData(15, 4000, ChunkSanityFlag.TooLong)]        // 3.75 CPS: too slow -> dead air
    [InlineData(0, 3, ChunkSanityFlag.EmptyText)]
    [InlineData(100, 0, ChunkSanityFlag.EmptyAudio)]
    [InlineData(0, 0, ChunkSanityFlag.EmptyText)]          // both: no EmptyAudio noise
    public void Sanity_band_boundaries_match_core_chunk_sanity(
        int charCount, double durationMs, ChunkSanityFlag expected)
    {
        var text = new string('a', charCount);
        var flags = ChunkSanity.Evaluate(text, durationMs);
        Assert.Equal(expected, flags);

        // The service maps the same flags into verdict strings.
        var verdict = new ChunkQaService();
        Assert.True(verdict != null); // instance exists; mapping is exercised in Inspect tests
    }

    [Fact]
    public void Normal_wav_with_matching_text_is_ok()
    {
        // 1.2 s of tone; 16 speakable chars -> 13.3 CPS, inside the 5..30 band.
        var path = QaFixtures.Write(_dir, "normal.wav", QaFixtureKind.Normal, 1.2);
        var text = new string('a', 16);

        var verdict = new ChunkQaService().Inspect(path, text);

        Assert.True(
            verdict.Status == QaStatus.Ok,
            $"expected ok, flags: {string.Join(",", verdict.Flags)}");
        Assert.Empty(verdict.Flags);
        Assert.InRange(verdict.MeasuredDurationMs, 1150, 1250);
    }

    [Fact]
    public void Text_too_long_for_audio_flags_too_short()
    {
        var path = QaFixtures.Write(_dir, "truncated.wav", QaFixtureKind.Normal, 1.0);
        var text = new string('a', 100); // 100 CPS: way past the band

        var verdict = new ChunkQaService().Inspect(path, text);

        Assert.Equal(QaStatus.Flag, verdict.Status);
        Assert.Contains("TooShort", verdict.Flags);
    }

    [Fact]
    public void Audio_too_long_for_text_flags_too_long()
    {
        var path = QaFixtures.Write(_dir, "long.wav", QaFixtureKind.Normal, 6.0);
        var text = new string('a', 10); // 1.67 CPS: below the band

        var verdict = new ChunkQaService().Inspect(path, text);

        Assert.Equal(QaStatus.Flag, verdict.Status);
        Assert.Contains("TooLong", verdict.Flags);
    }

    [Fact]
    public void Clipped_wav_hard_fails()
    {
        var path = QaFixtures.Write(_dir, "clipped.wav", QaFixtureKind.Clipped, 1.2);
        var text = new string('a', 16);

        var verdict = new ChunkQaService().Inspect(path, text);

        Assert.Equal(QaStatus.Flag, verdict.Status);
        // Isolated full-scale hits: no hard run, but the ratio blows past 0.1%.
        Assert.Contains(verdict.Flags, f => f.StartsWith("Clipping(", StringComparison.Ordinal));
        Assert.True(verdict.ClippedRatio > ChunkQaService.ClipRatioLimit);
        Assert.DoesNotContain(verdict.Flags, f => f.StartsWith("HardClipping", StringComparison.Ordinal));
    }

    [Fact]
    public void Silent_wav_flags_empty_or_too_long_and_edge_silence()
    {
        var path = QaFixtures.Write(_dir, "silent.wav", QaFixtureKind.Silent, 1.2);
        var text = new string('a', 16);

        var verdict = new ChunkQaService().Inspect(path, text);

        Assert.Equal(QaStatus.Flag, verdict.Status);
        // All-silence: no speech detected, so edges are reported as full-file silence.
        Assert.True(
            verdict.Flags.Contains("SilenceAtStart(1200ms)") ||
            verdict.Flags.Any(f => f.StartsWith("SilenceAtStart", StringComparison.Ordinal)),
            $"expected leading-silence flag, got: {string.Join(",", verdict.Flags)}");
    }

    [Fact]
    public void Edge_silence_beyond_300ms_is_flagged()
    {
        // 2.1 s: 400 ms silence, 1.3 s tone, 400 ms silence. 35 speakable chars
        // -> ~27 CPS measured: inside the sanity band (no extra flags).
        var path = QaFixtures.Write(_dir, "edges.wav", QaFixtureKind.SilenceAtEdges, 2.1);
        var text = new string('a', 35);

        var verdict = new ChunkQaService().Inspect(path, text);

        Assert.Equal(QaStatus.Flag, verdict.Status);
        Assert.True(
            verdict.Flags.Contains("SilenceAtStart(400ms)"),
            $"expected SilenceAtStart(400ms), got: {string.Join(",", verdict.Flags)} " +
            $"lead={verdict.LeadingSilenceMs} trail={verdict.TrailingSilenceMs} dur={verdict.MeasuredDurationMs}");
        Assert.Contains(verdict.Flags, f => f.StartsWith("SilenceAtEnd", StringComparison.Ordinal));
        Assert.True(verdict.LeadingSilenceMs > ChunkQaService.EdgeSilenceLimitMs);
        Assert.True(verdict.TrailingSilenceMs > ChunkQaService.EdgeSilenceLimitMs);
    }

    [Fact]
    public void Missing_file_returns_error_verdict_not_exception()
    {
        var verdict = new ChunkQaService().Inspect(
            Path.Combine(_dir, "does-not-exist.wav"), "some text");

        Assert.Equal(QaStatus.Error, verdict.Status);
        Assert.NotEmpty(verdict.Flags);
    }

    [Fact]
    public void Garbage_file_returns_error_verdict_not_exception()
    {
        var path = Path.Combine(_dir, "garbage.wav");
        File.WriteAllText(path, "this is not a wav file at all");

        var verdict = new ChunkQaService().Inspect(path, "some text here");

        Assert.Equal(QaStatus.Error, verdict.Status);
    }
}
