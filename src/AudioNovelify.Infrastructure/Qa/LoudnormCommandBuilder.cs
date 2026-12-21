using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AudioNovelify.Core;
// Core's static filter-string builder shares our class name; alias it.
using CoreLoudnessNormalizer = AudioNovelify.Core.LoudnessNormalizer;

namespace AudioNovelify.Infrastructure.Qa;

/// <summary>Result of parsing ffmpeg's loudnorm measure pass (print_format=json).</summary>
public sealed record LoudnormMeasureResult(
    double InputI,
    double InputTp,
    double InputLra,
    string RawJson);

/// <summary>
/// Pure argv/parse math for the ffmpeg two-pass loudnorm flow (roadmap M1,
/// qa-accessibility #2). No process launching: <c>BuildProcessStartInfo</c> hands
/// argv back ready to run. The measurement target/profile comes from
/// <see cref="LoudnessTarget"/>; pass-2 args come from
/// <see cref="AudioNovelify.Core.LoudnessNormalizer.BuildFilterString"/> (Core).
/// </summary>
public static class LoudnormCommandBuilder
{
    /// <summary>Parses the JSON block ffmpeg loudnorm prints to stderr in the measure pass.</summary>
    /// <exception cref="InvalidDataException">Output contains no parseable loudnorm JSON.</exception>
    public static LoudnormMeasureResult ParseMeasurement(string ffmpegStderr)
    {
        ArgumentNullException.ThrowIfNull(ffmpegStderr);

        // loudnorm prints a {...} JSON block among log lines; take the last balanced block.
        var start = ffmpegStderr.LastIndexOf("{", StringComparison.Ordinal);
        var end = ffmpegStderr.LastIndexOf("}", StringComparison.Ordinal);
        if (start < 0 || end <= start)
            throw new InvalidDataException("No loudnorm JSON found in ffmpeg output.");

        var json = ffmpegStderr[start..(end + 1)];
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("input_i", out var i) ||
            !root.TryGetProperty("input_tp", out var tp) ||
            !root.TryGetProperty("input_lra", out var lra))
        {
            throw new InvalidDataException("Loudnorm JSON is missing input_i/input_tp/input_lra.");
        }

        // ffmpeg prints loudnorm JSON values as quoted strings ("-23.10");
        // accept strings or numbers.
        return new LoudnormMeasureResult(
            ReadDouble(i),
            ReadDouble(tp),
            ReadDouble(lra),
            json);
    }

    /// <summary>
    /// Pass 1 (measure): decodes the wav with the loudnorm filter in print-only mode.
    /// ffmpeg exits after the input; stderr carries the JSON measurement.
    /// Output goes to null because nothing is written.
    /// </summary>
    public static ProcessStartInfo BuildMeasurePass(
        string ffmpegPath,
        string inputWavPath,
        LoudnessTarget target,
        IFfmpegLocator? locator = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputWavPath);
        ArgumentNullException.ThrowIfNull(target);
        if (!target.IsValid)
            throw new ArgumentException("Invalid loudness target.", nameof(target));

        var ffmpeg = string.IsNullOrWhiteSpace(ffmpegPath)
            ? (locator ?? new PathFfmpegLocator()).FindFfmpeg() ?? "ffmpeg"
            : ffmpegPath;

        var filter =
            $"loudnorm=I={Fmt(target.IntegratedLufs)}:TP={Fmt(target.TruePeakDbtp)}" +
            $":LRA={Fmt(target.LoudnessRangeLu)}:print_format=json";

        var psi = BaseStartInfo(ffmpeg);
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(inputWavPath);
        psi.ArgumentList.Add("-af");
        psi.ArgumentList.Add(filter);
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("null");
        psi.ArgumentList.Add("-");
        return psi;
    }

    /// <summary>
    /// Pass 2 (apply): applies the measured values via
    /// <see cref="AudioNovelify.Core.LoudnessNormalizer.BuildFilterString"/>, writing PCM wav to outputPath.
    /// </summary>
    public static ProcessStartInfo BuildApplyPass(
        string ffmpegPath,
        string inputWavPath,
        string outputPath,
        LoudnessTarget target,
        LoudnessMeasurement measured,
        IFfmpegLocator? locator = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputWavPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(measured);

        var ffmpeg = string.IsNullOrWhiteSpace(ffmpegPath)
            ? (locator ?? new PathFfmpegLocator()).FindFfmpeg() ?? "ffmpeg"
            : ffmpegPath;

        var psi = BaseStartInfo(ffmpeg);
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(inputWavPath);
        psi.ArgumentList.Add("-af");
        psi.ArgumentList.Add(CoreLoudnessNormalizer.BuildFilterString(target, measured));
        psi.ArgumentList.Add(outputPath);
        return psi;
    }

    private static double ReadDouble(JsonElement element) =>
        element.ValueKind == JsonValueKind.String
            ? double.Parse(element.GetString()!, CultureInfo.InvariantCulture)
            : element.GetDouble();

    private static ProcessStartInfo BaseStartInfo(string ffmpeg) => new()
    {
        FileName = ffmpeg,
        RedirectStandardError = true,
        RedirectStandardOutput = true,
        UseShellExecute = false,
        CreateNoWindow = true,
    };

    private static string Fmt(double value) =>
        value.ToString("0.###", CultureInfo.InvariantCulture);
}
