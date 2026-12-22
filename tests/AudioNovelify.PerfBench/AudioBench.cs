using AudioNovelify.Core;
using AudioNovelify.Infrastructure;
using AudioNovelify.Infrastructure.Qa;
using AudioNovelify.SoundStage;
using NAudio.Wave;

namespace AudioNovelify.PerfBench;

/// <summary>
/// Audio-layer benchmarks: AudioMerger combine 100 x 5s wavs, SoundStage
/// AudioMixer with ducking on 100 chunks, ChunkQaService x100 wavs,
/// SrtWriter x10k cues.
/// </summary>
public static class AudioBench
{
    public static async Task RunAsync()
    {
        // ---- AudioMerger: combine 100 x 5s wavs ----
        var wavs = Fixtures.GenerateWavs("merge", 100, durationMs: 5000);
        var chunks = Fixtures.Chunks(100);
        var mergeOut = Path.Combine(Fixtures.ScratchRoot, "merged.wav");

        await Bench.RunAsync(
            "Audio", "AudioMerger.CombineWithPauses 100x5s", "AudioMerger",
            iterations: 5, opsPerIteration: 100,
            syncAction: () =>
            {
                AudioMerger.CombineWithPauses(wavs, chunks, mergeOut);
                GC.KeepAlive(File.Exists(mergeOut));
            },
            extras: e =>
            {
                var info = new FileInfo(mergeOut);
                e["outputBytes"] = info.Exists ? info.Length : 0;
            });

        // ---- AudioMixer with ducking on 100 chunks ----
        // A small mood library so AddMusicBeds/AddAmbience/AddSfx resolve real
        // assets and the ducking envelope actually gets exercised.
        var libDir = Path.Combine(Fixtures.ScratchRoot, "moodlib");
        var moodFile = Fixtures.GenerateBedWav(Path.Combine(libDir, "mood"), "battle.wav", durationMs: 60_000);
        var ambienceFile = Fixtures.GenerateBedWav(Path.Combine(libDir, "ambience"), "rain.wav", durationMs: 60_000);
        var sfxFile = Fixtures.GenerateBedWav(Path.Combine(libDir, "sfx"), "thunder.wav", durationMs: 3000);
        File.WriteAllText(Path.Combine(libDir, "manifest.json"), """
            [
              { "file": "mood/battle.wav", "tags": ["mood", "Battle"], "license": "CC0", "attribution": "" },
              { "file": "ambience/rain.wav", "tags": ["rain"], "license": "CC0", "attribution": "" },
              { "file": "sfx/thunder.wav", "tags": ["sfx"], "license": "CC0", "attribution": "" }
            ]
            """);
        var library = MoodLibrary.Load(libDir);
        var mixer = new AudioMixer(library);

        var mixTracks = new List<VoiceTrack>(100);
        var startMs = 0;
        foreach (var wav in wavs)
        {
            var cue = new SceneCue(
                SceneMood.Battle, "rain",
                new[] { new SfxEvent("thunder", 1000) });
            mixTracks.Add(new VoiceTrack(wav, startMs, cue));
            startMs += 5250; // 5s chunk + 250ms same-speaker gap
        }
        var mixOut = Path.Combine(Fixtures.ScratchRoot, "mixed.wav");

        await Bench.RunAsync(
            "Audio", "AudioMixer.Mix 100 chunks + ducking", "AudioMixer",
            iterations: 3, opsPerIteration: 100,
            syncAction: () => mixer.Mix(mixTracks, mixOut),
            extras: e =>
            {
                var info = new FileInfo(mixOut);
                e["outputBytes"] = info.Exists ? info.Length : 0;
                e["durationSec"] = startMs / 1000.0;
            });

        // Ducking envelope math alone (pure): separates DSP cost from I/O cost.
        var totalSamples = (int)(startMs * AudioMixer.BedSampleRate / 1000.0) + AudioMixer.BedSampleRate;
        var spans = mixTracks.Select(t => (t.StartMs, t.StartMs + 5000)).ToList();
        await Bench.RunAsync(
            "Audio", "DuckingEnvelope.Compute (pure)", "DuckingEnvelope",
            iterations: 20, opsPerIteration: 1,
            syncAction: () =>
            {
                var env = DuckingEnvelope.Compute(
                    totalSamples, AudioMixer.BedSampleRate, spans,
                    0.5, 0.125, AudioMixer.AttackSeconds, AudioMixer.ReleaseSeconds);
                GC.KeepAlive(env);
            },
            extras: e => e["samples"] = totalSamples);

        // ---- ChunkQaService x100 wavs ----
        var qa = new ChunkQaService();
        var qaTexts = Fixtures.ScriptLines(100);
        await Bench.RunAsync(
            "Audio", "ChunkQaService.Inspect x100 wavs", "ChunkQaService",
            iterations: 5, opsPerIteration: 100,
            syncAction: () =>
            {
                for (var i = 0; i < wavs.Count; i++)
                {
                    var verdict = qa.Inspect(wavs[i], qaTexts[i]);
                    GC.KeepAlive(verdict);
                }
            });

        // ---- SrtWriter x10k cues ----
        var srtChunks = Fixtures.Chunks(10_000);
        var durations = new int[10_000];
        for (var i = 0; i < durations.Length; i++) durations[i] = 2000 + (i % 7) * 250;

        await Bench.RunAsync(
            "Audio", "SrtWriter.FromChunks 10k cues", "SrtWriter",
            iterations: 20, opsPerIteration: 10_000,
            syncAction: () =>
            {
                var srt = SrtWriter.FromChunks(srtChunks, durations);
                GC.KeepAlive(srt);
            },
            extras: e => e["cues"] = 10_000);

        await Bench.RunAsync(
            "Audio", "SrtWriter.ToUtf8Bytes 10k cues", "SrtWriter",
            iterations: 20, opsPerIteration: 10_000,
            syncAction: () =>
            {
                var srt = SrtWriter.FromChunks(srtChunks, durations);
                var bytes = SrtWriter.ToUtf8Bytes(srt);
                GC.KeepAlive(bytes);
            },
            extras: e => e["cues"] = 10_000);
    }
}