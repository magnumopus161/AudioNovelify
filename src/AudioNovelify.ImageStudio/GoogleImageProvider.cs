using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AudioNovelify.ImageStudio;

/// <summary>
/// Google Gemini Developer API image generation ("Nano Banana" family) via raw REST:
///   POST https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent
///   header x-goog-api-key, response image in candidates[0].content.parts[].inlineData.data (base64).
/// See .perch/analysis-image.md for the research trail.
/// </summary>
public sealed class GoogleImageProvider : IImageProvider
{
    public const string DefaultModel = "gemini-3.1-flash-image";
    private const string DefaultEndpointRoot = "https://generativelanguage.googleapis.com";

    private readonly string _apiKey;
    private readonly HttpClient _http;
    private readonly string _model;
    private readonly string _endpointRoot;
    private readonly bool _ownsHttpClient;

    public string Name => "google-gemini";

    public GoogleImageProvider(
        string apiKey,
        string model = DefaultModel,
        string? endpointRoot = null,
        HttpMessageHandler? httpMessageHandler = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("Gemini API key is required.", nameof(apiKey));

        _apiKey = apiKey;
        _model = string.IsNullOrWhiteSpace(model) ? DefaultModel : model.Trim();
        _endpointRoot = (string.IsNullOrWhiteSpace(endpointRoot) ? DefaultEndpointRoot : endpointRoot.Trim()).TrimEnd('/');
        _http = httpMessageHandler is null ? new HttpClient() : new HttpClient(httpMessageHandler, disposeHandler: false);
        _ownsHttpClient = httpMessageHandler is null;
    }

    public async Task<ImageResult> GenerateAsync(ImageRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Prompt))
            throw new ImageGenerationException(Name, "Prompt must not be empty.");

        var url = $"{_endpointRoot}/v1beta/models/{Uri.EscapeDataString(_model)}:generateContent";

        var payload = new Dictionary<string, object?>
        {
            ["contents"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["parts"] = BuildParts(request),
                },
            },
            ["generationConfig"] = new Dictionary<string, object?>
            {
                ["responseModalities"] = new[] { "IMAGE" },
                ["imageConfig"] = new Dictionary<string, object?>
                {
                    ["aspectRatio"] = MapAspectRatio(request.Width, request.Height),
                    ["imageSize"] = MapImageSize(request),
                },
            },
        };

        string body;
        try
        {
            body = JsonSerializer.Serialize(payload);
        }
        catch (Exception ex)
        {
            throw new ImageGenerationException(Name, $"Failed to serialize Gemini request: {ex.Message}", null, ex);
        }

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url);
        httpRequest.Headers.TryAddWithoutValidation("x-goog-api-key", _apiKey);
        httpRequest.Content = new StringContent(body, Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ImageGenerationException(Name, $"Network error calling Gemini image API: {ex.Message}", null, ex);
        }

        string responseBody;
        try
        {
            responseBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            responseBody = "<unreadable response body>";
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new ImageGenerationException(
                Name,
                $"Gemini image API failed with HTTP {(int)response.StatusCode}: {Truncate(responseBody, 2000)}",
                (int)response.StatusCode);
        }

        return ParseImage(responseBody);
    }

    private static List<Dictionary<string, object?>> BuildParts(ImageRequest request)
    {
        var parts = new List<Dictionary<string, object?>>();

        // Reference image (character sheet) goes BEFORE the text so the model anchors identity on it.
        if (!string.IsNullOrWhiteSpace(request.ReferenceImagePath) && File.Exists(request.ReferenceImagePath))
        {
            var bytes = File.ReadAllBytes(request.ReferenceImagePath);
            parts.Add(new Dictionary<string, object?>
            {
                ["inlineData"] = new Dictionary<string, object?>
                {
                    ["mimeType"] = MimeTypeFromPath(request.ReferenceImagePath),
                    ["data"] = Convert.ToBase64String(bytes),
                },
            });
        }

        var prompt = request.Style.Fragment + "\n\n" + request.Prompt;
        if (!string.IsNullOrWhiteSpace(request.NegativePrompt))
            prompt += "\n\nAvoid: " + request.NegativePrompt.Trim();

        parts.Add(new Dictionary<string, object?> { ["text"] = prompt });
        return parts;
    }

    /// <summary>Map W:H to the closest supported Gemini aspect ratio bucket.</summary>
    internal static string MapAspectRatio(int width, int height)
    {
        if (width <= 0 || height <= 0) return "1:1";
        var ratio = (double)width / height;
        const double eps = 0.02;

        (string label, double value)[] candidates =
        {
            ("21:9", 21.0 / 9), ("16:9", 16.0 / 9), ("3:2", 1.5), ("4:3", 4.0 / 3),
            ("5:4", 1.25), ("1:1", 1.0), ("4:5", 0.8), ("3:4", 0.75), ("2:3", 2.0 / 3), ("9:16", 9.0 / 16),
        };

        string best = "1:1";
        double bestDelta = double.MaxValue;
        foreach (var (label, value) in candidates)
        {
            var delta = Math.Abs(ratio - value);
            if (delta < bestDelta)
            {
                bestDelta = delta;
                best = label;
            }
        }

        // Only accept near matches; anything wildly off falls back to the closest bucket anyway.
        _ = eps;
        return best;
    }

    /// <summary>Pick the smallest supported size bucket covering the request (512, 1K, 2K, 4K).</summary>
    internal static string MapImageSize(ImageRequest request)
    {
        var longestSide = Math.Max(request.Width, request.Height);
        if (longestSide <= 512) return "512";
        if (longestSide <= 1024) return "1K";
        if (longestSide <= 2048) return "2K";
        return "4K";
    }

    private static ImageResult ParseImage(string responseBody)
    {
        using var doc = JsonDocument.Parse(responseBody);
        var root = doc.RootElement;

        if (root.TryGetProperty("error", out var errorEl))
        {
            var msg = errorEl.TryGetProperty("message", out var m) ? m.GetString() : errorEl.ToString();
            throw new ImageGenerationException("google-gemini", $"Gemini returned an error payload: {msg}");
        }

        if (!root.TryGetProperty("candidates", out var candidates) ||
            candidates.GetArrayLength() == 0)
        {
            var feedback = root.TryGetProperty("promptFeedback", out var pf) ? pf.ToString() : "none";
            throw new ImageGenerationException(
                "google-gemini",
                $"Gemini returned no candidates (possible safety block). promptFeedback: {Truncate(feedback, 500)}");
        }

        var candidate = candidates[0];
        var finishReason = candidate.TryGetProperty("finishReason", out var fr) ? fr.GetString() : null;

        if (candidate.TryGetProperty("content", out var content) &&
            content.TryGetProperty("parts", out var parts))
        {
            foreach (var part in parts.EnumerateArray())
            {
                if (!part.TryGetProperty("inlineData", out var inline) &&
                    !part.TryGetProperty("inline_data", out inline))
                    continue;

                var dataProp = inline.TryGetProperty("data", out var d) ? d : default;
                if (dataProp.ValueKind == JsonValueKind.Undefined) continue;
                var b64 = dataProp.GetString();
                if (string.IsNullOrWhiteSpace(b64)) continue;

                var mime = inline.TryGetProperty("mimeType", out var mt) ? mt.GetString() ?? "image/png" : "image/png";
                byte[] bytes;
                try
                {
                    bytes = Convert.FromBase64String(b64);
                }
                catch (FormatException ex)
                {
                    throw new ImageGenerationException("google-gemini", "Gemini inlineData was not valid base64.", null, ex);
                }

                if (bytes.Length == 0)
                    throw new ImageGenerationException("google-gemini", "Gemini returned an empty image payload.");

                return new ImageResult(bytes, mime, "google-gemini");
            }
        }

        throw new ImageGenerationException(
            "google-gemini",
            $"Gemini response contained no image part (finishReason: {finishReason ?? "unknown"}).");
    }

    private static string MimeTypeFromPath(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            _ => "image/png",
        };
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "...";
}