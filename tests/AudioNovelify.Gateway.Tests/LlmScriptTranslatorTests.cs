using AudioNovelify.Core;
using AudioNovelify.Gateway;
using System.Text.Json;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class LlmScriptTranslatorTests
{
    private sealed class FakeLlmClient : ILlmCompletionClient
    {
        public List<(string System, string User)> Calls { get; } = new();
        public Queue<string> Responses { get; } = new();
        public Func<int, string, string>? ResponseSelector { get; set; }

        public Task<string> CompleteAsync(
            string systemPrompt,
            string userPrompt,
            double temperature = 0.7,
            CancellationToken ct = default)
        {
            Calls.Add((systemPrompt, userPrompt));
            ct.ThrowIfCancellationRequested();
            if (ResponseSelector is not null)
                return Task.FromResult(ResponseSelector(Calls.Count, userPrompt));
            if (Responses.Count == 0)
                throw new InvalidOperationException("FakeLlmClient has no queued response left.");
            return Task.FromResult(Responses.Dequeue());
        }
    }

    private static ScriptChunk Chunk(
        int id,
        string speaker,
        string text,
        string emotion = "neutral",
        double intensity = 0.5,
        string instruct = "",
        string status = "pending",
        int? pauseAfterMs = null) =>
        new(id, speaker, text, emotion, intensity, instruct, status, pauseAfterMs);

    private static CharacterBible SampleBible() => new()
    {
        SourceLanguage = "zh",
        TargetLanguage = "en",
        Honorifics = HonorificPolicy.Keep,
        StyleNotes = "Brisk tone.",
        Characters =
        {
            new CharacterBibleEntry
            {
                Name = "林月",
                TargetName = "Lin Yue",
                ForbiddenVariants = { "阿月" },
            },
            new CharacterBibleEntry { Name = "陈默", TargetName = "Chen Mo" },
        },
        Glossary = { new CharacterBibleGlossaryTerm { Term = "灵气", Translation = "spirit energy" } },
    };

    private static string Response(params (int Id, string Text)[] lines) =>
        "[" + string.Join(",", lines.Select(l => $"{{\"text\":\"{l.Text}\"}}")) + "]";

    [Fact]
    public async Task TranslateAsync_translates_text_and_tags_lang_and_translation_of()
    {
        var client = new FakeLlmClient();
        client.Responses.Enqueue(Response((0, "Ah!"), (1, "Wait for me.")));
        var translator = new LlmScriptTranslator(client);

        var chunks = new[]
        {
            Chunk(0, "林月", "啊！"),
            Chunk(1, "NARRATOR", "等一下。"),
        };

        var rows = await translator.TranslateAsync(chunks, SampleBible(), "en");

        Assert.Equal(2, rows.Count);
        Assert.Equal("Ah!", rows[0].Chunk.Text);
        Assert.Equal("Wait for me.", rows[1].Chunk.Text);

        // Source metadata passes through untouched except text/speaker/lang/translation.
        Assert.Equal(0, rows[0].Chunk.Id);
        Assert.Equal("Lin Yue", rows[0].Chunk.Speaker);
        Assert.Equal("NARRATOR", rows[1].Chunk.Speaker);
        Assert.Equal("en", rows[0].Chunk.Lang);
        Assert.Equal("en", rows[1].Chunk.Lang);
        Assert.Equal(0, rows[0].Chunk.TranslationOf);
        Assert.Equal(1, rows[1].Chunk.TranslationOf);
        Assert.Equal("en", rows[0].Lang);
        Assert.Equal(0, rows[0].TranslationOf);
        Assert.Equal("en", rows[1].Lang);
        Assert.Equal(1, rows[1].TranslationOf);

    }

    [Fact]
    public async Task TranslateAsync_preserves_emotion_intensity_instruct_and_pause()
    {
        var fake = new FakeLlmClient();
        fake.Responses.Enqueue(Response((0, "Ah!"), (1, "Wait.")));
        var translator = new LlmScriptTranslator(fake);

        var rich = await translator.TranslateAsync(new[]
        {
            Chunk(0, "林月", "啊！", "fear", 0.9, "Gasp.", "done", 250),
            Chunk(1, "NARRATOR", "等一下。"),
        }, SampleBible(), "en");

        Assert.Equal("fear", rich[0].Chunk.Emotion);
        Assert.Equal(0.9, rich[0].Chunk.Intensity);
        Assert.Equal("Gasp.", rich[0].Chunk.Instruct);
        Assert.Equal("done", rich[0].Chunk.Status);
        Assert.Equal(250, rich[0].Chunk.PauseAfterMs);
        Assert.Null(rich[1].Chunk.PauseAfterMs);
    }

    [Fact]
    public async Task TranslateAsync_keeps_unmapped_speaker_and_omits_missing_target_names()
    {
        var client = new FakeLlmClient();
        client.Responses.Enqueue(Response((0, "Hello."), (1, "Hi.")));
        var translator = new LlmScriptTranslator(client);

        var bible = new CharacterBible();
        bible.Characters.Add(new CharacterBibleEntry { Name = "Ghost" }); // no TargetName

        var rows = await translator.TranslateAsync(
            new[] { Chunk(0, "Ghost", "Boo."), Chunk(1, "Other", "Hi.") }, bible, "en");

        Assert.Equal("Ghost", rows[0].Chunk.Speaker);
        Assert.Equal("Other", rows[1].Chunk.Speaker);
        // An entry without a target rendering is not a mapping: the prompt must not carry a
        // name-mapping section for it (the name still appears in the input lines).
        var prompt = client.Calls.Single().User;
        Assert.DoesNotContain("Character name mappings", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TranslateAsync_prompt_carries_bible_mapping_glossary_policy_and_notes()
    {
        var client = new FakeLlmClient();
        client.Responses.Enqueue(Response((0, "Sure.")));
        var translator = new LlmScriptTranslator(client);

        await translator.TranslateAsync(
            new[] { Chunk(0, "林月", "啊！") }, SampleBible(), "en");

        var prompt = client.Calls.Single().User;
        Assert.Contains("- 林月 -> Lin Yue", prompt, StringComparison.Ordinal);
        Assert.Contains("阿月", prompt, StringComparison.Ordinal); // forbidden variant
        Assert.Contains("- 灵气 -> spirit energy", prompt, StringComparison.Ordinal);
        Assert.Contains("Honorific policy: Keep", prompt, StringComparison.Ordinal);
        Assert.Contains("Brisk tone.", prompt, StringComparison.Ordinal);
        Assert.Contains("\"text\":\"啊！\"", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TranslateAsync_retries_once_on_line_count_mismatch_then_succeeds()
    {
        var client = new FakeLlmClient();
        client.Responses.Enqueue(Response((0, "Only one line."))); // wrong: 1 vs 2
        client.Responses.Enqueue(Response((0, "First."), (1, "Second.")));
        var translator = new LlmScriptTranslator(client);

        var rows = await translator.TranslateAsync(
            new[] { Chunk(0, "A", "一"), Chunk(1, "B", "二") }, new CharacterBible(), "en");

        Assert.Equal(2, client.Calls.Count);
        Assert.Equal("First.", rows[0].Chunk.Text);
        Assert.Equal("Second.", rows[1].Chunk.Text);
        // The retry prompt warns about the wrong line count.
        Assert.Contains("exactly 2", client.Calls[1].User, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TranslateAsync_throws_after_retry_also_mismatches()
    {
        var client = new FakeLlmClient();
        client.Responses.Enqueue(Response((0, "One.")));
        client.Responses.Enqueue(Response((0, "One.")));
        var translator = new LlmScriptTranslator(client);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            translator.TranslateAsync(
                new[] { Chunk(0, "A", "一"), Chunk(1, "B", "二") }, new CharacterBible(), "en"));

        Assert.Equal(2, client.Calls.Count);
        Assert.Contains("failed after 2 attempts", ex.Message, StringComparison.Ordinal);
        Assert.Contains("expected 2 translated lines but received 1", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TranslateAsync_invalid_json_retries_then_throws_with_snippet()
    {
        var client = new FakeLlmClient();
        client.Responses.Enqueue("[{\"text\": broken");
        client.Responses.Enqueue("[{broken");
        var translator = new LlmScriptTranslator(client);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            translator.TranslateAsync(new[] { Chunk(0, "A", "一") }, new CharacterBible(), "en"));

        Assert.Equal(2, client.Calls.Count);
        Assert.Contains("not valid JSON", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TranslateAsync_sections_at_section_size_boundary()
    {
        var client = new FakeLlmClient();
        var translator = new LlmScriptTranslator(client, sectionSize: 2);
        // The fake mirrors the LLM: one translated line per input line, echoing the
        // section index derived from the first input id.
        client.ResponseSelector = (n, userPrompt) =>
        {
            var start = userPrompt.IndexOf("[{\"id\":", StringComparison.Ordinal);
            var inputJson = LlmJsonHelper.ExtractJsonArray(userPrompt[start..]);
            using var doc = JsonDocument.Parse(inputJson);
            var elements = doc.RootElement.EnumerateArray().ToList();
            var firstId = elements[0].GetProperty("id").GetInt32();
            return "[" + string.Join(",", elements.Select((_, i) =>
                $"{{\"text\":\"Chunk {firstId + i}\"}}")) + "]";
        };

        var chunks = Enumerable.Range(0, 5).Select(i => Chunk(i, "S", $"text {i}")).ToList();
        var rows = await translator.TranslateAsync(chunks, new CharacterBible(), "en");

        // 5 chunks / section size 2 = 3 calls (2 + 2 + 1). Each fake response echoes the
        // source chunk ids, so every row's text is "Chunk {its own id}".
        Assert.Equal(3, client.Calls.Count);
        Assert.Equal(5, rows.Count);
        Assert.Equal("Chunk 0", rows[0].Chunk.Text);
        Assert.Equal("Chunk 4", rows[4].Chunk.Text);
        Assert.Equal(4, rows[4].Chunk.TranslationOf);
    }

    [Fact]
    public async Task TranslateAsync_rejects_blank_target_language()
    {
        var translator = new LlmScriptTranslator(new FakeLlmClient());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            translator.TranslateAsync(new[] { Chunk(0, "A", "一") }, new CharacterBible(), "  "));
    }

    [Fact]
    public async Task TranslateAsync_empty_input_makes_no_calls()
    {
        var client = new FakeLlmClient();
        var rows = await new LlmScriptTranslator(client).TranslateAsync([], new CharacterBible(), "en");
        Assert.Empty(rows);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public void FindStraySourceNames_detects_leaked_names_and_variants()
    {
        var translator = new LlmScriptTranslator(new FakeLlmClient());
        var rows = new[]
        {
            new TranslatedRow(Chunk(0, "Lin Yue", "林月 said hello."), "en", 0),
            new TranslatedRow(Chunk(1, "NARRATOR", "阿月 smiled."), "en", 1),
            new TranslatedRow(Chunk(2, "NARRATOR", "All clean here."), "en", 2),
        };

        var strays = translator.FindStraySourceNames(rows, SampleBible());

        Assert.Equal(2, strays.Count);
        Assert.Equal(("林月", 0), (strays[0].Term, strays[0].ChunkId));
        Assert.Equal("Lin Yue", strays[0].Speaker);
        Assert.Equal(("阿月", 1), (strays[1].Term, strays[1].ChunkId));
    }

    [Fact]
    public void FindStraySourceNames_ignores_unmapped_characters()
    {
        var translator = new LlmScriptTranslator(new FakeLlmClient());
        var bible = new CharacterBible();
        bible.Characters.Add(new CharacterBibleEntry { Name = "Ghost", TargetName = "" });

        var rows = new[] { new TranslatedRow(Chunk(0, "Ghost", "Ghost here."), "en", 0) };
        Assert.Empty(translator.FindStraySourceNames(rows, bible));
    }
}