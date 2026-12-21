using System.Text;
using System.Text.Json;

namespace AudioNovelify.ImageStudio;

/// <summary>
/// ComfyUI local generation over its HTTP API:
///   POST /prompt (workflow JSON) -> poll GET /history/{prompt_id} -> GET /view for image bytes.
/// Workflow template is the standard txt2img graph (CheckpointLoaderSimple + 2x CLIPTextEncode +
/// EmptyLatentImage + KSampler + VAEDecode + SaveImage) with placeholder tokens that get replaced.
/// For character-consistent local art, extend the template with IPAdapter/LoRA nodes (see
/// .perch/analysis-image.md).
/// </summary>
public sealed class ComfyUiImageProvider : IImageProvider
{
    public const int DefaultPollTimeoutMs = 300_000;   // 5 minutes
    public const int DefaultPollIntervalMs = 750;

    /// <summary>Placeholder tokens replaced per request.</summary>
    public const string PositiveToken = "{{PROMPT}}";
    public const string NegativeToken = "{{NEGATIVE}}";
    public const string SeedToken = "{{SEED}}";
    public const string WidthToken = "{{WIDTH}}";
    public const string HeightToken = "{{HEIGHT}}";
    public const string CheckpointToken = "{{CHECKPOINT}}";

    public static string DefaultWorkflowJson { get; } = """
    {
      "3": { "class_type": "CheckpointLoaderSimple", "inputs": { "ckpt_name": {{CHECKPOINT}} } },
      "4": { "class_type": "CLIPTextEncode", "inputs": { "text": {{PROMPT}}, "clip": ["3", 1] } },
      "5": { "class_type": "CLIPTextEncode", "inputs": { "text": {{NEGATIVE}}, "clip": ["3", 1] } },
      "6": { "class_type": "EmptyLatentImage", "inputs": { "width": {{WIDTH}}, "height": {{HEIGHT}}, "batch_size": 1 } },
      "7": { "class_type": "KSampler", "inputs": {
          "seed": {{SEED}}, "steps": 20, "cfg": 6.0, "sampler_name": "euler", "scheduler": "normal",
          "denoise": 1.0, "model": ["3", 0], "positive": ["4", 0], "negative": ["5", 0], "latent_image": ["6", 0] } },
      "8": { "class_type": "VAEDecode", "inputs": { "samples": ["7", 0], "vae": ["3", 2] } },
      "9": { "class_type": "SaveImage", "inputs": { "filename_prefix": "audionovelify", "images": ["8", 0] } }
    }
    """;

    private readonly Uri _baseUri;
    private readonly HttpClient _http;
    private readonly bool _ownsHttpClient;
    private readonly string _workflowTemplate;
    private readonly string _defaultCheckpoint;
    private readonly int _pollTimeoutMs;
    private readonly int _pollIntervalMs;

    public string Name => "comfyui";

    public ComfyUiImageProvider(
        string baseUrl,
        string defaultCheckpoint = "",
        string? workflowJson = null,
        HttpMessageHandler? httpMessageHandler = null,
        int pollTimeoutMs = DefaultPollTimeoutMs,
        int pollIntervalMs = DefaultPollIntervalMs)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new ArgumentException("ComfyUI base URL is required.", nameof(baseUrl));
        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("ComfyUI base URL must be an absolute http(s) URL.", nameof(baseUrl));

        _baseUri = uri;
        _defaultCheckpoint = defaultCheckpoint ?? string.Empty;
        _workflowTemplate = string.IsNullOrWhiteSpace(workflowJson) ? DefaultWorkflowJson : workflowJson;
        _pollTimeoutMs = pollTimeoutMs > 0 ? pollTimeoutMs : DefaultPollTimeoutMs;
        _pollIntervalMs = pollIntervalMs > 0 ? pollIntervalMs : DefaultPollIntervalMs;
        _http = httpMessageHandler is null ? new HttpClient() : new HttpClient(httpMessageHandler, disposeHandler: false);
        _ownsHttpClient = httpMessageHandler is null;
        _http.Timeout = Timeout.InfiniteTimeSpan; // polling handled explicitly
    }

    public async Task<ImageResult> GenerateAsync(ImageRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Prompt))
            throw new ImageGenerationException(Name, "Prompt must not be empty.");

        var workflow = BuildWorkflow(request);
        var promptId = await SubmitPromptAsync(workflow, cancellationToken).ConfigureAwait(false);
        var imageRef = await WaitForCompletionAsync(promptId, cancellationToken).ConfigureAwait(false);
        var bytes = await DownloadImageAsync(imageRef, cancellationToken).ConfigureAwait(false);
        return new ImageResult(bytes, "image/png", Name);
    }

    internal string BuildWorkflow(ImageRequest request)
    {
        var prompt = request.Style.Fragment + "\n\n" + request.Prompt;
        var negative = string.IsNullOrWhiteSpace(request.NegativePrompt)
            ? "low quality, blurry"
            : request.NegativePrompt;
        var seed = request.Seed is > 0 ? request.Seed.Value : Random.Shared.Next(0, int.MaxValue);

        // Width/height must satisfy SD latent constraints (multiple of 8) in the workflow, but the
        // request itself stays untouched for the cache key.
        var width = RoundToMultipleOf8(request.Width);
        var height = RoundToMultipleOf8(request.Height);

        return _workflowTemplate
            .Replace(PositiveToken, JsonString(prompt))
            .Replace(NegativeToken, JsonString(negative))
            .Replace(CheckpointToken, JsonString(_defaultCheckpoint))
            .Replace(SeedToken, seed.ToString())
            .Replace(WidthToken, width.ToString())
            .Replace(HeightToken, height.ToString());
    }

    private async Task<string> SubmitPromptAsync(string workflowJson, CancellationToken ct)
    {
        using var content = new StringContent(workflowJson, Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        try
        {
            response = await _http.PostAsync(new Uri(_baseUri, "/prompt"), content, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ImageGenerationException(Name, $"Cannot reach ComfyUI at {_baseUri}: {ex.Message}", null, ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                // ComfyUI validation failures come back with error + node_errors in the body.
                throw new ImageGenerationException(
                    Name,
                    $"ComfyUI rejected the workflow (HTTP {(int)response.StatusCode}): {Truncate(body, 2000)}",
                    (int)response.StatusCode);
            }

            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("prompt_id", out var pid))
                {
                    var id = pid.GetString();
                    if (!string.IsNullOrWhiteSpace(id)) return id;
                }
            }
            catch (JsonException)
            {
                // fall through
            }

            throw new ImageGenerationException(Name, $"ComfyUI /prompt response had no prompt_id: {Truncate(body, 500)}");
        }
    }

    private async Task<ComfyImageRef> WaitForCompletionAsync(string promptId, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + _pollTimeoutMs;
        var url = new Uri(_baseUri, $"/history/{Uri.EscapeDataString(promptId)}");

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            HttpResponseMessage response;
            try
            {
                response = await _http.GetAsync(url, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new ImageGenerationException(Name, $"Lost connection to ComfyUI while polling: {ex.Message}", null, ex);
            }

            using (response)
            {
                var bodyText = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    throw new ImageGenerationException(
                        Name,
                        $"ComfyUI /history failed (HTTP {(int)response.StatusCode}): {Truncate(bodyText, 1000)}",
                        (int)response.StatusCode);
                }

                var reference = TryParseHistoryImage(bodyText);
                if (reference is not null) return reference;
            }

            if (Environment.TickCount64 >= deadline)
                throw new ImageGenerationException(
                    Name,
                    $"ComfyUI generation timed out after {_pollTimeoutMs} ms waiting for prompt {promptId}.");

            await Task.Delay(_pollIntervalMs, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// /history/{id} returns {} until finished; when done it maps outputs.{nodeId}.images[] to
    /// {filename, subfolder, type}. Also surfaces a node-level execution error if present.
    /// </summary>
    internal static ComfyImageRef? TryParseHistoryImage(string historyJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(historyJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().MoveNext() == false)
                return null; // empty {} => still queued/running

            foreach (var outer in root.EnumerateObject())
            {
                if (!outer.Value.TryGetProperty("outputs", out var outputs)) continue;
                if (outer.Value.ValueKind != JsonValueKind.Object) continue;

                // Node execution errors surface as status.completed == false or error fields.
                if (outer.Value.TryGetProperty("status", out var status) &&
                    status.TryGetProperty("status_str", out var statusStr))
                {
                    var s = statusStr.GetString();
                    if (string.Equals(s, "error", StringComparison.OrdinalIgnoreCase))
                        throw new ImageGenerationException("comfyui", "ComfyUI reported an execution error for the prompt.");
                }

                foreach (var output in outputs.EnumerateObject())
                {
                    if (!output.Value.TryGetProperty("images", out var images) ||
                        images.ValueKind != JsonValueKind.Array)
                        continue;

                    foreach (var img in images.EnumerateArray())
                    {
                        var filename = img.TryGetProperty("filename", out var f) ? f.GetString() : null;
                        if (string.IsNullOrWhiteSpace(filename)) continue;
                        var subfolder = img.TryGetProperty("subfolder", out var sf) ? sf.GetString() ?? "" : "";
                        var type = img.TryGetProperty("type", out var t) ? t.GetString() ?? "output" : "output";
                        return new ComfyImageRef(filename!, subfolder, type);
                    }
                }
            }

            return null; // history entry exists but no images yet (unusual) -> keep polling
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<byte[]> DownloadImageAsync(ComfyImageRef imageRef, CancellationToken ct)
    {
        var url = new UriBuilder(_baseUri)
        {
            Path = "/view",
            Query = $"filename={Uri.EscapeDataString(imageRef.Filename)}" +
                    $"&subfolder={Uri.EscapeDataString(imageRef.Subfolder)}" +
                    $"&type={Uri.EscapeDataString(imageRef.Type)}",
        }.Uri;

        HttpResponseMessage response;
        try
        {
            response = await _http.GetAsync(url, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ImageGenerationException(Name, $"Failed downloading image from ComfyUI /view: {ex.Message}", null, ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw new ImageGenerationException(
                    Name,
                    $"ComfyUI /view failed (HTTP {(int)response.StatusCode}).",
                    (int)response.StatusCode);

            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length == 0)
                throw new ImageGenerationException(Name, "ComfyUI /view returned an empty image.");
            return bytes;
        }
    }

    private static int RoundToMultipleOf8(int value)
    {
        var v = value <= 0 ? 512 : value;
        v = Math.Clamp(v, 64, 8192);
        var rounded = (v / 8) * 8;
        return Math.Max(64, rounded);
    }

    private static string JsonString(string value) => JsonSerializer.Serialize(value);

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "...";

    internal sealed record ComfyImageRef(string Filename, string Subfolder, string Type);
}