using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace AudioNovelify.Gateway;

/// <summary>
/// Abstraction for obtaining LLM text completions across HTTP and CLI backends.
/// </summary>
public interface ILlmCompletionClient
{
    /// <summary>
    /// Sends a system prompt and user prompt to the underlying LLM and returns the raw assistant content.
    /// </summary>
    Task<string> CompleteAsync(
        string systemPrompt,
        string userPrompt,
        double temperature = 0.7,
        CancellationToken ct = default);
}

/// <summary>
/// Represents installation and authentication state for an LLM backend.
/// </summary>
public sealed record LlmAuthStatus(
    bool CliFound,
    bool IsAuthenticated,
    string Summary,
    string? ExecutablePath = null,
    bool SupportsLogout = true);

/// <summary>
/// Captures the outcome of an automated CLI installation attempt alongside refreshed auth status.
/// </summary>
public sealed record LlmCliInstallResult(
    bool Succeeded,
    string Summary,
    LlmAuthStatus Status);

/// <summary>
/// Captures auto-detected model identifiers from an API or CLI together with any non-fatal discovery error.
/// </summary>
public sealed record ModelDiscoveryResult(
    IReadOnlyList<string> Models,
    string? Error = null);

/// <summary>
/// Captures the exit code and standard streams produced by a headless CLI invocation.
/// </summary>
public sealed record CliProcessResult(int ExitCode, string StdOut, string StdErr);

/// <summary>
/// Delegate used to invoke a headless CLI process, allowing unit tests to substitute real process launches.
/// </summary>
public delegate Task<CliProcessResult> CliProcessRunner(
    string executablePath,
    IReadOnlyList<string> arguments,
    string? standardInput,
    CancellationToken ct);

/// <summary>
/// Helpers for stripping markdown wrappers and extracting structured JSON or assistant text from LLM responses.
/// </summary>
public static class LlmJsonHelper
{
    /// <summary>
    /// Strips markdown code fences and extracts the outermost JSON array from an LLM response, or returns <c>[]</c>.
    /// </summary>
    public static string ExtractJsonArray(string raw) =>
        ExtractDelimitedJson(raw, '[', ']', "[]");

    /// <summary>
    /// Strips markdown code fences and extracts the outermost JSON object from an LLM response, or returns <c>{}</c>.
    /// </summary>
    public static string ExtractJsonObject(string raw) =>
        ExtractDelimitedJson(raw, '{', '}', "{}");

    /// <summary>
    /// Parses newline-delimited JSON events emitted by <c>opencode run --format json</c> into assistant text.
    /// </summary>
    public static string ParseOpenCodeJsonlOutput(string stdout, string stderr)
    {
        var textBuilder = new StringBuilder();
        string? errorMessage = null;
        var sawStructuredEvent = false;

        foreach (var rawLine in (stdout ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith('{'))
                continue;

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    continue;

                var eventType = TryGetString(root, "type");
                if (eventType is null)
                    continue;

                sawStructuredEvent = true;

                if (string.Equals(eventType, "text", StringComparison.OrdinalIgnoreCase))
                {
                    var text = ExtractTextEventPayload(root);
                    if (!string.IsNullOrEmpty(text))
                        textBuilder.Append(text);
                }
                else if (string.Equals(eventType, "error", StringComparison.OrdinalIgnoreCase))
                {
                    errorMessage = ExtractErrorEventMessage(root) ?? errorMessage;
                }
            }
            catch (JsonException ex)
            {
                Trace.TraceInformation($"Ignoring non-JSONL OpenCode stdout line: {ex.Message}");
            }
        }

        if (textBuilder.Length > 0)
            return textBuilder.ToString().Trim();

        if (!string.IsNullOrWhiteSpace(errorMessage))
            throw new InvalidOperationException($"OpenCode error: {errorMessage}");

        if (sawStructuredEvent && !string.IsNullOrWhiteSpace(stderr))
            throw new InvalidOperationException($"OpenCode failed without text output: {stderr.Trim()}");

        return (stdout ?? string.Empty).Trim();
    }

    /// <summary>
    /// Returns the message of the last <c>error</c> event in OpenCode JSONL output, or null when there is none.
    /// </summary>
    public static string? FindOpenCodeError(string stdout)
    {
        string? message = null;
        foreach (var line in (stdout ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith('{'))
                continue;

            try
            {
                using var doc = JsonDocument.Parse(line);
                if (TryGetString(doc.RootElement, "type") == "error")
                    message = ExtractErrorEventMessage(doc.RootElement) ?? message;
            }
            catch (JsonException ex)
            {
                Trace.TraceInformation($"Ignoring non-JSONL OpenCode stdout line: {ex.Message}");
            }
        }

        return message;
    }

    /// <summary>
    /// Parses single-object JSON, JSONL streams, or plain text emitted by <c>agy --output-format json</c>.
    /// </summary>
    public static string ParseAntigravityJsonOutput(string stdout)
    {
        var trimmed = (stdout ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return string.Empty;

        var parsedSingle = TryParseAntigravityEnvelope(trimmed);
        if (parsedSingle is not null)
            return parsedSingle;

        var streamText = new StringBuilder();
        var sawEvent = false;
        foreach (var rawLine in trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith('{'))
                continue;

            var extracted = TryParseAntigravityEnvelope(line);
            if (extracted is not null)
            {
                sawEvent = true;
                streamText.Append(extracted);
            }
        }

        return sawEvent ? streamText.ToString().Trim() : trimmed;
    }

    /// <summary>
    /// Returns the <c>result</c> text of <c>claude -p --output-format json</c>; throws when the CLI reports an error.
    /// </summary>
    public static string ParseClaudeJsonOutput(string stdout)
    {
        var trimmed = (stdout ?? string.Empty).Trim();
        if (!trimmed.StartsWith('{'))
            return trimmed;

        using var doc = JsonDocument.Parse(trimmed);
        var root = doc.RootElement;
        var text = TryGetString(root, "result")?.Trim() ?? string.Empty;
        if (root.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True)
            throw new InvalidOperationException($"Claude Code CLI error: {(text.Length > 0 ? text : TryGetString(root, "subtype"))}");

        return text;
    }

    /// <summary>
    /// Reads the model ids from the <c>initialize</c> control response of the Claude CLI. The "default"
    /// entry is left out because a blank model already means the CLI default.
    /// </summary>
    public static IReadOnlyList<string> ParseClaudeModels(string stdout)
    {
        foreach (var line in (stdout ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith('{'))
                continue;

            try
            {
                using var doc = JsonDocument.Parse(line);
                if (TryGetString(doc.RootElement, "type") != "control_response"
                    || !doc.RootElement.TryGetProperty("response", out var envelope)
                    || !envelope.TryGetProperty("response", out var body)
                    || !body.TryGetProperty("models", out var models)
                    || models.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var results = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var model in models.EnumerateArray())
                {
                    var id = TryGetString(model, "value");
                    if (id != "default")
                        AddUniqueModel(id, results, seen);
                }

                return results;
            }
            catch (JsonException ex)
            {
                Trace.TraceInformation($"Ignoring non-JSON Claude output line: {ex.Message}");
            }
        }

        return [];
    }

    /// <summary>
    /// Parses model identifiers from OpenAI-compatible <c>/models</c> payloads (<c>data</c>, <c>models</c>, or root arrays).
    /// </summary>
    public static IReadOnlyList<string> ParseOpenAiModelsJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!TryResolveModelsArray(doc.RootElement, out var items, "data", "models"))
                return [];

            var results = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in items.EnumerateArray())
            {
                var candidate = item.ValueKind switch
                {
                    JsonValueKind.String => item.GetString(),
                    JsonValueKind.Object => TryGetString(item, "id")
                        ?? TryGetString(item, "slug")
                        ?? TryGetString(item, "model_id"),
                    _ => null,
                };

                AddUniqueModel(candidate, results, seen);
            }

            return results;
        }
        catch (JsonException ex)
        {
            Trace.TraceInformation($"Unable to parse OpenAI /models JSON: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Parses TTS-capable model IDs from ElevenLabs <c>/models</c> responses.
    /// </summary>
    public static IReadOnlyList<string> ParseElevenLabsModelsJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!TryResolveModelsArray(doc.RootElement, out var items, "models", "data"))
                return [];

            var results = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                if (item.TryGetProperty("can_do_text_to_speech", out var ttsProp)
                    && ttsProp.ValueKind == JsonValueKind.False)
                {
                    continue;
                }

                var modelId = TryGetString(item, "model_id") ?? TryGetString(item, "id");
                AddUniqueModel(modelId, results, seen);
            }

            return results;
        }
        catch (JsonException ex)
        {
            Trace.TraceInformation($"Unable to parse ElevenLabs /models JSON: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Parses Codex <c>debug models</c> or <c>models_cache.json</c> catalogs, prioritizing listed API-supported slugs.
    /// </summary>
    public static IReadOnlyList<string> ParseCodexModelsJson(string rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
            return [];

        var json = ExtractJsonObject(rawOutput);
        if (!json.StartsWith('{'))
            return [];

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("models", out var modelsElement)
                || modelsElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var entries = new List<(string Slug, bool IsVisibleList, bool SupportedInApi, int Priority)>();
            foreach (var item in modelsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                var slug = (TryGetString(item, "slug") ?? TryGetString(item, "id"))?.Trim();
                if (string.IsNullOrWhiteSpace(slug))
                    continue;

                var visibility = TryGetString(item, "visibility");
                var isVisibleList = string.IsNullOrWhiteSpace(visibility)
                    || string.Equals(visibility, "list", StringComparison.OrdinalIgnoreCase);
                var supportedInApi = !item.TryGetProperty("supported_in_api", out var supportedProp)
                    || supportedProp.ValueKind != JsonValueKind.False;
                var priority = item.TryGetProperty("priority", out var priorityProp)
                    && priorityProp.TryGetInt32(out var parsedPriority)
                    ? parsedPriority
                    : int.MaxValue;

                entries.Add((slug, isVisibleList, supportedInApi, priority));
            }

            var preferred = entries
                .Where(e => e.SupportedInApi && e.IsVisibleList)
                .ToList();
            var selected = preferred.Count > 0 ? preferred : entries;

            var results = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in selected
                         .OrderBy(e => e.Priority)
                         .ThenBy(e => e.Slug, StringComparer.OrdinalIgnoreCase))
            {
                AddUniqueModel(entry.Slug, results, seen);
            }

            return results;
        }
        catch (JsonException ex)
        {
            Trace.TraceInformation($"Unable to parse Codex models JSON: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Parses CLI model listing output (<c>opencode models</c>, <c>agy models</c>, or JSON catalogs).
    /// </summary>
    public static IReadOnlyList<string> ParseCliModelsOutput(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return [];

        var cleaned = StripAnsiEscapeSequences(stdout).Trim();
        if (cleaned.Length == 0)
            return [];

        if (cleaned.StartsWith('{') || cleaned.StartsWith('['))
        {
            var openAi = ParseOpenAiModelsJson(cleaned);
            if (openAi.Count > 0)
                return openAi;

            if (cleaned.StartsWith('{'))
            {
                var codex = ParseCodexModelsJson(cleaned);
                if (codex.Count > 0)
                    return codex;
            }
        }

        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in cleaned.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || IsCliModelNoiseLine(line))
                continue;

            line = line.TrimStart('*', '-', '•', '>', '·', ' ');
            if (line.Length == 0)
                continue;

            var tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
                continue;

            var candidate = tokens[0].Trim();
            if (!IsValidCliModelToken(candidate) || IsCliModelHeaderWord(candidate))
                continue;

            AddUniqueModel(candidate, results, seen);
        }

        return results;
    }

    private static bool TryResolveModelsArray(
        JsonElement root,
        out JsonElement arrayElement,
        string primaryProperty,
        string secondaryProperty)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            arrayElement = root;
            return true;
        }

        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty(primaryProperty, out var primary) && primary.ValueKind == JsonValueKind.Array)
            {
                arrayElement = primary;
                return true;
            }

            if (root.TryGetProperty(secondaryProperty, out var secondary) && secondary.ValueKind == JsonValueKind.Array)
            {
                arrayElement = secondary;
                return true;
            }
        }

        arrayElement = default;
        return false;
    }

    private static void AddUniqueModel(string? candidate, List<string> results, HashSet<string> seen)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return;

        var trimmed = candidate.Trim();
        if (trimmed.Length > 0 && seen.Add(trimmed))
            results.Add(trimmed);
    }

    private static string StripAnsiEscapeSequences(string text)
    {
        if (!text.Contains('\u001b'))
            return text;

        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\u001b' && i + 1 < text.Length && text[i + 1] == '[')
            {
                i += 2;
                while (i < text.Length && (text[i] is >= '0' and <= '9' or ';'))
                    i++;
                continue;
            }

            sb.Append(text[i]);
        }

        return sb.ToString();
    }

    private static bool IsCliModelNoiseLine(string line) =>
        line.StartsWith("WARNING:", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("Warning:", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("Error:", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("note:", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("Caused by:", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("at ", StringComparison.OrdinalIgnoreCase)
        || line.StartsWith("+ ", StringComparison.Ordinal)
        || line.StartsWith("- -", StringComparison.Ordinal)
        || line.StartsWith("===", StringComparison.Ordinal)
        || line.StartsWith("---", StringComparison.Ordinal)
        || line[0] is '─' or '═' or '┌' or '└' or '│' or '├' or '┘' or '┐';

    private static bool IsValidCliModelToken(string token)
    {
        if (token.Length < 2
            || token.Contains('"')
            || token.Contains('\'')
            || token.EndsWith(':'))
        {
            return false;
        }

        var hasLetter = false;
        foreach (var ch in token)
        {
            if (char.IsLetter(ch))
                hasLetter = true;
            else if (!char.IsDigit(ch) && ch is not ('-' or '_' or '.' or '/' or ':' or '@'))
                return false;
        }

        return hasLetter;
    }

    private static bool IsCliModelHeaderWord(string token) =>
        token.ToLowerInvariant() is
            "model" or "models" or "name" or "slug" or "id" or "provider"
            or "available" or "default" or "description" or "status";

    private static string ExtractDelimitedJson(string raw, char openChar, char closeChar, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var cleaned = StripMarkdownFences(raw);

        // Scan for the first balanced, string-aware JSON value. First-bracket to
        // last-bracket slicing produced invalid JSON whenever the surrounding prose
        // contained brackets of its own.
        for (var start = 0; start < cleaned.Length; start++)
        {
            if (cleaned[start] != openChar)
                continue;

            var end = FindBalancedEnd(cleaned, start, openChar, closeChar);
            if (end >= 0)
                return cleaned[start..(end + 1)];
        }

        return cleaned.Length == 0 ? fallback : cleaned;
    }

    private static int FindBalancedEnd(string text, int start, char openChar, char closeChar)
    {
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < text.Length; i++)
        {
            var ch = text[i];
            if (inString)
            {
                if (escaped)
                    escaped = false;
                else if (ch == '\\')
                    escaped = true;
                else if (ch == '"')
                    inString = false;
                continue;
            }

            if (ch == '"')
            {
                inString = true;
            }
            else if (ch == openChar)
            {
                depth++;
            }
            else if (ch == closeChar)
            {
                depth--;
                if (depth == 0)
                    return i;
                if (depth < 0)
                    return -1;
            }
        }

        return -1;
    }

    private static string StripMarkdownFences(string raw)
    {
        var text = raw.Trim();
        if (!text.StartsWith("```", StringComparison.Ordinal))
            return text;

        var firstNewline = text.IndexOf('\n');
        if (firstNewline >= 0)
            text = text[(firstNewline + 1)..];
        else
            text = text[3..];

        var lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
        if (lastFence >= 0)
            text = text[..lastFence];

        return text.Trim();
    }

    private static string? ExtractTextEventPayload(JsonElement root)
    {
        if (root.TryGetProperty("part", out var part) && part.ValueKind == JsonValueKind.Object)
        {
            var partText = TryGetString(part, "text") ?? TryGetString(part, "content");
            if (partText is not null)
                return partText;
        }

        return TryGetString(root, "text") ?? TryGetString(root, "content");
    }

    private static string? ExtractErrorEventMessage(JsonElement root)
    {
        if (root.TryGetProperty("error", out var error))
        {
            if (error.ValueKind == JsonValueKind.String)
                return error.GetString();

            if (error.ValueKind == JsonValueKind.Object)
            {
                var direct = TryGetString(error, "message");
                if (!string.IsNullOrWhiteSpace(direct))
                    return direct;

                if (error.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                    return TryGetString(data, "message");
            }
        }

        return TryGetString(root, "message");
    }

    private static string? TryParseAntigravityEnvelope(string json)
    {
        if (!json.StartsWith('{'))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            foreach (var key in new[] { "response", "text", "delta", "content", "result" })
            {
                var val = TryGetString(root, key);
                if (!string.IsNullOrWhiteSpace(val))
                    return val.Trim();
            }

            if (root.TryGetProperty("part", out var part) && part.ValueKind == JsonValueKind.Object)
            {
                var partText = TryGetString(part, "text");
                if (!string.IsNullOrWhiteSpace(partText))
                    return partText.Trim();
            }

            if (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
            {
                var content = TryGetString(msg, "content");
                if (!string.IsNullOrWhiteSpace(content))
                    return content.Trim();
            }
        }
        catch (JsonException ex)
        {
            Trace.TraceInformation($"Unable to parse Antigravity JSON envelope: {ex.Message}");
        }

        return null;
    }

    private static string? TryGetString(JsonElement obj, string propertyName) =>
        obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}

/// <summary>
/// OpenAI-compatible HTTP <c>/chat/completions</c> implementation of <see cref="ILlmCompletionClient"/>.
/// </summary>
public sealed class OpenAiCompatibleLlmClient(HttpClient http, Func<LlmProviderSettings> getSettings)
    : ILlmCompletionClient
{
    /// <summary>
    /// Creates an HTTP LLM client from fixed endpoint settings.
    /// </summary>
    public OpenAiCompatibleLlmClient(HttpClient http, string baseUrl, string apiKey, string model)
        : this(http, () => new LlmProviderSettings(LlmProviderKind.OpenAiCompatible, baseUrl, apiKey, model))
    {
    }

    /// <inheritdoc />
    public async Task<string> CompleteAsync(
        string systemPrompt,
        string userPrompt,
        double temperature = 0.7,
        CancellationToken ct = default)
    {
        var settings = getSettings();
        var req = new
        {
            model = settings.Model,
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userPrompt },
            },
            temperature,
        };

        using var msg = new HttpRequestMessage(HttpMethod.Post, settings.BaseUrl.TrimEnd('/') + "/chat/completions");
        msg.Content = JsonContent.Create(req);
        if (!string.IsNullOrEmpty(settings.ApiKey))
            msg.Headers.Add("Authorization", "Bearer " + settings.ApiKey);

        using var res = await http.SendAsync(msg, ct);
        res.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return doc.RootElement
            .GetProperty("choices")[0]
            .GetProperty("message")
            .GetProperty("content")
            .GetString() ?? "";
    }
}
