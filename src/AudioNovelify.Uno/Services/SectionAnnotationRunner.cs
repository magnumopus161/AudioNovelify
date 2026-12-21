using AudioNovelify.AnnotationStudio;
using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.UI;

namespace AudioNovelify.Uno.Services;

/// <summary>Outcome of one section annotation: chunks, scene cue, model summary.</summary>
public sealed record SectionAnnotationResult(
    IReadOnlyList<ScriptChunk> Chunks,
    SceneCue? Cue,
    string Summary);

/// <summary>Result of a full book annotation run.</summary>
public sealed record AnnotationRunResult(
    IReadOnlyList<ScriptChunk> Chunks,
    IReadOnlyList<SceneCueRecord> Cues,
    int SectionCount,
    int FailedSectionCount,
    bool UsedSingleShotFallback);

/// <summary>Progress report for the UI ("Scene 4 of 32").</summary>
public sealed record AnnotationProgress(int Done, int Total);

/// <summary>
/// Per-section annotation flow (replaces whole-book single-shot prompting):
/// NovelSectionSplitter -> AnnotationPromptBuilder -> one LlmGateway.CompleteAsync
/// per section -> TryParseAnnotation (defensive) -> PunctuationPauser pause prefill
/// -> SceneSummaryAccumulator carried across sections -> scene cues for the sidecar.
/// A catastrophic section failure retries once, then falls back to one neutral
/// unannotated chunk; if every section fails the caller can fall back to the
/// legacy single-shot <see cref="LlmScriptAnnotator"/> path.
/// </summary>
public sealed class SectionAnnotationRunner(ILlmCompletionClient client)
{
    /// <summary>
    /// Test seam: builds the prompt for one section. Defaults to the production
    /// implementation; tests can substitute a canned prompt.
    /// </summary>
    internal Func<NovelSection, string, string?, SceneSummaryAccumulator, string> PromptBuilder { get; private set; } = BuildSectionPrompt;

    /// <summary>Fallback chunk text when a section fails parsing twice.</summary>
    public const string FallbackChunkText = "[annotation unavailable for this scene]";

    private readonly ILlmCompletionClient _client = client;

    public SectionAnnotationRunner WithPromptBuilder(
        Func<NovelSection, string, string?, SceneSummaryAccumulator, string> promptBuilder)
    {
        PromptBuilder = promptBuilder;
        return this;
    }

    /// <summary>
    /// Runs the per-section flow over <paramref name="bookText"/>. Never throws for
    /// per-section parse failures (only cancellation and transport errors escape).
    /// </summary>
    public async Task<AnnotationRunResult> AnnotateAsync(
        string bookText,
        string systemPrompt,
        string? customPromptPreamble = null,
        Action<AnnotationProgress>? onProgress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(bookText))
            throw new ArgumentException("Book text is required.", nameof(bookText));

        var sections = NovelSectionSplitter.Split(bookText);
        var acc = new SceneSummaryAccumulator();
        var chunks = new List<ScriptChunk>();
        var cues = new List<SceneCueRecord>();
        var failedSections = 0;
        var id = 0;

        for (var i = 0; i < sections.Count; i++)
        {
            var section = sections[i];
            onProgress?.Invoke(new AnnotationProgress(i + 1, sections.Count));

            var (ann, ok) = await AnnotateSectionAsync(
                section, systemPrompt, customPromptPreamble, acc, ct);

            if (!ok)
                failedSections++;

            // Sliding window survives one bad scene: absorb the fallback too so
            // the next prompt still has a summary to carry forward.
            acc.Absorb(ann, sceneTextFallback: section.Text);

            foreach (var c in ann.Chunks)
            {
                chunks.Add(new ScriptChunk(
                    id++,
                    c.Speaker,
                    c.Text,
                    Emotion.Normalize(c.Emotion) ?? "neutral",
                    c.Intensity,
                    c.Instruct,
                    "pending",
                    c.PauseMs ?? PunctuationPauser.ComputePauseAfterMs(c.Text, c.Emotion)));
            }

            if (SceneCueInference.FromAnnotation(ann) is { } cue)
            {
                cues.Add(new SceneCueRecord(
                    cue.SectionIndex, cue.Mood, cue.Ambience, cue.Location,
                    cue.Characters, cue.ImagePromptHint));
            }
        }

        return new AnnotationRunResult(chunks, cues, sections.Count, failedSections, false);
    }

    /// <summary>
    /// Annotates one section: build prompt, call the LLM, parse defensively.
    /// On parse failure retries once; on second failure returns a neutral
    /// fallback annotation. Second return value is false when the fallback was used.
    /// </summary>
    private async Task<(SceneAnnotation Annotation, bool Succeeded)> AnnotateSectionAsync(
        NovelSection section,
        string systemPrompt,
        string? customPromptPreamble,
        SceneSummaryAccumulator acc,
        CancellationToken ct)
    {
        var userPrompt = PromptBuilder(section, systemPrompt, customPromptPreamble, acc);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var raw = await _client.CompleteAsync(systemPrompt, userPrompt, temperature: 0.7, ct);
            try
            {
                return (AnnotationPromptBuilder.TryParse(raw, section.Index), true);
            }
            catch (InvalidOperationException)
            {
                // Malformed model output: retry once, then degrade this scene only.
            }
        }

        return (FallbackAnnotation(section), false);
    }

    /// <summary>
    /// Builds the per-section user prompt. The custom prompt template (user's
    /// AnnotatePromptPath) is prepended as a style preamble; the JSON contract
    /// stays because the parser validates it.
    /// </summary>
    internal static string BuildSectionPrompt(
        NovelSection section,
        string systemPrompt,
        string? customPromptPreamble,
        SceneSummaryAccumulator acc)
    {
        var prompt = AnnotationPromptBuilder.BuildUserPrompt(
            section.Text,
            previousSceneSummary: acc.PreviousSceneSummary,
            storySoFar: acc.StorySoFar,
            knownCharacters: acc.KnownCharacters);

        var preamble = string.IsNullOrWhiteSpace(customPromptPreamble)
            ? null
            : customPromptPreamble.Trim();

        return preamble is null
            ? prompt
            : preamble + "\n\n" + prompt;
    }

    /// <summary>
    /// One neutral NARRATOR chunk carrying the section text, with no summary and
    /// no scene block, so the sliding window and downstream rendering survive a
    /// scene the model could not annotate.
    /// </summary>
    internal static SceneAnnotation FallbackAnnotation(NovelSection section) =>
        new(
            section.Index,
            [new SceneChunk("NARRATOR", FallbackChunkText, "neutral", 0.5, "", null, null)],
            Scene: null,
            Summary: "");
}