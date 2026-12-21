using System.Text;
using System.Text.Json;

namespace AudioNovelify.AnnotationStudio;

/// <summary>
/// One annotated dialogue chunk as requested from the LLM for a single scene.
/// Mirrors <c>ScriptChunk</c> plus pause hint, scene metadata, and scene summary.
/// </summary>
public sealed record SceneChunk(
    string Speaker,
    string Text,
    string Emotion,
    double Intensity,
    string Instruct,
    int? PauseMs,
    SceneMeta? Scene);

/// <summary>Scene-level metadata carried alongside the chunks of one section.</summary>
public sealed record SceneMeta(
    string Mood,
    string Ambience,
    string Location,
    IReadOnlyList<string> Characters,
    string? ImagePromptHint);

/// <summary>Full parsed response for one annotated section.</summary>
public sealed record SceneAnnotation(
    int SectionIndex,
    IReadOnlyList<SceneChunk> Chunks,
    SceneMeta? Scene,
    string Summary);

/// <summary>
/// Builds the per-scene user prompt and parses/validates the model's JSON response.
/// Pure and testable: no HTTP, no LLM.
/// </summary>
public static class AnnotationPromptBuilder
{
    public const string DefaultSystemPrompt =
        "You annotate audiobook scripts. Split the given scene text into JSON: one object per "
        + "spoken chunk with fields speaker, text, emotion (one of: neutral, happy, sad, angry, "
        + "fear, surprise, disgust, shame, hope, tense, tender, mocking), intensity (0-1), "
        + "instruct (short delivery direction). Also return the scene metadata object and a 2-3 "
        + "sentence summary of what happened. Respond with ONLY one JSON object, no commentary.";

    public const string JsonContract =
        """
        {
          "chunks": [
            {
              "speaker": "NARRATOR",
              "text": "the spoken line",
              "emotion": "tense",
              "intensity": 0.7,
              "instruct": "low, urgent",
              "pause_ms": 450
            }
          ],
          "scene": {
            "mood": "tense",
            "ambience": "rain on metal",
            "location": "school rooftop",
            "characters": ["Minh", "Lan"],
            "image_prompt": "optional visual hint"
          },
          "summary": "what happened in this scene, 2-3 sentences"
        }
        """;

    /// <summary>
    /// Builds the user prompt for one section: optional rolling story state, optional
    /// previous-scene summary, known characters, optional series context (M3), and the
    /// section text.
    /// </summary>
    /// <remarks>
    /// <paramref name="seriesContext"/> is folded into the same slots as the explicit
    /// parameters: its <c>StorySoFar</c> and <c>KnownCharacters</c> act as defaults
    /// (explicit non-empty values win), and its pronunciation dictionary is appended as
    /// its own section so the model keeps names and pronunciation stable across volumes.
    /// Null context (the default) keeps existing behavior byte-identical.
    /// </remarks>
    public static string BuildUserPrompt(
        string sectionText,
        string? previousSceneSummary = null,
        string? storySoFar = null,
        IReadOnlySet<string>? knownCharacters = null,
        SeriesContext? seriesContext = null)
    {
        ArgumentNullException.ThrowIfNull(sectionText);

        // Fold series context into the slot values: explicit non-empty arguments win,
        // otherwise the series context supplies the default.
        storySoFar = !string.IsNullOrWhiteSpace(storySoFar)
            ? storySoFar
            : seriesContext?.StorySoFar;
        knownCharacters = knownCharacters is { Count: > 0 }
            ? knownCharacters
            : seriesContext?.KnownCharacters;

        var sb = new StringBuilder();
        sb.Append("Annotate the following scene as a JSON object.\n");
        sb.Append("JSON CONTRACT (respond with exactly this shape):\n");
        sb.Append(JsonContract);
        sb.Append('\n');

        if (!string.IsNullOrWhiteSpace(storySoFar))
        {
            sb.Append("\nSTORY SO FAR:\n");
            sb.Append(storySoFar.Trim());
            sb.Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(previousSceneSummary))
        {
            sb.Append("\nPREVIOUS SCENE SUMMARY:\n");
            sb.Append(previousSceneSummary.Trim());
            sb.Append('\n');
        }

        if (knownCharacters is { Count: > 0 })
        {
            sb.Append("\nKNOWN CHARACTERS (reuse these exact speaker names):\n");
            // OrdinalIgnoreCase comparer throws on culture-invariant comparison
            // of accented names, so sort with an explicit comparer instead.
            sb.Append(string.Join(", ", knownCharacters
                .OrderBy(n => n, StringComparer.Create(
                    System.Globalization.CultureInfo.InvariantCulture, true))));
            sb.Append('\n');
        }

        if (seriesContext?.Pronunciations is { Count: > 0 })
        {
            sb.Append("\nPRONUNCIATION DICTIONARY (stable pronunciation for these names):\n");
            foreach (var entry in seriesContext.Pronunciations
                .OrderBy(kv => kv.Key, StringComparer.Create(
                    System.Globalization.CultureInfo.InvariantCulture, true)))
                sb.Append($"{entry.Key}: {entry.Value}\n");
        }

        sb.Append("\nSCENE TEXT:\n");
        sb.Append(sectionText.Trim());
        return sb.ToString();
    }

    /// <summary>
    /// Parses and validates a model response for one section. Defensive throughout:
    /// every property read uses TryGetProperty, malformed elements fall back to
    /// safe defaults instead of throwing, and only a response with no usable JSON
    /// at all fails — with a snippet of the raw output for diagnosis.
    /// </summary>
    public static SceneAnnotation TryParse(string rawResponse, int sectionIndex)
    {
        ArgumentNullException.ThrowIfNull(rawResponse);

        var json = ExtractJson(rawResponse);
        if (!json.StartsWith('{'))
        {
            throw new InvalidOperationException(
                $"Annotation response for section {sectionIndex} contained no JSON object. Raw snippet: {Snippet(rawResponse)}");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Annotation response for section {sectionIndex} was not valid JSON ({ex.Message}). Raw snippet: {Snippet(rawResponse)}",
                ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidOperationException(
                    $"Annotation response for section {sectionIndex} was not a JSON object. Raw snippet: {Snippet(rawResponse)}");
            }

            var chunks = new List<SceneChunk>();
            if (root.TryGetProperty("chunks", out var chunksEl) && chunksEl.ValueKind == JsonValueKind.Array)
            {
                var id = 0;
                foreach (var el in chunksEl.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object)
                        continue;

                    var text = GetString(el, "text");
                    if (string.IsNullOrWhiteSpace(text))
                        continue; // skip elements without spoken text

                    var speaker = GetString(el, "speaker");
                    var emotion = GetString(el, "emotion");
                    var intensity = el.TryGetProperty("intensity", out var n)
                        && n.ValueKind == JsonValueKind.Number
                        && n.TryGetDouble(out var nd)
                        ? Math.Clamp(nd, 0.0, 1.0)
                        : 0.5;

                    chunks.Add(new SceneChunk(
                        string.IsNullOrWhiteSpace(speaker) ? "NARRATOR" : speaker.Trim(),
                        text,
                        string.IsNullOrWhiteSpace(emotion) ? "neutral" : emotion.Trim().ToLowerInvariant(),
                        intensity,
                        GetString(el, "instruct") ?? "",
                        el.TryGetProperty("pause_ms", out var p)
                            && p.ValueKind == JsonValueKind.Number
                            && p.TryGetInt32(out var pm) && pm >= 0
                            ? pm
                            : null,
                        null));
                    _ = id;
                }
            }

            SceneMeta? scene = null;
            if (root.TryGetProperty("scene", out var sceneEl) && sceneEl.ValueKind == JsonValueKind.Object)
            {
                var characters = new List<string>();
                if (sceneEl.TryGetProperty("characters", out var charsEl) && charsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in charsEl.EnumerateArray())
                    {
                        var name = c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(name))
                            characters.Add(name!.Trim());
                    }
                }

                scene = new SceneMeta(
                    GetString(sceneEl, "mood") ?? "",
                    GetString(sceneEl, "ambience") ?? "",
                    GetString(sceneEl, "location") ?? "",
                    characters,
                    GetString(sceneEl, "image_prompt"));
            }

            var summary = GetString(root, "summary") ?? "";

            if (chunks.Count == 0 && string.IsNullOrWhiteSpace(summary) && scene is null)
            {
                throw new InvalidOperationException(
                    $"Annotation response for section {sectionIndex} had no chunks, scene, or summary. Raw snippet: {Snippet(rawResponse)}");
            }

            return new SceneAnnotation(sectionIndex, chunks, scene, summary);
        }
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static string Snippet(string text, int max = 200)
    {
        var trimmed = (text ?? "").Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max] + "...";
    }

    /// <summary>
    /// Extracts the first balanced JSON object from raw model output, skipping
    /// markdown fences and bracketed commentary prose before the payload.
    /// </summary>
    internal static string ExtractJson(string raw)
    {
        var text = (raw ?? "").Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            var firstNewline = text.IndexOf('\n');
            if (firstNewline >= 0)
                text = text[(firstNewline + 1)..];
            var lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (lastFence > 0)
                text = text[..lastFence];
            text = text.Trim();
        }

        var depth = 0;
        var inString = false;
        var escaped = false;
        var start = -1;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (start < 0)
            {
                if (ch == '{')
                {
                    start = i;
                    depth = 1;
                }

                continue;
            }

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
                inString = true;
            else if (ch == '{')
                depth++;
            else if (ch == '}')
            {
                depth--;
                if (depth == 0)
                    return text[start..(i + 1)];
            }
        }

        return start >= 0 ? text[start..] : text;
    }
}