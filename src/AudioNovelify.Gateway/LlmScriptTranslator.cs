using AudioNovelify.Core;
using System.Text;
using System.Text.Json;

namespace AudioNovelify.Gateway;

/// <summary>
/// One translated output row: the new <see cref="ScriptChunk"/> plus the persisted-row
/// fields the UI/Infrastructure layers use when saving it (M3 i18n).
/// </summary>
public sealed record TranslatedRow(
    ScriptChunk Chunk,
    string? Lang,
    int TranslationOf);

/// <summary>
/// A source-language character name or variant that survived translation, with the
/// chunk it was found in (M3 i18n stray-name check).
/// </summary>
public sealed record StrayNameOccurrence(
    int ChunkId,
    string? Speaker,
    string Term,
    string Text);

/// <summary>
/// Translates annotated script chunks section-by-section via an LLM, guided by a
/// <see cref="CharacterBible"/> (fixed character names, glossary, honorific policy).
/// Emotion, intensity, and instruct fields pass through untouched; only text changes.
/// </summary>
public sealed class LlmScriptTranslator
{
    /// <summary>How many chunks go into one translation request.</summary>
    public const int DefaultSectionSize = 12;

    /// <summary>Per-request timeout so a hung provider cannot stall a whole book.</summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(3);

    /// <summary>Total attempts per section: the initial call plus one retry.</summary>
    private const int MaxAttempts = 2;

    private const string DefaultSystemPrompt =
        "You are a professional literary translator for audiobook scripts. "
        + "Translate dialogue and narration faithfully and idiomatically into the target language. "
        + "Keep the meaning, tone, and register of each line. "
        + "Reply with a JSON array of {\"text\"} objects only, one per input line, in the same order.";

    private readonly ILlmCompletionClient _client;
    private readonly string _systemPrompt;
    private readonly int _sectionSize;

    public LlmScriptTranslator(
        ILlmCompletionClient client,
        string? systemPrompt = null,
        int sectionSize = DefaultSectionSize)
    {
        _client = client;
        _sectionSize = sectionSize > 0 ? sectionSize : DefaultSectionSize;
        _systemPrompt = string.IsNullOrWhiteSpace(systemPrompt) ? DefaultSystemPrompt : systemPrompt;
    }

    /// <summary>
    /// Translates <paramref name="chunks"/> into <paramref name="targetLanguage"/>.
    /// Each output chunk keeps its source id, speaker (mapped through the bible when one
    /// exists), emotion, intensity, instruct, and pause; <see cref="ScriptChunk.Lang"/> is
    /// set to the target language and <see cref="ScriptChunk.TranslationOf"/> to the source
    /// id. Throws <see cref="InvalidOperationException"/> when a section's output line count
    /// does not match its input after one retry.
    /// </summary>
    public async Task<IReadOnlyList<TranslatedRow>> TranslateAsync(
        IReadOnlyList<ScriptChunk> chunks,
        CharacterBible bible,
        string targetLanguage,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(bible);

        if (string.IsNullOrWhiteSpace(targetLanguage))
            throw new ArgumentException("Target language must be a non-empty tag.", nameof(targetLanguage));

        var results = new List<TranslatedRow>();
        for (var start = 0; start < chunks.Count; start += _sectionSize)
        {
            var section = chunks.Skip(start).Take(_sectionSize).ToList();
            var translated = await TranslateSectionAsync(section, bible, targetLanguage, ct).ConfigureAwait(false);
            results.AddRange(translated);
        }

        return results;
    }

    /// <summary>
    /// Scans translated chunks for source-language character names (canonical names plus
    /// forbidden variants from the bible) that leaked through the translation.
    /// </summary>
    public IReadOnlyList<StrayNameOccurrence> FindStraySourceNames(
        IReadOnlyList<TranslatedRow> translated,
        CharacterBible bible)
    {
        ArgumentNullException.ThrowIfNull(translated);
        ArgumentNullException.ThrowIfNull(bible);

        var occurrences = new List<StrayNameOccurrence>();
        foreach (var row in translated)
        {
            var text = row.Chunk.Text ?? string.Empty;
            if (text.Length == 0)
                continue;

            foreach (var character in bible.Characters)
            {
                if (string.IsNullOrWhiteSpace(character.Name) || string.IsNullOrWhiteSpace(character.TargetName))
                    continue;

                var forms = bible.SourceFormsFor(character.Name);
                foreach (var form in forms)
                {
                    if (text.Contains(form, StringComparison.Ordinal))
                    {
                        occurrences.Add(new StrayNameOccurrence(
                            row.Chunk.Id, row.Chunk.Speaker, form, text));
                    }
                }
            }
        }

        return occurrences;
    }

    private async Task<IReadOnlyList<TranslatedRow>> TranslateSectionAsync(
        IReadOnlyList<ScriptChunk> section,
        CharacterBible bible,
        string targetLanguage,
        CancellationToken ct)
    {
        var lastError = "unknown error";
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(RequestTimeout);

            string content;
            try
            {
                content = await _client.CompleteAsync(
                    _systemPrompt,
                    BuildUserPrompt(section, bible, targetLanguage, attempt),
                    temperature: 0.3,
                    linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                lastError = $"translation request timed out after {RequestTimeout.TotalMinutes:0} minutes";
                continue;
            }

            var translated = TryParseSection(content, section, bible, targetLanguage, out var parseError);
            if (translated is not null)
                return translated;

            lastError = parseError ?? "unknown parse error";
        }

        throw new InvalidOperationException(
            $"Translation of section starting at chunk {section[0].Id} failed after {MaxAttempts} attempts ({lastError}).");
    }

    private static IReadOnlyList<TranslatedRow>? TryParseSection(
        string content,
        IReadOnlyList<ScriptChunk> section,
        CharacterBible bible,
        string targetLanguage,
        out string? error)
    {
        error = null;
        var json = LlmJsonHelper.ExtractJsonArray(content);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            error = $"LLM response was not valid JSON ({ex.Message}). Raw snippet: {Snippet(json)}";
            return null;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                error = $"LLM response was not a JSON array. Raw snippet: {Snippet(json)}";
                return null;
            }

            var elements = doc.RootElement.EnumerateArray().ToList();
            if (elements.Count != section.Count)
            {
                error = $"expected {section.Count} translated lines but received {elements.Count}";
                return null;
            }

            var rows = new List<TranslatedRow>(section.Count);
            for (var i = 0; i < section.Count; i++)
            {
                var source = section[i];
                var el = elements[i];
                if (el.ValueKind != JsonValueKind.Object
                    || !el.TryGetProperty("text", out var textEl)
                    || textEl.GetString() is not { } translatedText)
                {
                    error = $"element {i} was missing a string \"text\" property";
                    return null;
                }

                rows.Add(new TranslatedRow(
                    new ScriptChunk(
                        source.Id,
                        MapSpeaker(source.Speaker, bible),
                        translatedText,
                        source.Emotion,
                        source.Intensity,
                        source.Instruct,
                        source.Status,
                        source.PauseAfterMs,
                        targetLanguage,
                        source.Id),
                    targetLanguage,
                    source.Id));
            }

            return rows;
        }
    }

    private static string MapSpeaker(string speaker, CharacterBible bible) =>
        bible.LookupTargetName(speaker) ?? speaker;

    private static string BuildUserPrompt(
        IReadOnlyList<ScriptChunk> section,
        CharacterBible bible,
        string targetLanguage,
        int attempt)
    {
        var sb = new StringBuilder();
        sb.Append("Translate the following script lines to ").Append(targetLanguage).Append(".\n\n");

        var mappings = bible.Characters
            .Where(c => !string.IsNullOrWhiteSpace(c.Name) && !string.IsNullOrWhiteSpace(c.TargetName))
            .ToList();
        if (mappings.Count > 0)
        {
            sb.Append("Character name mappings (use the target rendering exactly):\n");
            foreach (var c in mappings)
            {
                sb.Append("- ").Append(c.Name).Append(" -> ").Append(c.TargetName);
                if (c.ForbiddenVariants.Count > 0)
                    sb.Append(" (never emit: ").Append(string.Join(", ", c.ForbiddenVariants)).Append(')');
                sb.Append('\n');
            }

            sb.Append('\n');
        }

        if (bible.Glossary.Count > 0)
        {
            sb.Append("Glossary (translate these terms exactly as given):\n");
            foreach (var g in bible.Glossary)
                sb.Append("- ").Append(g.Term).Append(" -> ").Append(g.Translation).Append('\n');

            sb.Append('\n');
        }

        sb.Append("Honorific policy: ").Append(bible.Honorifics).Append('\n');

        if (!string.IsNullOrWhiteSpace(bible.StyleNotes))
        {
            sb.Append("Style notes: ").Append(bible.StyleNotes.Trim()).Append('\n');
        }

        sb.Append("\nInput lines (JSON array of {\"id\",\"speaker\",\"text\"}):\n");
        sb.Append(JsonSerializer.Serialize(section.Select(c => new
        {
            id = c.Id,
            speaker = c.Speaker,
            text = c.Text,
        }), new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }));

        if (attempt > 1)
        {
            sb.Append("\n\nIMPORTANT: your previous reply had the wrong number of lines. ")
                .Append("Reply with exactly ").Append(section.Count)
                .Append(" JSON array elements, one per input line, in the same order. No prose.");
        }

        return sb.ToString();
    }

    private static string Snippet(string text, int max = 200)
    {
        var trimmed = (text ?? string.Empty).Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max] + "...";
    }
}