using AudioNovelify.Core;
using AudioNovelify.Infrastructure.Qa;
using Xunit;
// Both Core and Infrastructure.Qa define LoudnessNormalizer; alias ours.
using QaLoudnessNormalizer = AudioNovelify.Infrastructure.Qa.LoudnessNormalizer;

namespace AudioNovelify.Infrastructure.Tests.Qa;

public sealed class LoudnessNormalizerTests : IDisposable
{
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "an-loudnorm-tests-" + Guid.NewGuid().ToString("N"));

    public LoudnessNormalizerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    // --- pure argv generation (Core.LoudnessTarget + LoudnormCommandBuilder) ---

    [Fact]
    public void Apply_pass_uses_core_loudness_target_filter_string()
    {
        var measured = new LoudnessMeasurement(-23.1, -5.9, 8.4);
        var psi = LoudnormCommandBuilder.BuildApplyPass(
            "ffmpeg", "in.wav", "out.wav", LoudnessTarget.Audiobook, measured);

        var args = psi.ArgumentList.ToArray();
        Assert.Equal("ffmpeg", psi.FileName);
        Assert.Contains("-af", args);
        var filter = args[Array.IndexOf(args, "-af") + 1];
        Assert.Equal(
            AudioNovelify.Core.LoudnessNormalizer.BuildFilterString(LoudnessTarget.Audiobook, measured),
            filter);
        Assert.Contains("I=-18", filter);
        Assert.Contains("TP=-2", filter);
        Assert.Contains("measured_I=-23.1", filter);
        Assert.Contains("linear=true", filter);
    }

    [Fact]
    public void Measure_pass_prints_json_and_writes_nothing()
    {
        var psi = LoudnormCommandBuilder.BuildMeasurePass(
            "ffmpeg", "in.wav", LoudnessTarget.Audiobook);

        var args = psi.ArgumentList.ToArray();
        var filter = args[Array.IndexOf(args, "-af") + 1];
        Assert.Contains("print_format=json", filter);
        Assert.Contains("I=-18", filter);
        Assert.Equal("-f", args[^3]);
        Assert.Equal("null", args[^2]);
        Assert.Equal("-", args[^1]);
    }

    [Fact]
    public void Measure_pass_rejects_invalid_target()
    {
        Assert.Throws<ArgumentException>(() =>
            LoudnormCommandBuilder.BuildMeasurePass("ffmpeg", "in.wav", new LoudnessTarget(0.0, -2.0, 10.0)));
    }

    [Fact]
    public void Parse_measurement_extracts_input_values()
    {
        const string stderr = """
            [Parsed_loudnorm_0 @ 0000] Input integrated loudness: -23.1 LUFS
            {
                "input_i" : "-23.10",
                "input_tp" : "-5.90",
                "input_lra" : "8.40",
                "input_thresh" : "-33.10",
                "target_offset" : "0.00",
                "output_i" : "0.00"
            }
            """;

        var result = LoudnormCommandBuilder.ParseMeasurement(stderr);

        Assert.Equal(-23.1, result.InputI);
        Assert.Equal(-5.9, result.InputTp);
        Assert.Equal(8.4, result.InputLra);
    }

    [Fact]
    public void Parse_measurement_throws_on_garbage()
    {
        Assert.Throws<InvalidDataException>(() =>
            LoudnormCommandBuilder.ParseMeasurement("no json here, just ffmpeg noise"));
    }

    // --- missing-ffmpeg degradation path ---

    [Fact]
    public async Task Missing_ffmpeg_returns_skipped_verdict_never_crashes()
    {
        var input = QaFixtures.Write(_dir, "input.wav", QaFixtureKind.Normal, 0.5);
        var output = Path.Combine(_dir, "chunk_1.norm.wav");

        var verdict = await new QaLoudnessNormalizer(new MissingFfmpegLocator())
            .NormalizeAsync(input, output);

        Assert.Equal(QaStatus.Skipped, verdict.Status);
        Assert.Contains("SkippedNoFfmpeg", verdict.Flags);
        Assert.False(File.Exists(output));
        Assert.True(File.Exists(input)); // raw take untouched
    }

    [Fact]
    public async Task Missing_input_file_throws_file_not_found()
    {
        var output = Path.Combine(_dir, "chunk_1.norm.wav");

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            new QaLoudnessNormalizer(new FakeFfmpegLocator()).NormalizeAsync(
                Path.Combine(_dir, "nope.wav"), output));
    }

    [Fact]
    public async Task Fake_ffmpeg_that_fails_measure_returns_error_verdict()
    {
        // cmd.exe exits 1 for a nonexistent command under /c; measure pass fails,
        // verdict is Error, and no tmp or output file survives.
        var input = QaFixtures.Write(_dir, "input.wav", QaFixtureKind.Normal, 0.5);
        var output = Path.Combine(_dir, "chunk_1.norm.wav");

        var fake = OperatingSystem.IsWindows()
            ? new FakeFfmpegLocator(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"))
            : new FakeFfmpegLocator("/nonexistent/ffmpeg");

        var verdict = await new QaLoudnessNormalizer(fake).NormalizeAsync(input, output);

        Assert.Equal(QaStatus.Error, verdict.Status);
        Assert.False(File.Exists(output));
        Assert.False(File.Exists(output + ".tmp"));
    }

    [Fact]
    public void Locator_fakes_report_presence_correctly()
    {
        Assert.Equal("ffmpeg", new FakeFfmpegLocator().FindFfmpeg());
        Assert.Null(new MissingFfmpegLocator().FindFfmpeg());
    }
}
