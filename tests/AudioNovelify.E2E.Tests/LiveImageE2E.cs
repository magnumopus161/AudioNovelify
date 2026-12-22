using AudioNovelify.ImageStudio;
using Xunit;
using Xunit.Abstractions;

namespace AudioNovelify.E2E.Tests;

/// <summary>
/// KEY-GATED (real Google Gemini image API): generates one small 512x512 image
/// through the real GoogleImageProvider. Only runs when GoogleGeminiApiKey is
/// present in .perch\test-secrets.json; otherwise the test reports as skipped.
/// Key material is never printed.
/// </summary>
public sealed class LiveImageE2E(ITestOutputHelper output)
{
    [SkippableFact]
    public async Task Gemini_Generates512Image()
    {
        KeyGate.RequireKey("GoogleGeminiApiKey", output);

        var provider = new GoogleImageProvider(TestSecrets.Current.GoogleGeminiApiKey);
        Assert.Equal("google-gemini", provider.Name);

        var result = await provider.GenerateAsync(new ImageRequest
        {
            Prompt = "A lighthouse on a stormy harbor at dusk, painterly style, no text.",
            Width = 512,
            Height = 512,
        });

        Assert.NotNull(result);
        Assert.True(result.ImageBytes.Length > 1024,
            $"image suspiciously small: {result.ImageBytes.Length} bytes");
        Assert.Contains(result.MimeType, new[] { "image/", "application/octet-stream" });

        var workDir = Path.Combine(Path.GetTempPath(), "AudioNovelifyE2E",
            "live-image-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var ext = result.MimeType.Contains("png", StringComparison.OrdinalIgnoreCase) ? "png" : "jpg";
        var path = Path.Combine(workDir, $"live_512.{ext}");
        await File.WriteAllBytesAsync(path, result.ImageBytes);
        Assert.True(File.Exists(path));

        output.WriteLine($"Live image: {result.ImageBytes.Length} bytes ({result.MimeType}) -> {path}");
        output.WriteLine("LiveImageE2E complete (real Gemini API).");
    }
}