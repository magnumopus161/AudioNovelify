using AudioNovelify.Core;

namespace AudioNovelify.ExportKit;

/// <summary>
/// Quality preset for one export: audio bitrate, sample rate and the loudnorm
/// profile (Core.LoudnessTarget) to normalize against. Pure data with a couple
/// of named presets; ffmpeg argv building lives in the export services.
/// </summary>
/// <param name="BitrateKbps">Target audio bitrate in kbps (0 = keep source / codec default).</param>
/// <param name="SampleRateHz">Target sample rate in Hz (0 = keep source).</param>
/// <param name="Loudness">Loudness profile from Core; never null.</param>
public sealed record ExportQuality(
    int BitrateKbps,
    int SampleRateHz,
    LoudnessTarget Loudness)
{
    public static readonly ExportQuality Audiobook = new(192, 44100, LoudnessTarget.Audiobook);
    public static readonly ExportQuality Podcast = new(128, 44100, LoudnessTarget.Podcast);

    /// <summary>Passthrough: codec defaults, no resample, no loudnorm.</summary>
    public static readonly ExportQuality Source = new(0, 0, LoudnessTarget.Audiobook);

    public bool IsValid =>
        BitrateKbps >= 0
        && SampleRateHz >= 0
        && Loudness is not null
        && Loudness.IsValid;
}