using AudioNovelify.AnnotationStudio;
using AudioNovelify.AnnotationStudio.Parsing;
using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.Infrastructure.Qa;
using AudioNovelify.Infrastructure.Takes;
using AudioNovelify.SoundStage;
using Xunit;
using Xunit.Abstractions;

namespace AudioNovelify.E2E.Tests;

/// <summary>
/// End-to-end pipeline scenario over real product code (no mocks of product
/// types; only the HTTP transport is stubbed for the simulated TTS lane):
/// project create -> rows -> deterministic annotation parsing -> persist with
/// ChapterIndex -> simulated TTS (synthetic wavs through TtsGateway + stub)
/// -> QA (flagged + clean verdicts) -> loudnorm args -> take save/switch
/// -> voice-only mix -> timeline -> SRT. Every artifact is asserted.
/// </summary>
public sealed class PipelineE2E(ITestOutputHelper output)
{
    private const string BookText =
        "Chapter 1: The Rooftop\n" +
        "Rain hammered the metal railing. Minh stepped onto the rooftop and found Lan waiting there.\n" +
        "\"You came,\" Lan said, her voice barely above the rain.\n" +
        "\"I promised,\" Minh answered. \"I keep my promises.\"\n";

    /// <summary>Stub transport: returns synthetic PCM so SpeakAsync yields a real wav.</summary>
    private sealed class StubTtsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // 16-bit mono PCM at 24 kHz, ~0.6 s of a low tone: valid audio,
            // no clipping, length sane for a one-line chunk.
            const int sampleRate = 24_000;
            const int samples = (int)(sampleRate * 0.6);
            var pcm = new byte[samples * 2];
            for (var i = 0; i < samples; i++)
            {
                var v = (short)(0.25 * short.MaxValue * Math.Sin(2 * Math.PI * 220 * i / sampleRate));
                pcm[2 * i] = (byte)(v & 0xFF);
                pcm[2 * i + 1] = (byte)(v >> 8);
            }

            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(pcm),
            };
            return Task.FromResult(response);
        }
    }

    [Fact]
    public async Task FullPipeline_ProducesEveryArtifact()
    {
        var workDir = Path.Combine(Path.GetTempPath(), "AudioNovelifyE2E", "pipeline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var db = await TempDb.CreateAsync(nameof(PipelineE2E));
        var store = new ProjectStore(db.Factory);

        // ---- 1. Project create + rows ----
        var project = await store.CreateProjectAsync("E2E Novel", "end-to-end scenario");
        Assert.True(project.Id > 0);

        // ---- 2. Deterministic annotation (parsing, no LLM) ----
        var sections = NovelSectionSplitter.Split(BookText);
        Assert.NotEmpty(sections);
        var chapterSection = sections.Single(s => s.Title is not null && s.Title.Contains("Rooftop"));

        var lineTyper = new LineTyper();
        var parsed = lineTyper.Parse(chapterSection.Text, defaultSpeaker: "NARRATOR");
        Assert.NotEmpty(parsed);
        Assert.Contains(parsed, p => p.Kind == LineKind.Dialogue);
        Assert.Contains(parsed, p => p.Kind == LineKind.Narration);

        var chunks = new List<ScriptChunk>();
        var id = 1;
        foreach (var line in parsed)
            chunks.Add(lineTyper.ToChunk(line, id++, 0.0));
        Assert.All(chunks, c => Assert.False(string.IsNullOrWhiteSpace(c.Text)));
        Assert.Contains(chunks, c => c.Speaker == "NARRATOR");

        // ---- 3. Persist with ChapterIndex ----
        var rows = await store.InsertChapterScriptAsync(project.Id, 0, chunks);
        Assert.Equal(chunks.Count, rows.Count);
        Assert.All(rows, r => Assert.Equal(0, r.ChapterIndex));

        var loaded = await store.GetScriptRowsAsync(project.Id);
        Assert.All(loaded, r => Assert.Equal(0, r.ChapterIndex));
        Assert.Equal(chunks.Count, loaded.Count);
        output.WriteLine($"Persisted {loaded.Count} rows with ChapterIndex=0.");

        // ---- 4. Simulated TTS through the real gateway (stub transport) ----
        var gateway = new TtsGateway(
            new HttpClient(new StubTtsHandler()),
            () => new TtsProviderSettings(
                TtsProviderKind.ElevenLabs,
                "https://api.elevenlabs.invalid/v1",
                "fake-key-for-transport-stub",
                "eleven_multilingual_v2",
                "21m00Tcm4TlvDq8ikWAM"));

        var wavDir = Path.Combine(workDir, "wavs");
        Directory.CreateDirectory(wavDir);
        var durations = new List<int>(chunks.Count);
        for (var i = 0; i < chunks.Count; i++)
        {
            var wavBytes = await gateway.SpeakAsync(
                chunks[i],
                new TtsOptions("standard", "cpu", "en", "Ryan", Seed: 42));
            var wavPath = Path.Combine(wavDir, $"chunk_{chunks[i].Id:D4}.wav");
            await File.WriteAllBytesAsync(wavPath, wavBytes);
            Assert.True(File.Exists(wavPath));
            Assert.True(new FileInfo(wavPath).Length > 44); // RIFF header + payload

            using var reader = new NAudio.Wave.AudioFileReader(wavPath);
            durations.Add((int)reader.TotalTime.TotalMilliseconds);
        }
        output.WriteLine($"Rendered {durations.Count} synthetic takes.");

        // ---- 5. QA: flagged and clean paths ----
        var qa = new ChunkQaService();

        var badWav = SyntheticAudio.WriteWavWithEdgeSilence(wavDir, "bad_edges.wav");
        var badVerdict = qa.Inspect(badWav, "This line has enough characters to pass the duration sanity band.");
        Assert.Equal(QaStatus.Flag, badVerdict.Status);
        Assert.Contains(badVerdict.Flags, f => f.StartsWith("SilenceAtStart", StringComparison.Ordinal));
        Assert.Contains(badVerdict.Flags, f => f.StartsWith("SilenceAtEnd", StringComparison.Ordinal));

        var cleanWav = SyntheticAudio.WriteSpeechLikeWav(wavDir, "clean.wav",
            "The rain finally stopped and the city below began to glow with a thousand lights.");
        var cleanVerdict = qa.Inspect(cleanWav,
            "The rain finally stopped and the city below began to glow with a thousand lights.");
        Assert.Equal(QaStatus.Ok, cleanVerdict.Status);
        Assert.Empty(cleanVerdict.Flags);
        Assert.True(cleanVerdict.MeasuredDurationMs > 0);
        output.WriteLine($"QA clean pass: {cleanVerdict.MeasuredDurationMs:F0} ms, 0 flags.");

        // Persist both verdicts into the QA report.
        var qaStore = new QaReportStore(Path.Combine(workDir, "data"));
        await qaStore.AppendAsync(badVerdict, chunkId: 1);
        await qaStore.AppendAsync(cleanVerdict, chunkId: 2);
        var report = qaStore.Load();
        Assert.Equal(2, report.Count);
        Assert.True(File.Exists(qaStore.ReportPath));

        // ---- 6. Loudnorm arguments (deterministic, no ffmpeg needed) ----
        var target = LoudnessTarget.Audiobook;
        var measured = new LoudnessMeasurement(InputI: -23.1, InputTp: -6.2, InputLra: 8.4);
        var measurePsi = LoudnormCommandBuilder.BuildMeasurePass("ffmpeg", cleanWav, target, new FakeFfmpegLocator());
        Assert.Contains("loudnorm=I=-18:TP=-2:LRA=10:print_format=json", measurePsi.ArgumentList);

        var applyPsi = LoudnormCommandBuilder.BuildApplyPass("ffmpeg", cleanWav,
            Path.Combine(wavDir, "clean.norm.wav"), target, measured, new FakeFfmpegLocator());
        var filterArg = applyPsi.ArgumentList.Single(a => a.StartsWith("loudnorm=I="));
        Assert.Contains("linear=true", filterArg);
        Assert.Contains("measured_I=-23.1", filterArg);
        Assert.Contains("measured_TP=-6.2", filterArg);
        Assert.Contains("measured_LRA=8.4", filterArg);

        // Also exercise the measurement parser with realistic ffmpeg stderr.
        var parsedMeasurement = LoudnormCommandBuilder.ParseMeasurement(
            "[Parsed_loudnorm_0 @ 0x1] loudnorm printed dump:\n" +
            "{\n\t\"input_i\" : \"-23.10\",\n\t\"input_tp\" : \"-6.20\",\n\t\"input_lra\" : \"8.40\"\n}\n");
        Assert.Equal(-23.1, parsedMeasurement.InputI, 3);
        Assert.Equal(-6.2, parsedMeasurement.InputTp, 3);

        // ---- 7. Take store: save, switch, no-ops ----
        var takeStore = new TakeStore(db.Factory);
        var key = TakeKeyBuilder.Build(chunks[0].Text, chunks[0].Speaker, chunks[0].Emotion,
            new Dictionary<string, string> { ["voice"] = "Ryan", ["model"] = "eleven_multilingual_v2" });

        var take1Path = Path.Combine(wavDir, "take1.wav");
        var take2Path = Path.Combine(wavDir, "take2.wav");
        File.Copy(durations.Count > 0 ? Path.Combine(wavDir, $"chunk_{chunks[0].Id:D4}.wav") : cleanWav, take1Path, true);
        File.Copy(cleanWav, take2Path, true);

        var take1Id = await takeStore.SaveTakeAsync(key.ChunkHash, key.VoiceParamsHash, take1Path);
        var take2Id = await takeStore.SaveTakeAsync(key.ChunkHash, key.VoiceParamsHash, take2Path);
        Assert.NotEqual(take1Id, take2Id);

        // Saving the identical path again is a no-op.
        var take1IdAgain = await takeStore.SaveTakeAsync(key.ChunkHash, key.VoiceParamsHash, take1Path);
        Assert.Equal(take1Id, take1IdAgain);

        var active = await takeStore.GetActiveTakeAsync(key.ChunkHash, key.VoiceParamsHash);
        Assert.NotNull(active);
        Assert.Equal(take2Id, active!.Id); // newest save is active

        // Switch back to take 1.
        var switched = await takeStore.SetActiveTakeAsync(take1Id);
        Assert.True(switched);
        active = await takeStore.GetActiveTakeAsync(key.ChunkHash, key.VoiceParamsHash);
        Assert.Equal(take1Id, active!.Id);

        var allTakes = await takeStore.GetTakesForHashAsync(key.ChunkHash);
        Assert.Equal(2, allTakes.Count);
        output.WriteLine($"Take family {key.ChunkHash[..8]}…: {allTakes.Count} takes, switched active take verified.");

        // ---- 8. Mixer: voice-only mix of the synthetic takes ----
        var mixer = new AudioMixer();
        var mixedPath = Path.Combine(workDir, "mixed_voice_only.wav");
        var tracks = new List<VoiceTrack>
        {
            new(take1Path, StartMs: 0),
            new(take2Path, StartMs: 1500),
        };
        mixer.Mix(tracks, mixedPath);
        Assert.True(File.Exists(mixedPath));
        using (var mixedReader = new NAudio.Wave.AudioFileReader(mixedPath))
        {
            Assert.True(mixedReader.TotalTime.TotalMilliseconds >= 1500);
            Assert.Equal(2, mixedReader.WaveFormat.Channels); // 44.1 kHz stereo output
        }
        output.WriteLine($"Mixed {tracks.Count} voice tracks -> {mixedPath}");

        // ---- 9. Timeline starts ----
        var starts = Timeline.ComputeStarts(chunks, durations);
        Assert.Equal(chunks.Count, starts.Count);
        Assert.Equal(0, starts[0]);
        for (var i = 1; i < chunks.Count; i++)
        {
            var expectedMin = starts[i - 1] + durations[i - 1];
            Assert.True(starts[i] >= expectedMin,
                $"chunk {i} starts at {starts[i]} which is before the previous chunk ends ({expectedMin}).");
        }

        // ---- 10. SRT artifact ----
        var srt = SrtWriter.FromChunks(chunks, durations, includeSpeakerLabels: true);
        Assert.Contains("-->", srt);
        Assert.Contains("00:00:00,000", srt);
        var srtPath = Path.Combine(workDir, "captions.srt");
        await File.WriteAllTextAsync(srtPath, srt);
        var srtBytes = SrtWriter.ToUtf8Bytes(srt);
        await File.WriteAllBytesAsync(Path.Combine(workDir, "captions.nobom.srt"), srtBytes);
        Assert.True(new FileInfo(srtPath).Length > 0);
        Assert.All(srtBytes.Take(3), b => Assert.NotEqual((byte)0xEF, b)); // no UTF-8 BOM
        Assert.Equal(srt, await File.ReadAllTextAsync(srtPath));
        output.WriteLine($"SRT written: {srt.Split('\n').Length} lines.");

        output.WriteLine("Pipeline E2E complete: rows, wavs, QA report, loudnorm args, takes, mix, timeline, SRT.");
    }
}