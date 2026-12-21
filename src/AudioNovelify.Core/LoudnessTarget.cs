using System.Globalization;

namespace AudioNovelify.Core;

/// <summary>
/// One ITU-R BS.1770 loudness target: integrated loudness (LUFS),
/// true-peak ceiling (dBTP) and loudness range (LU).
/// Two named profiles ship (roadmap cross-cutting decision 2): audiobook and podcast.
/// </summary>
public sealed record LoudnessTarget(double IntegratedLufs, double TruePeakDbtp, double LoudnessRangeLu)
{
    public static readonly LoudnessTarget Audiobook = new(-18.0, -2.0, 10.0);
    public static readonly LoudnessTarget Podcast = new(-16.0, -1.5, 11.0);

    /// <summary>
    /// Validates the target itself. Returns false for non-finite values or
    /// nonsense ranges (e.g. TP above 0, LRA negative, I not negative).
    /// </summary>
    public bool IsValid =>
        double.IsFinite(IntegratedLufs)
        && double.IsFinite(TruePeakDbtp)
        && double.IsFinite(LoudnessRangeLu)
        && TruePeakDbtp <= 0.0
        && LoudnessRangeLu >= 0.0
        && IntegratedLufs < 0.0;
}

/// <summary>Measured loudness of one audio asset (produced by the measuring layer; Core only validates).</summary>
/// <param name="InputI">Measured integrated loudness, LUFS.</param>
/// <param name="InputTp">Measured true peak, dBTP.</param>
/// <param name="InputLra">Measured loudness range, LU.</param>
public sealed record LoudnessMeasurement(double InputI, double InputTp, double InputLra)
{
    public bool IsValid =>
        double.IsFinite(InputI)
        && double.IsFinite(InputTp)
        && double.IsFinite(InputLra)
        && InputTp <= 0.0;
}

/// <summary>
/// Builds ffmpeg <c>loudnorm</c> filter arguments for a measured asset against a
/// target, following the ffmpeg two-pass loudnorm convention: the measured values
/// are fed back on the second pass so normalization is linear-safe.
/// Pure string math; no ffmpeg or audio IO here (measuring lives in Infrastructure).
/// </summary>
public static class LoudnessNormalizer
{
    /// <summary>
    /// Produces the loudnorm filter-args dictionary:
    /// I / TP / LRA (target), measured_i / measured_tp / measured_lra
    /// (measured) and linear=true. Values are invariant-culture strings.
    /// </summary>
    public static IReadOnlyDictionary<string, string> BuildFilterArgs(
        LoudnessTarget target,
        LoudnessMeasurement measured)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(measured);

        if (!target.IsValid)
            throw new ArgumentException("Invalid loudness target.", nameof(target));
        if (!measured.IsValid)
            throw new ArgumentException("Invalid loudness measurement.", nameof(measured));

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["I"] = Fmt(target.IntegratedLufs),
            ["TP"] = Fmt(target.TruePeakDbtp),
            ["LRA"] = Fmt(target.LoudnessRangeLu),
            ["measured_I"] = Fmt(measured.InputI),
            ["measured_TP"] = Fmt(measured.InputTp),
            ["measured_LRA"] = Fmt(measured.InputLra),
            ["linear"] = "true",
        };
    }

    /// <summary>
    /// Renders the full ffmpeg filter string, e.g.
    /// <c>loudnorm=I=-18:TP=-2:LRA=10:measured_I=-23.1:measured_TP=-5.9:measured_LRA=8.4:linear=true</c>.
    /// </summary>
    public static string BuildFilterString(LoudnessTarget target, LoudnessMeasurement measured)
    {
        var args = BuildFilterArgs(target, measured);
        return "loudnorm=" + string.Join(':', args.Select(kv => $"{kv.Key}={kv.Value}"));
    }

    private static string Fmt(double value) =>
        value.ToString("0.###", CultureInfo.InvariantCulture);
}