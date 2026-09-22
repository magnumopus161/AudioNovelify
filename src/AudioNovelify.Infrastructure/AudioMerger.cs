using AudioNovelify.Core;
using NAudio.Wave;

namespace AudioNovelify.Infrastructure;

public static class AudioMerger
{
    public static int PredictTotalMs(IReadOnlyList<ScriptChunk> chunks, IReadOnlyList<int> durationsMs) =>
        Timeline.ComputeStarts(chunks, durationsMs).Last() + durationsMs.Last();

    public static void CombineWithPauses(
        IReadOnlyList<string> wavPaths,
        IReadOnlyList<ScriptChunk> chunks,
        string outputWavPath,
        int pauseBetweenSpeakersMs = Timeline.PauseBetweenSpeakersMs,
        int pauseSameSpeakerMs = Timeline.PauseSameSpeakerMs)
    {
        using var writer = new WaveFileWriter(outputWavPath, new WaveFormat(24000, 16, 1));
        for (var i = 0; i < wavPaths.Count; i++)
        {
            if (i > 0)
            {
                var gap = chunks[i - 1].PauseAfterMs
                    ?? (chunks[i].Speaker == chunks[i - 1].Speaker ? pauseSameSpeakerMs : pauseBetweenSpeakersMs);
                var silenceSamples = 24000 * gap / 1000;
                var silence = new byte[silenceSamples * 2];
                writer.Write(silence, 0, silence.Length);
            }
            using var reader = new WaveFileReader(wavPaths[i]);
            var length = (int)reader.Length;
            var buffer = new byte[length];
            var read = 0;
            while (read < length)
                read += reader.Read(buffer, read, length - read);
            writer.Write(buffer, 0, buffer.Length);
        }
    }
}
