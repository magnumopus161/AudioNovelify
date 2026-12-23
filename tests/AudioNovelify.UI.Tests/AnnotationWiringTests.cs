using AudioNovelify.AnnotationStudio;
using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.UI;
using AudioNovelify.Infrastructure;
using AudioNovelify.Uno.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AudioNovelify.UI.Tests;

/// <summary>
/// Covers the AnnotationStudio wiring into the Uno app: the per-section
/// annotation runner, scene-cue sidecar persistence, and the non-destructive
/// (diff-based) re-annotation semantics that keep rendered audio and manual
/// edits alive across regeneration.
/// </summary>
public sealed class AnnotationWiringTests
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

    private static string SceneJson(
        string text,
        string emotion = "neutral",
        string speaker = "NARRATOR",
        string? pauseMs = null,
        string scene = """{"mood":"tense","ambience":"rain","location":"rooftop","characters":["Minh","Lan"],"image_prompt":null}""")
    {
        // Built with string concatenation on purpose: interpolating a JSON
        // fragment into a raw-string template silently corrupted the payload.
        var pauseField = pauseMs is null ? "" : ",\"pause_ms\":" + pauseMs;
        return "{\"chunks\":[{\"speaker\":\"" + speaker
            + "\",\"text\":\"" + text
            + "\",\"emotion\":\"" + emotion
            + "\",\"intensity\":0.7,\"instruct\":\"flat\"" + pauseField
            + "}],\"scene\":" + scene
            + ",\"summary\":\"A tense rooftop encounter.\"}";
    }

    private static string SimpleSceneJson(string text) =>
        "{\"chunks\":[{\"speaker\":\"NARRATOR\",\"text\":\"" + text
        + "\",\"emotion\":\"neutral\",\"intensity\":0.5,\"instruct\":\"\"}],"
        + "\"summary\":\"Something happened.\"}";

    // ---------- Section splitting integration ----------

    [Fact]
    public async Task AnnotateAsync_calls_llm_once_per_section_with_rolling_state()
    {
        // Two chapters -> two sections -> two LLM calls.
        var book = "Chapter 1\nRain fell on the rooftop. Minh waited.\n\n"
                 + "Chapter 2\nLan arrived soaked and angry.\n";
        var fake = new FakeLlm((_, prompt) => SimpleSceneJson(
            prompt.Contains("SCENE TEXT:\nChapter 2") ? "Lan spoke." : "Minh waited."));

        // Full-LLM path: this fixture asserts the legacy per-section flow shape
        // (one call per section, full scene text in every prompt).
        var runner = new SectionAnnotationRunner(fake);
        var result = await runner.AnnotateAsync(book, "sys", null, null, useFullLlm: true);

        Assert.Equal(2, fake.Prompts.Count);
        Assert.Equal(2, result.SectionCount);
        Assert.Equal(0, result.FailedSectionCount);
        Assert.False(result.UsedSingleShotFallback);
        Assert.Equal(2, result.Chunks.Count);
        Assert.All(result.Chunks, c => Assert.Equal("pending", c.Status));
    }

    [Fact]
    public async Task AnnotateAsync_carries_previous_summary_and_known_characters_forward()
    {
        var book = "Chapter 1\nRain fell. Minh waited.\n\nChapter 2\nLan arrived.\n";
        var scene2 = """{"mood":"sad","ambience":"wind","location":"gate","characters":["Lan"],"image_prompt":null}""";
        var scene1 = """{"mood":"tense","ambience":"rain","location":"rooftop","characters":["Minh"],"image_prompt":null}""";
        var fake = new FakeLlm((_, prompt) =>
            prompt.Contains("Lan arrived.")
                ? SceneJson("Lan arrived.", scene: scene2)
                : SceneJson("Minh waited.", scene: scene1));

        // Full-LLM path: the sliding-window contract belongs to the full-section flow.
        var runner = new SectionAnnotationRunner(fake);
        var result = await runner.AnnotateAsync(book, "sys", null, null, useFullLlm: true);

        var secondPrompt = fake.Prompts[1];
        // Scene 1's summary must appear in scene 2's prompt (sliding window).
        Assert.Contains("PREVIOUS SCENE SUMMARY", secondPrompt);
        Assert.Contains("A tense rooftop encounter.", secondPrompt);
        // Characters from scene 1 must be offered to scene 2 for name stability.
        Assert.Contains("KNOWN CHARACTERS", secondPrompt);
        Assert.Contains("Minh", secondPrompt);
        // Both scene cues are captured for the sidecar.
        Assert.Equal(2, result.Cues.Count);
        Assert.Equal("tense", result.Cues[0].Mood);
        Assert.Equal("sad", result.Cues[1].Mood);
        Assert.Contains("Lan", result.Cues[1].Characters);
    }

    [Fact]
    public async Task AnnotateAsync_reports_progress_per_section()
    {
        var book = "Chapter 1\nFirst.\n\nChapter 2\nSecond.\n\nChapter 3\nThird.\n";
        var fake = new FakeLlm((_, _) => SimpleSceneJson("Line."));
        var seen = new List<AnnotationProgress>();

        var runner = new SectionAnnotationRunner(fake);
        var result = await runner.AnnotateAsync(book, "sys", onProgress: p => seen.Add(p), useFullLlm: true);

        Assert.Equal(3, seen.Count);
        Assert.Equal(new AnnotationProgress(1, 3), seen[0]);
        Assert.Equal(new AnnotationProgress(3, 3), seen[^1]);
        Assert.Equal(3, result.Chunks.Count);
    }

    [Fact]
    public void BuildSectionPrompt_prepends_custom_preamble_but_keeps_json_contract()
    {
        var section = new NovelSection(0, null, "Some scene text.", 5);
        var prompt = SectionAnnotationRunner.BuildSectionPrompt(
            section, "sys", "Speak in a dramatic style.", new SceneSummaryAccumulator());

        Assert.StartsWith("Speak in a dramatic style.", prompt);
        Assert.Contains("JSON CONTRACT", prompt);
        Assert.Contains("Some scene text.", prompt);
    }

    // ---------- Pause prefill ----------

    [Fact]
    public async Task AnnotateAsync_prefills_pause_from_punctuation_when_model_omits_it()
    {
        var fake = new FakeLlm((_, _) =>
            SceneJson("Wait here... okay?", emotion: "tense")); // no pause_ms in JSON

        var runner = new SectionAnnotationRunner(fake);
        var result = await runner.AnnotateAsync("One scene.", "sys", null, null, useFullLlm: true);

        var chunk = Assert.Single(result.Chunks);
        // Last cue is the sentence-final '?' after the ellipsis run: 450ms x1.15 tense = 518.
        Assert.Equal((int)Math.Round(PunctuationPauser.SentenceGapMs * 1.15), chunk.PauseAfterMs);
    }

    [Fact]
    public async Task AnnotateAsync_keeps_explicit_model_pause_over_punctuation_hint()
    {
        var fake = new FakeLlm((_, _) => SceneJson("Hello there.", pauseMs: "1200"));

        var runner = new SectionAnnotationRunner(fake);
        var result = await runner.AnnotateAsync("One scene.", "sys", null, null, useFullLlm: true);

        Assert.Equal(1200, Assert.Single(result.Chunks).PauseAfterMs);
    }

    [Fact]
    public async Task AnnotateAsync_normalizes_emotion_and_falls_back_to_neutral()
    {
        var fake = new FakeLlm((_, _) =>
            $$"""
            {"chunks":[{"speaker":"Minh","text":"Go away!","emotion":"FURIOUS","intensity":2,"instruct":"shout"}],"summary":"x"}
            """);

        var runner = new SectionAnnotationRunner(fake);
        var result = await runner.AnnotateAsync("One scene.", "sys", null, null, useFullLlm: true);

        var chunk = Assert.Single(result.Chunks);
        Assert.Equal("Minh", chunk.Speaker);
        Assert.Equal("neutral", chunk.Emotion); // "furious" is not in the taxonomy
        Assert.Equal(1.0, chunk.Intensity);     // clamped to 0..1
    }

    // ---------- Per-section resilience ----------

    [Fact]
    public async Task AnnotateAsync_retries_bad_section_then_uses_fallback_chunk()
    {
        var book = "Chapter 1\nGood scene here.\n\nChapter 2\nBad scene here.\n";
        var fake = new FakeLlm((_, prompt) =>
            prompt.Contains("Good scene here.")
                ? SimpleSceneJson("Good scene annotated.")
                : "Sorry, I cannot help with that."); // unparseable, both attempts

        // Full-LLM path: fallback-chunk semantics live in the full-section flow.
        var runner = new SectionAnnotationRunner(fake);
        var result = await runner.AnnotateAsync(book, "sys", null, null, useFullLlm: true);

        // 1 good + 2 attempts on the bad section. Prompt matching uses scene body
        // text, not "Chapter N": the JSON contract in every prompt mentions the
        // word "section", so a header probe matches the wrong prompt.
        Assert.Equal(3, fake.Prompts.Count);
        Assert.Equal(2, fake.Prompts.Count(p => p.Contains("Bad scene here.")));
        Assert.Equal(1, result.FailedSectionCount);
        var fallback = result.Chunks[^1];
        Assert.Equal("NARRATOR", fallback.Speaker);
        Assert.Equal(SectionAnnotationRunner.FallbackChunkText, fallback.Text);
        Assert.Equal("pending", fallback.Status);
        // The good scene still made it through.
        Assert.Equal("Good scene annotated.", result.Chunks[0].Text);
    }

    [Fact]
    public async Task AnnotateAsync_sliding_window_survives_fallback_section()
    {
        var book = "Chapter 1\nBroken.\n\nChapter 2\nRecovered.\n";
        var fake = new FakeLlm((_, prompt) =>
            prompt.Contains("Broken.")
                ? "not json at all"
                : SimpleSceneJson("Recovered scene."));

        // Full-LLM path: sliding-window survival belongs to the full-section flow.
        var runner = new SectionAnnotationRunner(fake);
        var result = await runner.AnnotateAsync(book, "sys", null, null, useFullLlm: true);

        // Second call still got a well-formed prompt despite section 1 failing.
        var secondPrompt = fake.Prompts[^1];
        Assert.Contains("JSON CONTRACT", secondPrompt);
        Assert.Contains("SCENE TEXT:\nChapter 2", secondPrompt);
        Assert.Equal(2, result.Chunks.Count);
        Assert.Equal(1, result.FailedSectionCount);
    }

    [Fact]
    public async Task Reannotating_an_unchanged_book_is_served_from_the_cache()
    {
        var fake = new FakeLlm((_, _) => SimpleSceneJson("Minh waited."));
        var book = "Chapter 1\nMinh waited.\n";

        await new SectionAnnotationRunner(fake).AnnotateAsync(book, "sys", null, null, useFullLlm: true);
        var again = await new SectionAnnotationRunner(fake).AnnotateAsync(book, "sys", null, null, useFullLlm: true);
        Assert.Single(fake.Prompts);
        Assert.Single(again.Chunks);

        await new SectionAnnotationRunner(fake).AnnotateAsync(book, "other", null, null, useFullLlm: true);
        Assert.Equal(2, fake.Prompts.Count);
    }

    // ---------- Book order ----------

    [Theory]
    [InlineData(false)] // the model answers for every escalated line
    [InlineData(true)]  // the model gives nothing usable, so the drafts are kept
    public async Task Attribution_first_chunks_stay_in_book_order(bool unusableReply)
    {
        var book = "Chapter 1\nThe door opened.\n\n\"Who is there?\"\n\nNobody answered him.\n\n"
                 + "\"Only me,\" she said.\n\nThe lamp went out.\n";
        var expected = new SectionAnnotationRunner(new FakeLlm((_, _) => "not json"));
        var inOrder = (await expected.AnnotateAsync(book, "sys-order", null, null)).Chunks.Select(c => c.Text).ToList();

        var fake = new FakeLlm((_, prompt) => unusableReply
            ? "not json"
            : "{\"chunks\":[" + string.Join(",", System.Text.RegularExpressions.Regex
                    .Matches(prompt, "(?m)^line \\d+: \"(.*)\" — draft speaker")
                    .Select(m => "{\"speaker\":\"Lan\",\"text\":"
                        + System.Text.Json.JsonSerializer.Serialize(m.Groups[1].Value) + "}"))
              + "],\"summary\":\"x\"}");
        var result = await new SectionAnnotationRunner(fake).AnnotateAsync(book, "sys-order-" + unusableReply, null, null);

        var positions = result.Chunks.Select(c => book.IndexOf(c.Text.Trim('"'), StringComparison.Ordinal)).ToList();
        Assert.True(positions.Count > 2);
        Assert.DoesNotContain(-1, positions);
        Assert.Equal(positions.OrderBy(p => p), positions);
        Assert.Equal(inOrder.Count, result.Chunks.Count);
    }

    // ---------- Scene cue sidecar ----------

    [Fact]
    public async Task SceneCueStore_roundtrips_and_tolerates_missing_or_corrupt_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "an-wiring-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SceneCueStore();
            Assert.Empty(await store.LoadAsync(dir));

            var cues = new List<SceneCueRecord>
            {
                new(0, "tense", "rain", "rooftop", ["Minh", "Lan"], "hint"),
            };
            await store.SaveAsync(dir, cues);

            var loaded = await store.LoadAsync(dir);
            Assert.Single(loaded);
            Assert.Equal("rooftop", loaded[0].Location);
            Assert.Equal(["Minh", "Lan"], loaded[0].Characters);

            await File.WriteAllTextAsync(SceneCueStore.PathFor(dir), "{ corrupt !!!");
            Assert.Empty(await store.LoadAsync(dir));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
    }

    // ---------- Diff-based re-annotation (non-destructive) ----------

    private static (string Dir, SimpleDbContextFactory Factory) CreateTempDbFactory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "an-wiring-db-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var options = SqliteStorageHelper.CreateDbOptions(Path.Combine(dir, "novel.db"), pooling: false);
        return (dir, new SimpleDbContextFactory(options));
    }

    [Fact]
    public async Task Reannotation_updates_text_and_emotion_but_preserves_status_for_unchanged_rows()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);
            var project = await store.CreateProjectAsync("Book", "");

            var first = new[]
            {
                new ScriptChunk(0, "NARRATOR", "The rain fell.", "neutral", 0.5, "", "pending"),
                new ScriptChunk(1, "Minh", "Wait for me!", "fear", 0.8, "urgent", "pending"),
            };
            var rows = await store.ReplaceScriptAsync(project.Id, first, "src");
            Assert.Equal(2, rows.Count);

            // Simulate a render pass finishing row 1. Status comes from the DB
            // render lifecycle; ApplyReviewedScriptAsync only updates annotation fields.
            await MarkRowDoneAsync(factory, rows[1].Id);

            // Re-annotate: same text for row 0 and 1, emotion tweak on row 1, plus a new chunk.
            var second = new[]
            {
                new ScriptChunk(0, "NARRATOR", "The rain fell.", "neutral", 0.5, "", "pending"),
                new ScriptChunk(1, "Minh", "Wait for me!", "angry", 0.9, "sharp", "pending"),
                new ScriptChunk(2, "Lan", "I heard you.", "tender", 0.6, "", "pending"),
            };
            var updated = await store.ReplaceScriptAsync(project.Id, second, "src");

            Assert.Equal(3, updated.Count);
            var byText = updated.ToDictionary(r => r.Text);
            Assert.Equal("done", byText["Wait for me!"].Status);   // rendered status preserved
            Assert.Equal("angry", byText["Wait for me!"].Emotion); // changed field updated
            Assert.Equal(0.9, byText["Wait for me!"].Intensity);
            Assert.Equal("pending", byText["I heard you."].Status); // genuinely new row starts pending
            Assert.Equal("pending", byText["The rain fell."].Status);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    private static async Task MarkRowDoneAsync(SimpleDbContextFactory factory, int rowId)
    {
        await using var db = factory.CreateDbContext();
        var row = await db.ScriptRows.FindAsync(rowId);
        Assert.NotNull(row);
        row!.Status = "done";
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task GeneratePath_no_longer_clears_wavs_on_reannotation()
    {
        // Regression guard for the destructive flow: the wav-clearing call must be
        // gone from ScriptComponent.GenerateAsync (rendered audio survives).
        var source = await File.ReadAllTextAsync(FindScriptComponentPath());
        Assert.DoesNotContain("ClearProjectWavs", source);
        Assert.Contains("ReplaceScriptAsync", source);
    }

    private static string FindScriptComponentPath()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir is not null; i++, dir = Path.GetDirectoryName(dir))
        {
            var candidate = Path.Combine(dir, "src", "AudioNovelify.Uno", "Components", "ScriptComponent.cs");
            if (File.Exists(candidate))
                return candidate;
        }
        throw new InvalidOperationException("Could not locate ScriptComponent.cs from test base directory.");
    }
}