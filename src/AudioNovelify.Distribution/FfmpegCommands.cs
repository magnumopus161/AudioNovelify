using System.Globalization;
using AudioNovelify.Core;
// Core's static filter-string builder shares this file's class name; alias it.
using CoreLoudnessNormalizer = AudioNovelify.Core.LoudnessNormalizer;

namespace AudioNovelify.Distribution;

/// <summary>
/// Pure argv builders for the podcast profile's ffmpeg steps (roadmap M3). Element 0 is
/// always the executable; nothing here launches processes (the profile runs them through
/// <see cref="IFfmpegProcessRunner"/>). MP3: 44.1 kHz stereo CBR 160 kbps + ID3v2 tags
/// (podcast directories want constant bitrate, per the distribution brainstorm #2).
/// </summary>
public static class PodcastFfmpegCommands
{
    /// <summary>Default podcast bitrate: 160 kbps CBR (within the brainstorm's 128–192 band).</summary>
    public const int DefaultBitrateKbps = 160;

    /// <summary>
    /// Builds the MP3 encode argv: input wav (already normalized) -> libmp3lame CBR,
    /// 44.1 kHz stereo, with ID3v2 tags Title/Artist/Album/Episode (track number).
    /// </summary>
    public static IReadOnlyList<string> BuildMp3EncodeArgs(
        string ffmpegPath,
        string inputWavPath,
        string outputMp3Path,
        string title,
        string artist,
        string album,
        int episodeNumber,
        int bitrateKbps = DefaultBitrateKbps)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(inputWavPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputMp3Path);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(artist);
        ArgumentException.ThrowIfNullOrWhiteSpace(album);
        if (episodeNumber < 1)
            throw new ArgumentException("Episode number must be >= 1.", nameof(episodeNumber));
        if (bitrateKbps < 32 || bitrateKbps > 320)
            throw new ArgumentOutOfRangeException(nameof(bitrateKbps), "Bitrate must be 32–320 kbps.");

        return new[]
        {
            ffmpegPath,
            "-hide_banner",
            "-nostdin",
            "-y",
            "-i", inputWavPath,
            "-vn",
            "-codec:a", "libmp3lame",
            "-b:a", bitrateKbps.ToString(CultureInfo.InvariantCulture) + "k",
            "-ar", "44100",
            "-ac", "2",
            "-write_id3v1", "0",
            "-metadata", "title=" + title,
            "-metadata", "artist=" + artist,
            "-metadata", "album=" + album,
            "-metadata", "track=" + episodeNumber.ToString(CultureInfo.InvariantCulture) + "/0",
            outputMp3Path,
        };
    }

    /// <summary>
    /// Builds the cover-art argv from a scene image: scaled/padded to a 3000x3000 JPEG.
    /// Solid-color fallback is the else-branch in <see cref="BuildCoverArtArgs"/>.
    /// </summary>
    public static IReadOnlyList<string> BuildCoverArtFromImageArgs(
        string ffmpegPath,
        string sceneImagePath,
        string outputCoverPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sceneImagePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputCoverPath);

        return new[]
        {
            ffmpegPath,
            "-hide_banner",
            "-nostdin",
            "-y",
            "-i", sceneImagePath,
            "-vf", "scale=3000:3000:force_original_aspect_ratio=decrease,pad=3000:3000:(ow-iw)/2:(oh-ih)/2:color=#1a1a2e",
            "-q:v", "2",
            outputCoverPath,
        };
    }

    /// <summary>
    /// Builds the solid-color cover fallback argv: a 3000x3000 dark-slate JPEG generated
    /// with ffmpeg's color+format filters (no input file needed).
    /// </summary>
    public static IReadOnlyList<string> BuildSolidColorCoverArgs(
        string ffmpegPath,
        string outputCoverPath,
        string colorHex = "#1a1a2e",
        int size = 3000)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputCoverPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(colorHex);
        if (!colorHex.StartsWith('#') || colorHex.Length != 7)
            throw new ArgumentException("Color must be a #RRGGBB hex string.", nameof(colorHex));
        if (size < 64 || size > 8192)
            throw new ArgumentOutOfRangeException(nameof(size), "Size must be 64–8192 px.");

        return new[]
        {
            ffmpegPath,
            "-hide_banner",
            "-nostdin",
            "-y",
            "-f", "lavfi",
            "-i", $"color=c={colorHex}:s={size.ToString(CultureInfo.InvariantCulture)}x{size.ToString(CultureInfo.InvariantCulture)}",
            "-frames:v", "1",
            "-q:v", "2",
            outputCoverPath,
        };
    }
}

/// <summary>
/// Mastering pass: two-pass loudnorm to a <see cref="LoudnessTarget"/> (default the Core
/// podcast profile, -16 LUFS) writing a loudness-report.json with the measured values.
/// Argv building reuses the same two-pass convention as
/// <c>AudioNovelify.Infrastructure.Qa.LoudnormCommandBuilder</c> (Core's
/// <see cref="LoudnessNormalizer"/> filter string), but this profile is standalone:
/// it only needs Core, not Infrastructure.
/// </summary>
public static class MasteringProfile
{
    /// <summary>The default mastering target: Core's podcast profile (-16 LUFS / -1.5 dBTP / 11 LU).</summary>
    public static LoudnessTarget DefaultTarget => LoudnessTarget.Podcast;

    /// <summary>Pass 1 (measure): loudnorm print_format=json against the target.</summary>
    public static IReadOnlyList<string> BuildMeasureArgs(
        string ffmpegPath,
        string inputWavPath,
        LoudnessTarget? target = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(inputWavPath);
        var t = target ?? DefaultTarget;
        if (!t.IsValid)
            throw new ArgumentException("Invalid loudness target.", nameof(target));

        var filter =
            $"loudnorm=I={Fmt(t.IntegratedLufs)}:TP={Fmt(t.TruePeakDbtp)}" +
            $":LRA={Fmt(t.LoudnessRangeLu)}:print_format=json";

        return new[]
        {
            ffmpegPath,
            "-hide_banner",
            "-nostdin",
            "-i", inputWavPath,
            "-af", filter,
            "-f", "null",
            "-",
        };
    }

    /// <summary>
    /// Pass 2 (apply): linear-safe loudnorm with the measured values fed back via
    /// Core's <see cref="LoudnessNormalizer.BuildFilterString"/>, plus the podcast encode
    /// chain (44.1 kHz stereo CBR) and ID3 tags, writing the final MP3.
    /// </summary>
    public static IReadOnlyList<string> BuildApplyArgs(
        string ffmpegPath,
        string inputWavPath,
        string outputMp3Path,
        LoudnessMeasurement measured,
        LoudnessTarget? target = null,
        string? title = null,
        string? artist = null,
        string? album = null,
        int? episodeNumber = null,
        int bitrateKbps = PodcastFfmpegCommands.DefaultBitrateKbps)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ffmpegPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(inputWavPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputMp3Path);
        ArgumentNullException.ThrowIfNull(measured);
        var t = target ?? DefaultTarget;

        var args = new List<string>
        {
            ffmpegPath,
            "-hide_banner",
            "-nostdin",
            "-y",
            "-i", inputWavPath,
            "-vn",
            "-af", CoreLoudnessNormalizer.BuildFilterString(t, measured),
            "-codec:a", "libmp3lame",
            "-b:a", bitrateKbps.ToString(CultureInfo.InvariantCulture) + "k",
            "-ar", "44100",
            "-ac", "2",
            "-write_id3v1", "0",
        };

        if (!string.IsNullOrWhiteSpace(title))
            args.Add("-metadata"); args.Add("title=" + title);
        if (!string.IsNullOrWhiteSpace(artist))
            args.Add("-metadata"); args.Add("artist=" + artist);
        if (!string.IsNullOrWhiteSpace(album))
            args.Add("-metadata"); args.Add("album=" + album);
        if (episodeNumber is > 0)
            args.AddRange(["-metadata", "track=" + episodeNumber.Value.ToString(CultureInfo.InvariantCulture) + "/0"]);

        args.Add(outputMp3Path);
        return args;
    }

    /// <summary>The loudness-report.json content written after a mastering run.</summary>
    public sealed record LoudnessReport(
        string TargetProfile,
        double TargetIntegratedLufs,
        double TargetTruePeakDbtp,
        double TargetLoudnessRangeLu,
        double MeasuredInputI,
        double MeasuredInputTp,
        double MeasuredInputLra,
        string RawMeasurementJson);

    private static string Fmt(double value) =>
        value.ToString("0.###", CultureInfo.InvariantCulture);
}