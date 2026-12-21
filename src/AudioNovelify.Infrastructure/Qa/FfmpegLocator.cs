namespace AudioNovelify.Infrastructure.Qa;

/// <summary>Locates the ffmpeg executable. Injectable for tests (same contract as VisualExport's IFfmpegLocator).</summary>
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

/// <summary>Test seam: always reports ffmpeg present (a fixed fake path).</summary>
public sealed class FakeFfmpegLocator(string path = "ffmpeg") : IFfmpegLocator
{
    public string? FindFfmpeg() => path;
}

/// <summary>Test seam: reports ffmpeg missing.</summary>
public sealed class MissingFfmpegLocator : IFfmpegLocator
{
    public string? FindFfmpeg() => null;
}
