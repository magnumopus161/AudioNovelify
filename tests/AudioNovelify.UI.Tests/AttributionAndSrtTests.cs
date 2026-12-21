using AudioNovelify.AnnotationStudio;
using AudioNovelify.AnnotationStudio.Parsing;
using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Uno.Services;
using Xunit;

namespace AudioNovelify.UI.Tests;

/// <summary>
/// M1 attribution-first annotation (deterministic parser before the per-section
/// LLM call, escalation-gate routing, full-LLM fallback flag) and M2 SRT export
/// planning. Escalation routing uses fake parser results via the runner's
/// <c>WithParser</c> seam; SRT content follows the Core SrtWriter test style.
/// </summary>
public sealed class AttributionAndSrtTests
{
    private sealed class FakeLlm(Func<string, string, string> responder) : ILlmCompletionClient
    {
        public List<string> Prompts { get; } = new();

        public Task<string> CompleteAsync(
            string systemPrompt,
            string userPrompt,
            double temperature = 0.7,
            CancellationToken ct = default)
        {
            Prompts.Add(userPrompt);
            return Task.FromResult(responder(systemPrompt, userPrompt));
        }
    }

    private static ParsedLine Line(
        string text,
        string speaker = "NARRATOR",
        double confidence = 1.0,
        int? pauseMs = null) =>
        new()
        {
            Text = text,
            Kind = LineKind.Narration,
            Speaker = speaker,
            Confidence = confidence,
            TagKind = TagKind.None,
            PauseAfterMs = pauseMs,
        };

    private static NovelSection Section(int index, string text) =>
        new(index, null, text, 10);

    private static string EscalationResponse(string speaker, string text, string emotion = "angry") =>
        "{\"chunks\":[{\"speaker\":\"" + speaker
        + "\",\"text\":\"" + text
        + "\",\"emotion\":\"" + emotion
        + "\",\"intensity\":0.8,\"instruct\":\"sharp\"}],\"summary\":\"\"}";

    // ---------- Escalation gate routing ----------

    [Fact]
    public async Task AttributionFirst_confident_lines_never_call_the_llm()
    {
        var fake = new FakeLlm((_, _) => throw new InvalidOperationException("should not be called"));
        var runner = new SectionAnnotationRunner(fake)
            .WithParser(_ =>
            [
                Line("The rain fell on the rooftop."),
                Line("Wait for me.", speaker: "Minh"),
            ]);

        var result = await runner.AnnotateAsync("Some chapter text.", "sys");

        Assert.Empty(fake.Prompts);
        Assert.Equal(2, result.Chunks.Count);
        Assert.Equal(2, result.Stats.DeterministicLineCount);
        Assert.Equal(0, result.Stats.EscalatedLineCount);
        Assert.Equal(0, result.Stats.LlmCallCount);
        Assert.True(result.Stats.UsedDeterministicRouting);
        Assert.All(result.Chunks, c => Assert.Equal("pending", c.Status));
    }

    [Fact]
    public async Task AttributionFirst_escalates_only_low_confidence_lines_and_merges_corrections()
    {
        var fake = new FakeLlm((_, _) => EscalationResponse("Lan", "Wait for me.", "tense"));
        var runner = new SectionAnnotationRunner(fake)
            .WithParser(_ =>
            [
                Line("The rain fell.", confidence: 1.0),
                Line("Wait for me.", speaker: "NARRATOR", confidence: 0.3),
            ]);

        var result = await runner.AnnotateAsync("Some chapter text.", "sys");

        Assert.Single(fake.Prompts);
        // Confident line stays exactly as parsed; escalated line carries the model's correction.
        Assert.Equal(2, result.Chunks.Count);
        Assert.Equal("The rain fell.", result.Chunks[0].Text);
        Assert.Equal("NARRATOR", result.Chunks[0].Speaker);
        Assert.Equal("Wait for me.", result.Chunks[1].Text);
        Assert.Equal("Lan", result.Chunks[1].Speaker);
        Assert.Equal("tense", result.Chunks[1].Emotion);
        Assert.Equal(1, result.Stats.DeterministicLineCount);
        Assert.Equal(1, result.Stats.EscalatedLineCount);
        Assert.Equal(1, result.Stats.LlmCallCount);
        Assert.Equal(0, result.FailedSectionCount);
    }

    [Fact]
    public async Task AttributionFirst_escalation_prompt_contains_only_the_escalated_line_with_context()
    {
        var fake = new FakeLlm((_, _) => EscalationResponse("Lan", "Wait for me."));
        // Source spans point into the section text so ParagraphContext can find windows.
        var runner = new SectionAnnotationRunner(fake)
            .WithParser(_ =>
            [
                Line("High confidence narration.", confidence: 1.0),
                new ParsedLine
                {
                    Text = "Wait for me.",
                    Kind = LineKind.Dialogue,
                    Speaker = "NARRATOR",
                    Confidence = 0.2,
                    TagKind = TagKind.None,
                    SourceStart = 34,
                    SourceLength = 13,
                },
            ]);

        var book = "High confidence narration.\nSome other narration here.\nWait for me.";
        var result = await runner.AnnotateAsync(book, "sys");

        var prompt = Assert.Single(fake.Prompts);
        Assert.Contains("ESCALATED LINES", prompt);
        Assert.Contains("Wait for me.", prompt);
        Assert.Contains("draft speaker: NARRATOR", prompt);
        // ±1 paragraph context window around the escalated line's source span.
        Assert.Contains("context:", prompt);
        // The confident line must NOT ride along in the LLM payload.
        Assert.DoesNotContain("High confidence narration.", prompt);
        Assert.Equal(2, result.Chunks.Count);
    }

    [Fact]
    public async Task AttributionFirst_on_two_bad_llm_attempts_keeps_deterministic_draft_and_succeeds()
    {
        var fake = new FakeLlm((_, _) => "not json at all");
        var runner = new SectionAnnotationRunner(fake)
            .WithParser(_ =>
            [
                Line("The rain fell.", confidence: 1.0),
                Line("Wait for me.", speaker: "NARRATOR", confidence: 0.3),
            ]);

        var result = await runner.AnnotateAsync("Some chapter text.", "sys");

        // Retried once, then the draft stands: attribution-first never blanks a section.
        Assert.Equal(2, fake.Prompts.Count);
        Assert.Equal(0, result.FailedSectionCount);
        Assert.Equal(2, result.Chunks.Count);
        Assert.Equal("Wait for me.", result.Chunks[1].Text);
        Assert.Equal("NARRATOR", result.Chunks[1].Speaker);
        Assert.Equal(1, result.Stats.LlmCallCount);
    }

    [Fact]
    public async Task FullLlm_flag_sends_every_section_to_the_llm_and_zeroes_stats()
    {
        var book = "Chapter 1\nRain fell on the rooftop. Minh waited.\n\n"
                 + "Chapter 2\nLan arrived soaked and angry.\n";
        var fake = new FakeLlm((_, prompt) =>
            "{\"chunks\":[{\"speaker\":\"NARRATOR\",\"text\":\""
            + (prompt.Contains("Chapter 2") ? "Lan spoke." : "Minh waited.")
            + "\",\"emotion\":\"neutral\",\"intensity\":0.5,\"instruct\":\"\"}],\"summary\":\"Something happened.\"}");

        var runner = new SectionAnnotationRunner(fake);
        var result = await runner.AnnotateAsync(book, "sys", null, null, useFullLlm: true);

        Assert.Equal(2, fake.Prompts.Count);
        Assert.All(fake.Prompts, p => Assert.Contains("JSON CONTRACT", p));
        Assert.Equal(2, result.Chunks.Count);
        Assert.Equal(0, result.FailedSectionCount);
        // Fallback path: routing stats stay zeroed and are marked unused.
        Assert.Equal(0, result.Stats.DeterministicLineCount);
        Assert.Equal(0, result.Stats.EscalatedLineCount);
        Assert.False(result.Stats.UsedDeterministicRouting);
    }

    [Fact]
    public async Task Default_path_uses_deterministic_routing_not_full_sections()
    {
        // Default overload (no useFullLlm argument) must route attribution-first:
        // a book with only confident narration needs zero LLM calls.
        var fake = new FakeLlm((_, _) => throw new InvalidOperationException("should not be called"));
        var runner = new SectionAnnotationRunner(fake)
            .WithParser(_ => [Line("Plain narration.", confidence: 1.0)]);

        var result = await runner.AnnotateAsync("Just narration.", "sys");

        Assert.Empty(fake.Prompts);
        Assert.True(result.Stats.UsedDeterministicRouting);
    }

    [Fact]
    public void BuildEscalationPrompt_prepends_custom_preamble_and_lists_context_per_line()
    {
        var items = new[]
        {
            new EscalationItem(
                new ParsedLine
                {
                    Text = "Go away!",
                    Kind = LineKind.Dialogue,
                    Speaker = "NARRATOR",
                    Confidence = 0.25,
                    TagKind = TagKind.Pronoun,
                },
                "The previous paragraph.\nGo away!"),
        };

        var prompt = SectionAnnotationRunner.BuildEscalationPrompt(
            "Speak in a dramatic style.",
            new SceneSummaryAccumulator(),
            items);

        Assert.StartsWith("Speak in a dramatic style.", prompt);
        // The escalation payload carries the JSON contract inline (the response
        // parser validates it), plus the line-by-line draft/context listing.
        Assert.Contains("\"chunks\"", prompt);
        Assert.Contains("ESCALATED LINES", prompt);
        Assert.Contains("Go away!", prompt);
        Assert.Contains("tag: Pronoun", prompt);
        Assert.Contains("context: The previous paragraph.", prompt);
    }

    // ---------- SRT export planning (Core SrtWriter test style) ----------

    [Fact]
    public void PlanCues_uses_timeline_starts_and_drops_empty_text()
    {
        var chunks = new[]
        {
            new ScriptChunk(0, "NARRATOR", "The rain fell.", "neutral", 0.5, "", "done", 1000),
            new ScriptChunk(1, "Minh", "Wait for me!", "tense", 0.8, "", "done", null),
            new ScriptChunk(2, "Minh", "", "neutral", 0.5, "", "done", null), // silent: no cue
            new ScriptChunk(3, "Lan", "I heard you.", "neutral", 0.5, "", "done", null),
        };

        var cues = SrtExportPlanner.PlanCues(chunks, new[] { 2000, 1500, 1000, 1200 });

        Assert.Equal(3, cues.Count);
        // Cue 0: start 0, duration 2000.
        Assert.Equal(new SrtCue(0, 2000, "The rain fell.", "NARRATOR"), cues[0]);
        // Cue 1: explicit PauseAfterMs 1000 after chunk 0 => start 3000, end 4500.
        Assert.Equal(new SrtCue(3000, 4500, "Wait for me!", "Minh"), cues[1]);
        // Chunk 2 (empty) is dropped, but the dropped chunk still advances the
        // timeline exactly as the merge does: same-speaker gap 250 + 1000ms
        // duration, then another 250 gap => start 6250, end 7450.
        Assert.Equal(new SrtCue(6250, 7450, "I heard you.", "Lan"), cues[2]);
    }

    [Fact]
    public void BuildSrt_renders_speaker_labelled_cues_with_zero_padded_timestamps()
    {
        var chunks = new[]
        {
            new ScriptChunk(0, "Minh", "Wait for me!", "tense", 0.8, "", "done", null),
            new ScriptChunk(1, "Lan", "I heard you.", "neutral", 0.5, "", "done", null),
        };

        var srt = SrtExportPlanner.BuildSrt(chunks, new[] { 1000, 2000 });

        // Speaker change gap 500ms: cue 2 starts at 1500.
        var expected =
            "1\r\n"
            + "00:00:00,000 --> 00:00:01,000\r\n"
            + "Minh: Wait for me!\r\n"
            + "\r\n"
            + "2\r\n"
            + "00:00:01,500 --> 00:00:03,500\r\n"
            + "Lan: I heard you.\r\n"
            + "\r\n";
        Assert.Equal(expected, srt);
    }

    [Fact]
    public void BuildSrt_without_speaker_labels_omits_names()
    {
        var chunks = new[]
        {
            new ScriptChunk(0, "Minh", "Wait for me!", "tense", 0.8, "", "done", null),
        };

        var srt = SrtExportPlanner.BuildSrt(chunks, new[] { 1000 }, includeSpeakerLabels: false);

        Assert.DoesNotContain("Minh", srt);
        Assert.Contains("Wait for me!", srt);
    }

    [Fact]
    public void PlanCues_rejects_mismatched_counts_and_empty_input()
    {
        var chunks = new[] { new ScriptChunk(0, "NARRATOR", "Hi.", "neutral", 0.5, "", "done") };
        Assert.Throws<ArgumentException>(() =>
            SrtExportPlanner.PlanCues(chunks, new[] { 1000, 2000 }));
        Assert.Empty(SrtExportPlanner.PlanCues([], []));
        Assert.Equal(string.Empty, SrtExportPlanner.BuildSrt([], []));
    }

    // ---------- Config flag round-trip ----------

    [Fact]
    public async Task UseFullLlmAnnotation_flag_defaults_off_and_round_trips_through_config()
    {
        var dir = Path.Combine(Path.GetTempPath(), "attr-srt-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "config.json");
            var store = new UI.ConfigurationStore(path);
            Assert.False(store.UseFullLlmAnnotation);

            store.UseFullLlmAnnotation = true;
            await store.SaveAsync();

            var reloaded = new UI.ConfigurationStore(path);
            Assert.True(reloaded.UseFullLlmAnnotation);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }
}