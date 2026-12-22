using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AudioNovelify.AnnotationStudio;
using AudioNovelify.Core;
using AudioNovelify.Distribution;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.Infrastructure.Takes;
using AudioNovelify.SoundStage;
using AudioNovelify.Uno.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;
using WaveFormatEncoding = NAudio.Wave.WaveFormatEncoding;

namespace AudioNovelify.UI.Tests;

/// <summary>
/// One end-to-end integration smoke: create project -> annotation parse -> per-chapter
/// row persistence -> simulated TTS completion (synthetic wavs) -> take recording via the
/// REAL EditorTakeService -> voice-only mix via the REAL AudioMixer -> timeline/SRT ->
/// OutputPlan/SrtExportPlanner -> Distribution RSS feed.
///
/// Everything runs on temp dirs + a temp SQLite file with the real
/// <see cref="NovelDbInitializer"/> schema. No network, no paid keys, no ffmpeg.
/// </summary>
[Trait("Category", "Integration")]
public sealed class IntegrationSmoke : IDisposable
{
    private readonly string _dir;
    private readonly string _dbPath;
    private readonly SimpleDbContextFactory _factory;

    public IntegrationSmoke()
    {
        _dir = Path.Combine(Path.GetTempPath(), "audionovelify-integration-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "novel.db");
        var options = SqliteStorageHelper.CreateDbOptions(_dbPath);
        _factory = new SimpleDbContextFactory(options);
        NovelDbInitializer.EnsureSchemaAsync(_factory).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir))
        {
            foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
            {
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
            }

            Directory.Delete(_dir, true);
        }
    }

    // ---- Synthetic audio helpers -----------------------------------------

    /// <summary>
    /// Writes a tiny valid 24 kHz mono 16-bit PCM wav (a sine burst) so NAudio,
    /// OutputPlan's size-based duration math and the mixer all see a real file.
    /// </summary>
    private static void WriteSyntheticWav(string path, int sampleRate, int durationMs)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var frames = Math.Max(1, sampleRate * durationMs / 1000);
        var pcm = new short[frames];
        for (var i = 0; i < frames; i++)
            pcm[i] = (short)(short.MaxValue * 0.5 * Math.Sin(2 * Math.PI * 220.0 * i / sampleRate));

        var dataBytes = new byte[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            dataBytes[2 * i] = (byte)(pcm[i] & 0xFF);
            dataBytes[2 * i + 1] = (byte)((pcm[i] >> 8) & 0xFF);
        }

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var w = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true);
        w.Write(Encoding.ASCII.GetBytes("RIFF"));
        // RIFF size = total file size - 8 = (12 + 24 + 8 header) - 8 + data = 36 + data.
        // (fmt chunk is 8 + 16 = 24 bytes; the earlier 32+data under-declared by 4.)
        w.Write(36 + dataBytes.Length);
        w.Write(Encoding.ASCII.GetBytes("WAVE"));
        w.Write(Encoding.ASCII.GetBytes("fmt "));
        w.Write(16);
        w.Write((short)WaveFormatEncoding.Pcm);  // audioFormat (2 bytes)
        w.Write((short)1);                       // channels: mono
        w.Write(sampleRate);
        w.Write(sampleRate * 2);                 // byte rate
        w.Write((short)2);                       // block align
        w.Write((short)16);                      // bits per sample
        w.Write(Encoding.ASCII.GetBytes("data"));
        w.Write(dataBytes.Length);
        w.Write(dataBytes);
    }

    private static void AssertWavWellFormed(string path)
    {
        Assert.True(File.Exists(path), $"Missing wav artifact: {path}");
        var bytes = File.ReadAllBytes(path);
        Assert.True(bytes.Length >= 44, "Wav shorter than canonical 44-byte header.");
        Assert.Equal("RIFF", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(bytes, 8, 4));
        var declared = BitConverter.ToInt32(bytes, 4) + 8;
        Assert.True(declared <= bytes.Length, "Wav RIFF chunk size exceeds file size.");
    }

    private static void AssertSrtWellFormed(string srt)
    {
        var blocks = Regex.Matches(
            srt,
            @"(?<index>\d+)\r\n(?<start>\d{2}:\d{2}:\d{2},\d{3}) --> (?<end>\d{2}:\d{2}:\d{2},\d{3})\r\n(?<text>.+)\r\n\r\n",
            RegexOptions.Singleline);
        Assert.NotEmpty(blocks);
        for (var i = 0; i < blocks.Count; i++)
        {
            Assert.Equal((i + 1).ToString(CultureInfo.InvariantCulture), blocks[i].Groups["index"].Value);
            var start = ParseSrtMs(blocks[i].Groups["start"].Value);
            var end = ParseSrtMs(blocks[i].Groups["end"].Value);
            Assert.True(end > start, $"Cue {i + 1}: end must be after start.");
        }
    }

    private static int ParseSrtMs(string stamp)
    {
        var m = Regex.Match(stamp, @"^(\d{2}):(\d{2}):(\d{2}),(\d{3})$");
        Assert.True(m.Success, $"Bad SRT timestamp: {stamp}");
        return int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 3_600_000
             + int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) * 60_000
             + int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) * 1_000
             + int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
    }

    // ---- Sample scene text + deterministic "LLM" annotation response ------

    private const string SceneText =
        "Chapter 7 - The Rooftop\n" +
        "The rain arrived before the thunder, drumming on the metal vents of the old school block.\n" +
        "Minh tightened his grip on the railing and looked out over the wet city.\n" +
        "\"We should not be here,\" Lan whispered behind him.";

    private const string FakeAnnotationJson =
        """
        {"chunks":[
          {"speaker":"NARRATOR","text":"The rain arrived before the thunder, drumming on the metal vents of the old school block.","emotion":"tense","intensity":0.6,"instruct":"low, steady"},
          {"speaker":"Minh","text":"Minh tightened his grip on the railing and looked out over the wet city.","emotion":"tense","intensity":0.7,"instruct":"urgent","pause_ms":450},
          {"speaker":"Lan","text":"We should not be here.","emotion":"fear","intensity":0.8,"instruct":"whispered"}
        ],
        "scene":{"mood":"Tense","ambience":"rain on metal","location":"school rooftop","characters":["Minh","Lan"]},
        "summary":"Rain falls over the school rooftop as Minh and Lan realize they should not be there."}
        """;

    /// <summary>
    /// The full pipeline in one test: every stage uses the real product code.
    /// </summary>
    [Fact]
    public async Task EndToEnd_ProjectToRssFeed_all_artifacts_exist_and_are_well_formed()
    {
        // ---- Stage 1: create project ---------------------------------------
        var store = new ProjectStore(_factory);
        var project = await store.CreateProjectAsync("Integration Smoke", "end-to-end wiring");
        Assert.True(project.Id > 0);

        // ---- Stage 2: annotation parse (real deterministic parser) ----------
        var sections = NovelSectionSplitter.Split(SceneText);
        Assert.NotEmpty(sections);

        var annotation = AnnotationPromptBuilder.TryParse(FakeAnnotationJson, sectionIndex: 0);
        Assert.Equal(3, annotation.Chunks.Count);
        Assert.Equal("Minh", annotation.Chunks[1].Speaker);
        Assert.NotNull(annotation.Scene);

        // Sliding-window scene memory absorbs the parse.
        var accumulator = new SceneSummaryAccumulator();
        accumulator.Absorb(annotation, sections[0].Text);
        Assert.Equal(1, accumulator.SceneCount);
        Assert.Contains("Minh", accumulator.KnownCharacters);
        Assert.Contains("Lan", accumulator.KnownCharacters);

        // AnnotationStudio cue -> the project's chapter-indexed rows (2 speakers + narrator).
        var cue = SceneCueInference.FromAnnotation(annotation);
        Assert.NotNull(cue);

        var chunks = annotation.Chunks
            .Select(c => new ScriptChunk(
                Id: 0, c.Speaker, c.Text, c.Emotion, c.Intensity, c.Instruct,
                Status: "pending", PauseAfterMs: c.PauseMs))
            .ToList();
        Assert.Equal(3, chunks.Count);

        // ---- Stage 3: persist rows with ChapterIndex ------------------------
        var rows = await store.InsertChapterScriptAsync(project.Id, chapterIndex: 0, chunks);
        Assert.Equal(3, rows.Count);
        Assert.All(rows, r =>
        {
            Assert.Equal(project.Id, r.ProjectId);
            Assert.Equal(0, r.ChapterIndex);
            Assert.Equal("pending", r.Status);
        });

        // Speaker characters were added by the chapter-insert path.
        var characters = await store.GetCharactersAsync(project.Id);
        Assert.Contains(characters, c => c.Name == "Minh");
        Assert.Contains(characters, c => c.Name == "Lan");

        // ---- Stage 4: simulate TTS completion ------------------------------
        var chunkWavDir = Path.Combine(_dir, "renders", $"project-{project.Id}");
        var durationsMs = new List<int>(rows.Count);
        var fixedMs = new int[] { 500, 600, 400 }; // deterministic durations
        for (var i = 0; i < rows.Count; i++)
        {
            var wavPath = Path.Combine(chunkWavDir, $"chunk_{rows[i].Id:D4}.wav");
            WriteSyntheticWav(wavPath, AudioMixer.VoiceSampleRate, fixedMs[i]);
            durationsMs.Add(fixedMs[i]);
            AssertWavWellFormed(wavPath);
        }

        // Flip rows to done through the real store (RenderStore-style update).
        await using (var db = _factory.CreateDbContext())
        {
            var ids = rows.Select(r => r.Id).ToList();
            await db.ScriptRows
                .Where(r => ids.Contains(r.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, "done"));
        }
        var doneRows = await store.GetScriptRowsAsync(project.Id);
        Assert.All(doneRows, r => Assert.Equal("done", r.Status));

        // ---- Stage 5: take recording via the REAL EditorTakeService ---------
        var options = new TtsOptions(
            Mode: "stub", Device: "cpu", Language: "vi-VN",
            Voice: "default-voice", Seed: null);
        var progress = new UiProgress();
        await using (var takeService = new EditorTakeService(
            _factory, progress, wavRoots: [Path.Combine(_dir, "renders")], optionsProvider: () => options))
        {
            await takeService.StartAsync();
            foreach (var row in rows)
            {
                var takeId = await takeService.SaveTakeForChunkAsync(row.Id);
                Assert.NotNull(takeId);
                Assert.True(takeId > 0);
            }

            // Re-render no-op: same wav path must not grow duplicate takes.
            var firstId = await takeService.SaveTakeForChunkAsync(rows[0].Id);
            Assert.Equal(firstId, await takeService.SaveTakeForChunkAsync(rows[0].Id));

            // Each row's active take is its own wav, keyed by content hash.
            var takeStore = new TakeStore(_factory);
            foreach (var row in rows)
            {
                var key = ChunkTakeKeys.ForRow(row, options, resolvedVoice: null);
                var active = await takeStore.GetActiveTakeAsync(key.ChunkHash, key.VoiceParamsHash);
                Assert.NotNull(active);
                Assert.EndsWith($"chunk_{row.Id:D4}.wav", active!.WavPath);
            }
            var recent = await takeStore.ListRecentAsync();
            Assert.Equal(3, recent.Count);
        }

        // ---- Stage 6: voice-only mix via the REAL AudioMixer ----------------
        var renderedClips = rows
            .Select((r, i) => new RenderedClip(
                r.Id,
                Path.Combine(chunkWavDir, $"chunk_{r.Id:D4}.wav"),
                durationsMs[i], r.Text, r.Speaker))
            .ToList();

        // SoundStage cue per chunk, parsed the way the render path parses annotator JSON.
        using var cueDoc = JsonDocument.Parse(
            """{"cues":[{"mood":"Tense","ambience":null},{"mood":"same","ambience":"rain on metal"},{"mood":"same","ambience":"none"}]}""");
        var soundCues = new List<SoundStage.SceneCue?>();
        var prevMood = SceneMood.None;
        string? prevAmbience = null;
        foreach (var el in cueDoc.RootElement.GetProperty("cues").EnumerateArray())
        {
            var parsed = SoundStage.SceneCue.Parse(el, prevMood, prevAmbience);
            prevMood = parsed.Mood;
            prevAmbience = parsed.Ambience;
            soundCues.Add(parsed);
        }

        var plannedDurations = AudioNovelify.Uno.Services.OutputPlan.ComputeDurationsMs(renderedClips);
        Assert.Equal(3, plannedDurations.Count);
        // 24 kHz mono 16-bit: 48 bytes/ms. 500ms of voice is exactly 44100 samples of data.
        Assert.True(plannedDurations.All(d => d >= 400 && d <= 700),
            $"Measured durations out of expected band: {string.Join(",", plannedDurations)}");

        var voiceTracks = AudioNovelify.Uno.Services.OutputPlan
            .BuildVoiceTracks(renderedClips, AudioNovelify.Uno.Services.OutputPlan.PadCues(soundCues, rows.Count), plannedDurations);
        Assert.Equal(3, voiceTracks.Count);
        // Voice-only: no library, so no music bed; tracks start at Timeline gap offsets.
        var mixer = new AudioMixer();
        var totalMs = AudioMixer.ComputeTotalMs(voiceTracks);
        Assert.True(totalMs >= durationsMs.Sum() + Timeline.PauseBetweenSpeakersMs * 2,
            "Total mix length should cover all voices plus speaker-change gaps.");

        var mixedWav = Path.Combine(_dir, "output", "episode_mix.wav");
        mixer.Mix(voiceTracks, mixedWav);
        AssertWavWellFormed(mixedWav);
        var mixedBytes = new FileInfo(mixedWav).Length;
        Assert.True(mixedBytes > 44100 * 2 * 2, "Mixed wav should contain at least 2s of stereo 16-bit audio.");

        // ---- Stage 7: Timeline + SrtWriter ----------------------------------
        var starts = Timeline.ComputeStarts(
            chunks.Select((c, i) => c with { Id = rows[i].Id }).ToList(), durationsMs);
        // Gap after a chunk = its explicit PauseAfterMs when set, else the
        // speaker-change/same-speaker default. Chunk[1] carries pause_ms:450
        // from the annotation JSON, so its gap is 450, not PauseBetweenSpeakers.
        Assert.Equal(0, starts[0]);
        var gap1 = chunks[0].PauseAfterMs ?? Timeline.PauseBetweenSpeakersMs;
        var gap2 = chunks[1].PauseAfterMs ?? Timeline.PauseBetweenSpeakersMs;
        Assert.Equal(durationsMs[0] + gap1, starts[1]);
        Assert.Equal(durationsMs[0] + gap1 + durationsMs[1] + gap2, starts[2]);

        var srtText = SrtWriter.FromChunks(
            chunks.Select((c, i) => c with { Id = rows[i].Id }).ToList(), durationsMs, includeSpeakerLabels: true);
        AssertSrtWellFormed(srtText);
        var srtPath = Path.Combine(_dir, "output", "episode.srt");
        await File.WriteAllBytesAsync(srtPath, SrtWriter.ToUtf8Bytes(srtText));
        Assert.True(new FileInfo(srtPath).Length > 0);

        // ---- Stage 8: OutputPlan / SrtExportPlanner paths -------------------
        var plannerSrt = AudioNovelify.Uno.Services.SrtExportPlanner.BuildSrt(
            chunks.Select((c, i) => c with { Id = rows[i].Id }).ToList(), durationsMs);
        AssertSrtWellFormed(plannerSrt);
        // Same timeline rules as the merge path: identical cue count.
        Assert.Equal(
            Regex.Matches(srtText, @"-->").Count,
            Regex.Matches(plannerSrt, @"-->").Count);

        // ---- Stage 9: Distribution RSS feed ---------------------------------
        var mp3StandIn = Path.Combine(_dir, "output", "episode.mp3");
        // No ffmpeg: the enclosure is the mixed wav renamed; only metadata matters for the feed.
        File.Copy(mixedWav, mp3StandIn, overwrite: true);
        var episodes = new List<EpisodeMetadata>
        {
            new()
            {
                Series = "Integration Smoke",
                EpisodeNumber = 1,
                Title = "The Rooftop & \"The Rain\"",
                Description = "Minh <and> Lan on a rooftop.",
                PublishedUtc = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero),
                EnclosureUrl = "https://example.invalid/episodes/ep1.mp3",
                EnclosureLengthBytes = new FileInfo(mp3StandIn).Length,
                Duration = TimeSpan.FromMilliseconds(totalMs),
            },
        };
        var feedXml = RssFeedGenerator.BuildFeed(
            "Integration Smoke Series", "End-to-end wiring smoke", "https://example.invalid/feed.xml", episodes);
        var feedPath = Path.Combine(_dir, "output", "feed.xml");
        await File.WriteAllTextAsync(feedPath, feedXml, Encoding.UTF8);

        // Well-formed XML with the expected shape.
        using var feedCheck = File.OpenRead(feedPath);
        var doc = XDocument.Load(feedCheck);
        Assert.Equal("rss", doc.Root!.Name.LocalName);
        var items = doc.Root.Element("channel")!.Elements("item").ToList();
        Assert.Single(items);
        var enclosure = items[0].Element("enclosure")!;
        Assert.Equal("audio/mpeg", enclosure.Attribute("type")!.Value);
        Assert.Equal(new FileInfo(mp3StandIn).Length.ToString(CultureInfo.InvariantCulture),
            enclosure.Attribute("length")!.Value);
        // XML-escaped round trip proves the ampersand/quote title survived.
        Assert.Contains("&", items[0].Element("title")!.Value);
        Assert.Contains("<", items[0].Element("description")!.Value);
    }
}