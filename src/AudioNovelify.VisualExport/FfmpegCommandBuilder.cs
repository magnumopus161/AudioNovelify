using System.Globalization;

namespace AudioNovelify.VisualExport;

/// <summary>Locates the ffmpeg executable. Injectable for tests.</summary>
public interface IFfmpegLocator
{
    /// <summary>Returns the ffmpeg executable name/path, or null when not found.</summary>
    string? FindFfmpeg();
}

/// <summary>Default locator: 'ffmpeg' on PATH (works on Windows and Unix).</summary>
public sealed class PathFfmpegLocator : IFfmpegLocator
{
    public string? FindFfmpeg()
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var sep = Path.PathSeparator;
        foreach (var dir in pathVar.Split(sep, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException)
            {
                // Malformed PATH entry; skip.
            }
        }
        return null;
    }
}

public sealed class FfmpegNotFoundException(string message)
    : Exception(message);

/// <summary>Output format selection for <see cref="FfmpegCommandBuilder"/>.</summary>
public enum VideoExportFormat
{
    /// <summary>H.264 + AAC slideshow MP4 (v1 default).</summary>
    Mp4,
    /// <summary>Palette-optimized preview GIF (no audio; GIF cannot carry AAC).</summary>
    PreviewGif,
}

public sealed record VideoExportOptions(
    string OutputPath,
    VideoExportFormat Format = VideoExportFormat.Mp4,
    int Width = 1280,
    int Height = 720,
    int Fps = SceneTimelineBuilder.FramesPerSecond,
    string Crf = "23",
    string Preset = "medium",
    int AudioBitrateKbps = 192,
    /// <summary>When non-null, a drawtext bubble is overlaid with this font.</summary>
    string? BubbleFontPath = null,
    /// <summary>GIF preview: frames per second of the preview.</summary>
    int PreviewFps = 8,
    /// <summary>GIF preview: output width; height is scaled proportionally.</summary>
    int PreviewWidth = 640);

/// <summary>
/// Pure argv builder: no process launching, no shell strings. Every argument is a
/// separate array element, so paths with spaces/quotes are safe by construction.
/// </summary>
public static class FfmpegCommandBuilder
{
    /// <summary>
    /// Builds the full argv for exporting the slideshow.
    /// </summary>
    /// <param name="segments">Sorted, merged scene plan (see <see cref="SceneTimelineBuilder.Build"/>).</param>
    /// <param name="mergedAudioWav">Path to the merged narration wav (A/V sync source).</param>
    /// <param name="concatListPath">Path where the concat list file has been (or will be) written.</param>
    /// <param name="options">Output options.</param>
    /// <param name="locator">ffmpeg locator; presence is validated here.</param>
    public static string[] BuildSlideshowCommand(
        IReadOnlyList<SceneSegment> segments,
        string mergedAudioWav,
        string concatListPath,
        VideoExportOptions options,
        IFfmpegLocator? locator = null)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(options);
        if (segments.Count == 0)
            throw new ArgumentException("At least one scene segment is required.", nameof(segments));
        ArgumentException.ThrowIfNullOrWhiteSpace(mergedAudioWav);
        ArgumentException.ThrowIfNullOrWhiteSpace(concatListPath);
        if (options.Fps <= 0) throw new ArgumentOutOfRangeException(nameof(options), "Fps must be > 0.");
        if (options.Width <= 0 || options.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Width/Height must be > 0.");

        var ffmpeg = ResolveFfmpeg(locator);

        if (options.Format == VideoExportFormat.PreviewGif)
            return BuildGifCommand(segments, concatListPath, options, locator);

        var argv = new List<string>
        {
            ffmpeg,
            "-y",
            "-f", "concat",
            "-safe", "0",
            "-i", concatListPath,
            "-i", mergedAudioWav,
        };

        argv.AddRange(new[] { "-vf", BuildVideoFilterChain(segments, options) });

        argv.AddRange(new[]
        {
            "-r", options.Fps.ToString(CultureInfo.InvariantCulture),
            "-c:v", "libx264",
            "-preset", options.Preset,
            "-crf", options.Crf,
            "-pix_fmt", "yuv420p",
            "-c:a", "aac",
            "-b:a", $"{options.AudioBitrateKbps}k",
            "-shortest",
            "-movflags", "+faststart",
            options.OutputPath,
        });

        return argv.ToArray();
    }

    /// <summary>
    /// Video filter chain: normalize every scene to the target canvas, then optionally
    /// one drawtext bubble per segment gated by the segment's enable= timeline window.
    /// </summary>
    internal static string BuildVideoFilterChain(IReadOnlyList<SceneSegment> segments, VideoExportOptions options)
    {
        var chain =
            $"scale={options.Width}:{options.Height}:force_original_aspect_ratio=decrease," +
            $"pad={options.Width}:{options.Height}:-1:-1:color=black,format=yuv420p";

        if (options.BubbleFontPath is not null)
        {
            foreach (var seg in segments)
            {
                if (string.IsNullOrWhiteSpace(seg.Text)) continue;
                var filter = TextBubbleRenderer.BuildDrawTextFilter(options.BubbleFontPath, seg.Speaker, seg.Text);
                var startS = seg.StartMs / 1000.0;
                var endS = (seg.StartMs + seg.DurationMs) / 1000.0;
                // Gate the bubble to its segment's time window (seconds, fractional-safe).
                var enable = $"between(t,{startS.ToString("F3", CultureInfo.InvariantCulture)},{endS.ToString("F3", CultureInfo.InvariantCulture)})";
                chain += "," + filter + $":enable='{enable}'";
            }
        }
        return chain;
    }

    private static string[] BuildGifCommand(IReadOnlyList<SceneSegment> segments, string concatListPath, VideoExportOptions options, IFfmpegLocator? locator)
    {
        var ffmpeg = ResolveFfmpeg(locator);
        var gifFilter =
            $"fps={options.PreviewFps}," +
            $"scale={options.PreviewWidth}:-2:flags=lanczos," +
            "split[a][b];[a]palettegen[p];[b][p]paletteuse";

        return new[]
        {
            ffmpeg,
            "-y",
            "-f", "concat",
            "-safe", "0",
            "-i", concatListPath,
            "-vf", gifFilter,
            "-an",
            options.OutputPath,
        };
    }

    private static string ResolveFfmpeg(IFfmpegLocator? locator)
    {
        var found = (locator ?? new PathFfmpegLocator()).FindFfmpeg();
        if (string.IsNullOrEmpty(found))
            throw new FfmpegNotFoundException(
                "ffmpeg was not found on PATH. Install ffmpeg (e.g. 'winget install Gyan.FFmpeg' on Windows " +
                "or 'brew install ffmpeg' on macOS) and ensure 'ffmpeg' resolves in the app's environment.");
        return found;
    }
}