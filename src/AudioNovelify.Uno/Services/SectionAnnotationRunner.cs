using System.Runtime.CompilerServices;
using System.Text;
using AudioNovelify.AnnotationStudio;
using AudioNovelify.AnnotationStudio.Parsing;
using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.UI;

namespace AudioNovelify.Uno.Services;

/// <summary>Outcome of one section annotation: chunks, scene cue, model summary.</summary>
public sealed record SectionAnnotationResult(
    IReadOnlyList<ScriptChunk> Chunks,
    SceneCue? Cue,
    string Summary);

/// <summary>
/// Attribution stats for one annotation run: how many lines the deterministic
/// parser settled outright versus how many were escalated to the LLM for a
/// speaker correction. Zeroed when the run used the full-LLM fallback path.
/// </summary>
public sealed record AnnotationAttributionStats(
    int DeterministicLineCount,
    int EscalatedLineCount,
    int LlmCallCount)
{
    /// <summary>Long lines the deduper saw repeated within a section. Reported, never removed.</summary>
    public int PossibleDuplicateLineCount { get; init; }

    public int TotalLineCount => DeterministicLineCount + EscalatedLineCount;

    /// <summary>True when attribution-first routing was used for this run.</summary>
    public bool UsedDeterministicRouting => TotalLineCount > 0;

    /// <summary>One-line status note for the UI/log ("Attribution: 42 deterministic, 8 LLM").</summary>
    public string ToStatusNote() =>
        $"Attribution: {DeterministicLineCount} deterministic, {EscalatedLineCount} escalated to LLM ({LlmCallCount} call(s))."
        + (PossibleDuplicateLineCount > 0
            ? $" {PossibleDuplicateLineCount} possible duplicate line(s): check the source text."
            : "");
}

/// <summary>Result of a full book annotation run.</summary>
public sealed record AnnotationRunResult(
    IReadOnlyList<ScriptChunk> Chunks,
    IReadOnlyList<SceneCueRecord> Cues,
    int SectionCount,
    int FailedSectionCount,
    bool UsedSingleShotFallback)
{
    /// <summary>Attribution routing stats for this run (zeroed on the fallback path).</summary>
    public AnnotationAttributionStats Stats { get; init; } = new(0, 0, 0);
}

/// <summary>Progress report for the UI ("Scene 4 of 32").</summary>
public sealed record AnnotationProgress(int Done, int Total);

/// <summary>
/// Result of one annotation run plus the final sliding-window state: callers that
/// persist series memory (M3) or continue an existing accumulator can reuse the
/// exact state instead of re-deriving it from the chunks.
/// </summary>
public sealed record AnnotationRunState(
    AnnotationRunResult Result,
    SceneSummaryAccumulator Accumulator);

/// <summary>
/// Per-section annotation flow (replaces whole-book single-shot prompting):
/// NovelSectionSplitter -> deterministic parser (M1 attribution-first) ->
/// one LlmGateway.CompleteAsync per section carrying only the needs-llm subset
/// -> TryParseAnnotation (defensive) -> PunctuationPauser pause prefill
/// -> SceneSummaryAccumulator carried across sections -> scene cues for the sidecar.
/// A catastrophic section failure retries once, then falls back to the plain
/// deterministic chunks (or one neutral unannotated chunk on the full-LLM path);
/// if every section fails the caller can fall back to the legacy single-shot
/// <see cref="LlmScriptAnnotator"/> path.
/// </summary>
public sealed class SectionAnnotationRunner(ILlmCompletionClient client)
{
    /// <summary>
    /// Test seam: builds the prompt for one section. Defaults to the production
    /// implementation; tests can substitute a canned prompt.
    /// </summary>
    internal Func<NovelSection, string, string?, SceneSummaryAccumulator, string> PromptBuilder { get; private set; } = BuildSectionPrompt;

    /// <summary>
    /// Test seam: runs the deterministic parse for one section. Defaults to
    /// <see cref="DeterministicParse"/>; tests can substitute fake parser
    /// results to exercise the escalation gate routing without real prose.
    /// </summary>
    internal Func<NovelSection, IReadOnlyList<ParsedLine>> Parser { get; private set; } = DeterministicParse;

    /// <summary>Fallback chunk text when a full-LLM section fails parsing twice.</summary>
    public const string FallbackChunkText = "[annotation unavailable for this scene]";

    private readonly ILlmCompletionClient _client = client;

    // Shorter repeats ("Yes.", "What?") are ordinary dialogue.
    private const int MinDuplicateLength = 40;

    // One in-memory cache per LLM client, so it outlives the per-run runner.
    private static readonly ConditionalWeakTable<ILlmCompletionClient, AnnotationCache> Caches = new();

    /// <summary>
    /// One LLM call plus parse, served from the content-addressed cache when the
    /// same prompts and model were answered before. Only accepted replies are
    /// cached, so a malformed one is retried against the model.
    /// </summary>
    private async Task<SceneAnnotation?> CompleteAndParseAsync(
        string systemPrompt,
        string userPrompt,
        int sectionIndex,
        Func<SceneAnnotation, bool> accept,
        CancellationToken ct)
    {
        var cache = Caches.GetValue(_client, _ => new AnnotationCache());
        var key = new AnnotationCacheKey(
            systemPrompt + "\u001f" + userPrompt,
            sectionIndex,
            (_client as LlmGateway)?.ModelIdentity ?? "");

        var cached = cache.TryGet(key, out var raw);
        if (!cached)
            raw = await _client.CompleteAsync(systemPrompt, userPrompt, temperature: 0.7, ct);

        try
        {
            var annotation = AnnotationPromptBuilder.TryParse(raw, sectionIndex);
            if (!accept(annotation))
                return null;
            if (!cached)
                cache.Set(key, raw);
            return annotation;
        }
        catch (InvalidOperationException)
        {
            return null; // Malformed model output: the caller retries, then degrades.
        }
    }

    public SectionAnnotationRunner WithPromptBuilder(
        Func<NovelSection, string, string?, SceneSummaryAccumulator, string> promptBuilder)
    {
        PromptBuilder = promptBuilder;
        return this;
    }

    public SectionAnnotationRunner WithParser(
        Func<NovelSection, IReadOnlyList<ParsedLine>> parser)
    {
        Parser = parser;
        return this;
    }

    /// <summary>
    /// Deterministic parse for one section: typed lines with cast resolution.
    /// The cast is intentionally empty in v1 (the character profile's alias
    /// dictionary is not plumbed to the runner yet); names stay verbatim.
    /// </summary>
    internal static IReadOnlyList<ParsedLine> DeterministicParse(NovelSection section) =>
        new LineTyper().Parse(section.Text);

    /// <summary>
    /// Runs the per-section flow with attribution-first routing (default):
    /// the deterministic parser settles confident lines outright and only the
    /// needs-llm subset is sent to the LLM.
    /// </summary>
    public Task<AnnotationRunResult> AnnotateAsync(
        string bookText,
        string systemPrompt,
        string? customPromptPreamble = null,
        Action<AnnotationProgress>? onProgress = null,
        CancellationToken ct = default) =>
        AnnotateAsync(bookText, systemPrompt, customPromptPreamble, onProgress, useFullLlm: false, ct);

    /// <summary>
    /// Convenience overload for callers that only set the full-LLM fallback flag
    /// (the deterministic-first path needs no preamble).
    /// </summary>
    public Task<AnnotationRunResult> AnnotateAsync(
        string bookText,
        string systemPrompt,
        Action<AnnotationProgress>? onProgress,
        bool useFullLlm,
        CancellationToken ct = default) =>
        AnnotateAsync(bookText, systemPrompt, null, onProgress, useFullLlm, ct);

    /// <summary>
    /// Runs the per-section flow over <paramref name="bookText"/>. Never throws for
    /// per-section parse failures (only cancellation and transport errors escape).
    /// When <paramref name="useFullLlm"/> is true, the legacy full-section LLM
    /// annotation runs instead of the deterministic-first path (config fallback,
    /// <c>UseFullLlmAnnotation</c>). The final accumulator is exposed through the
    /// <see cref="AnnotationRunState.Accumulator"/> overload for series memory.
    /// </summary>
    public async Task<AnnotationRunResult> AnnotateAsync(
        string bookText,
        string systemPrompt,
        string? customPromptPreamble,
        Action<AnnotationProgress>? onProgress,
        bool useFullLlm,
        CancellationToken ct = default)
    {
        var state = await AnnotateCoreAsync(
            bookText, systemPrompt, customPromptPreamble, onProgress, useFullLlm, null, ct);
        return state.Result;
    }

    /// <summary>
    /// Runs the per-section flow, additionally returning the final sliding-window
    /// accumulator. When <paramref name="seedAccumulator"/> is non-null it is used
    /// as the starting state (series memory, M3): a volume bound to a series can
    /// continue exactly where the saved volumes left off instead of annotating
    /// cold. The existing overloads delegate here with a fresh accumulator.
    /// </summary>
    public async Task<AnnotationRunState> AnnotateAsync(
        string bookText,
        string systemPrompt,
        string? customPromptPreamble,
        Action<AnnotationProgress>? onProgress,
        bool useFullLlm,
        SceneSummaryAccumulator? seedAccumulator,
        CancellationToken ct = default) =>
        await AnnotateCoreAsync(bookText, systemPrompt, customPromptPreamble, onProgress, useFullLlm, seedAccumulator, ct);

    private async Task<AnnotationRunState> AnnotateCoreAsync(
        string bookText,
        string systemPrompt,
        string? customPromptPreamble,
        Action<AnnotationProgress>? onProgress,
        bool useFullLlm,
        SceneSummaryAccumulator? seedAccumulator,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(bookText))
            throw new ArgumentException("Book text is required.", nameof(bookText));

        var sections = NovelSectionSplitter.Split(bookText);
        var acc = seedAccumulator ?? new SceneSummaryAccumulator();
        var chunks = new List<ScriptChunk>();
        var cues = new List<SceneCueRecord>();
        var failedSections = 0;
        var id = 0;
        var deterministicLines = 0;
        var escalatedLines = 0;
        var llmCalls = 0;
        var duplicateLines = 0;

        for (var i = 0; i < sections.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var section = sections[i];
            onProgress?.Invoke(new AnnotationProgress(i + 1, sections.Count));

            SceneAnnotation ann;
            bool ok;
            if (useFullLlm)
            {
                (ann, ok) = await AnnotateSectionFullLlmAsync(
                    section, systemPrompt, customPromptPreamble, acc, ct);
                llmCalls++;
            }
            else
            {
                var parsed = Parser(section);
                var deduped = new RowDeduper().Dedupe(parsed);
                duplicateLines += deduped.Merged.Concat(deduped.Flagged)
                    .Count(l => RowDeduper.Normalize(l.Text).Length >= MinDuplicateLength);
                var gate = EscalationGate.Split(parsed);
                (ann, ok) = await AnnotateSectionAttributionFirstAsync(
                    section, systemPrompt, customPromptPreamble, acc, gate, ct);
                if (ok)
                {
                    // Stats come from the gate the section actually routed through.
                    deterministicLines += gate.PassedCount;
                    escalatedLines += gate.Escalated.Count;
                    llmCalls += gate.ZeroEscalations ? 0 : 1;
                }
            }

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

        var result = new AnnotationRunResult(chunks, cues, sections.Count, failedSections, false)
        {
            Stats = new AnnotationAttributionStats(deterministicLines, escalatedLines, llmCalls)
            {
                PossibleDuplicateLineCount = duplicateLines,
            },
        };
        return new AnnotationRunState(result, acc);
    }

    /// <summary>
    /// Annotates one section the legacy way: full-section prompt, one LLM call,
    /// defensive parse. On parse failure retries once; on second failure returns
    /// a neutral fallback annotation. Second return value is false when the
    /// fallback was used.
    /// </summary>
    private async Task<(SceneAnnotation Annotation, bool Succeeded)> AnnotateSectionFullLlmAsync(
        NovelSection section,
        string systemPrompt,
        string? customPromptPreamble,
        SceneSummaryAccumulator acc,
        CancellationToken ct)
    {
        var userPrompt = PromptBuilder(section, systemPrompt, customPromptPreamble, acc);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (await CompleteAndParseAsync(systemPrompt, userPrompt, section.Index, _ => true, ct) is { } ann)
                return (ann, true);
        }

        return (FallbackAnnotation(section), false);
    }

    /// <summary>
    /// Attribution-first section flow (M1): the deterministic parser runs before
    /// any LLM call. Lines at or above the confidence threshold become final
    /// chunks immediately; only the needs-llm subset (each with its ±1 paragraph
    /// context and the draft speaker guess) is sent to the LLM. Sections with
    /// zero escalations never call the LLM. On two failed attempts the escalated
    /// lines keep their deterministic draft (status stays pending for the review
    /// loop) — attribution-first never blanks a section out.
    /// </summary>
    private async Task<(SceneAnnotation Annotation, bool Succeeded)> AnnotateSectionAttributionFirstAsync(
        NovelSection section,
        string systemPrompt,
        string? customPromptPreamble,
        SceneSummaryAccumulator acc,
        GateResult gate,
        CancellationToken ct)
    {
        if (gate.ZeroEscalations)
            return (new SceneAnnotation(section.Index, InBookOrder(gate, []), null, ""), true);

        // Escalated subset: the LLM corrects the speaker guess and adds emotion.
        var items = EscalationGate.BuildPayload(gate.All, section.Text, gate.Threshold);
        var userPrompt = BuildEscalationPrompt(customPromptPreamble, acc, items);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (await CompleteAndParseAsync(systemPrompt, userPrompt, section.Index, a => a.Chunks.Count > 0, ct) is { } ann)
                return (new SceneAnnotation(section.Index, InBookOrder(gate, ann.Chunks), ann.Scene, ann.Summary), true);
        }

        return (new SceneAnnotation(section.Index, InBookOrder(gate, []), null, ""), true);
    }

    /// <summary>
    /// One chunk per parsed line, in the order of the book. Confident lines keep the parser's
    /// speaker; each escalated line takes the model's correction for it, or keeps its draft when
    /// the model gave none. The line's own text is always kept, so the model cannot drop or move text.
    /// </summary>
    private static List<SceneChunk> InBookOrder(GateResult gate, IReadOnlyList<SceneChunk> corrections)
    {
        // Replies are matched by text first; position only counts when the model answered every line.
        var positional = corrections.Count == gate.Escalated.Count;
        var unused = corrections.ToList();
        var chunks = new List<SceneChunk>();
        var escalated = 0;

        foreach (var line in gate.All)
        {
            SceneChunk? correction = null;
            if (line.Confidence < gate.Threshold)
            {
                var key = RowDeduper.Normalize(line.Text);
                correction = unused.FirstOrDefault(c => RowDeduper.Normalize(c.Text) == key)
                    ?? (positional ? corrections[escalated] : null);
                if (correction is not null)
                    unused.Remove(correction);
                escalated++;
            }

            chunks.Add(correction is null
                ? new SceneChunk(line.Speaker, line.Text, "neutral", 0.5, "", line.PauseAfterMs, null)
                : correction with
                {
                    Speaker = string.IsNullOrWhiteSpace(correction.Speaker) ? line.Speaker : correction.Speaker,
                    Text = line.Text,
                    PauseMs = correction.PauseMs ?? line.PauseAfterMs,
                });
        }

        return chunks;
    }

    /// <summary>
    /// Builds the escalation user prompt: only the needs-llm lines, each with its
    /// ±1 paragraph context window and the deterministic speaker guess, so the
    /// model corrects rather than invents. The JSON contract stays because the
    /// response parser validates it. The custom prompt template is prepended as a
    /// style preamble, same as the full-section path.
    /// </summary>
    internal static string BuildEscalationPrompt(
        string? customPromptPreamble,
        SceneSummaryAccumulator acc,
        IReadOnlyList<EscalationItem> items)
    {
        var sb = new StringBuilder();
        sb.Append("Annotate only the escalated dialogue lines below. Each line already has a ");
        sb.Append("deterministic speaker draft; correct the speaker (and emotion) where the draft is wrong. ");
        sb.Append("Keep the text of each line unchanged.\n");
        sb.Append(AnnotationPromptBuilder.JsonContract);
        sb.Append('\n');
        sb.Append("Respond with one chunk object per escalated line, in the order listed.\n");

        if (acc.KnownCharacters.Count > 0)
        {
            sb.Append("\nKNOWN CHARACTERS (reuse these exact speaker names):\n");
            sb.Append(string.Join(", ", acc.KnownCharacters.OrderBy(
                n => n, StringComparer.Create(
                    System.Globalization.CultureInfo.InvariantCulture, true))));
            sb.Append('\n');
        }

        sb.Append("\nESCALATED LINES:\n");
        var n = 1;
        foreach (var item in items)
        {
            sb.Append("line ").Append(n++)
              .Append(": \"").Append(item.Line.Text).Append('"')
              .Append(" — draft speaker: ").Append(item.Line.Speaker)
              .Append(" (tag: ").Append(item.Line.TagKind)
              .Append(", confidence: ").Append(item.Line.Confidence.ToString("F2",
                  System.Globalization.CultureInfo.InvariantCulture))
              .Append(")\n");
            if (!string.IsNullOrWhiteSpace(item.Context))
                sb.Append("context: ").Append(item.Context).Append('\n');
        }

        var prompt = sb.ToString();
        var preamble = string.IsNullOrWhiteSpace(customPromptPreamble)
            ? null
            : customPromptPreamble.Trim();
        return preamble is null ? prompt : preamble + "\n\n" + prompt;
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