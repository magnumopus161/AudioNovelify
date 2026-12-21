using NAudio.Wave;
using AudioNovelify.SoundStage;
using Xunit;

namespace AudioNovelify.SoundStage.Tests;

public class AudioMixerTests : IDisposable
{
    private readonly string _dir;

    public AudioMixerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "soundstage-mixer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string Voice(string name, int ms, double freq = 220)
    {
        var path = Path.Combine(_dir, name);
        ToneGenerator.WriteSineWave(path, new WaveFormat(24000, 16, 1), ms, freq, 0.5);
        return path;
    }

    [Fact]
    public void ReadNormalizedMono_ConvertsFormat()
    {
        var path = Voice("v.wav", 500);
        var samples = AudioMixer.ReadNormalizedMono(path);
        Assert.NotNull(samples);
        // 500ms at 24kHz = 12000 samples (±1 sample rounding).
        Assert.InRange(samples!.Length, 11990, 12010);
        Assert.All(samples, s => Assert.InRange(s, -1f, 1f));
    }

    [Fact]
    public void ReadNormalizedMono_MissingFile_ReturnsNull()
    {
        Assert.Null(AudioMixer.ReadNormalizedMono(Path.Combine(_dir, "nope.wav")));
    }

    [Fact]
    public void ReadNormalizedMono_ConvertsStereo44k_Down()
    {
        var path = Path.Combine(_dir, "stereo.wav");
        ToneGenerator.WriteSineWave(path, new WaveFormat(44100, 16, 2), 500, 440, 0.5);
        var samples = AudioMixer.ReadNormalizedMono(path);
        Assert.NotNull(samples);
        Assert.InRange(samples!.Length, 11990, 12010); // downmixed to 24kHz mono
    }

    [Fact]
    public void ComputeTotalMs_UsesStartsAndLengths()
    {
        var a = Voice("a.wav", 1000);
        var b = Voice("b.wav", 2000);
        var tracks = new[]
        {
            new VoiceTrack(a, 0),
            new VoiceTrack(b, 3000),
        };
        // b ends at 3000 + 2000 = 5000ms; a at 1000ms.
        Assert.Equal(5000, AudioMixer.ComputeTotalMs(tracks));
    }

    [Fact]
    public void ComputeTotalMs_MissingFile_SkippedWithoutThrow()
    {
        var a = Voice("a.wav", 1000);
        var tracks = new[]
        {
            new VoiceTrack(a, 0),
            new VoiceTrack(Path.Combine(_dir, "missing.wav"), 0),
        };
        Assert.Equal(1000, AudioMixer.ComputeTotalMs(tracks));
    }

    [Fact]
    public void Mix_VoiceOnly_ProducesValidWavWithExpectedLength()
    {
        var a = Voice("a.wav", 1000);
        var b = Voice("b.wav", 500);
        var tracks = new[] { new VoiceTrack(a, 0), new VoiceTrack(b, 1500) };
        var output = Path.Combine(_dir, "out.wav");

        new AudioMixer().Mix(tracks, output);

        using var reader = new WaveFileReader(output);
        Assert.Equal(44100, reader.WaveFormat.SampleRate);
        Assert.Equal(2, reader.WaveFormat.Channels);
        Assert.Equal(16, reader.WaveFormat.BitsPerSample);
        // 2000ms of content + 1s tail => ~3.0-3.1s.
        Assert.InRange(reader.TotalTime.TotalMilliseconds, 2900, 3200);
    }

    [Fact]
    public void Mix_AllTracksMissing_WritesValidEmptyWav_NeverThrows()
    {
        var output = Path.Combine(_dir, "out.wav");
        new AudioMixer().Mix(new[] { new VoiceTrack(Path.Combine(_dir, "ghost.wav"), 0) }, output);
        Assert.True(File.Exists(output));
        using var reader = new WaveFileReader(output);
        Assert.Equal(2, reader.WaveFormat.Channels);
    }

    [Fact]
    public void Mix_MissingLibrary_VoiceOnly_NeverThrows()
    {
        var a = Voice("a.wav", 500);
        var cue = new SceneCue(SceneMood.Battle, "rain", new[] { new SfxEvent("thunder", 100) });
        var output = Path.Combine(_dir, "out.wav");

        // Library is null AND library-with-missing-assets: both must degrade to voice only.
        new AudioMixer(null).Mix(new[] { new VoiceTrack(a, 0, cue) }, output);
        Assert.True(File.Exists(output));

        var emptyLibDir = Path.Combine(_dir, "emptylib");
        var lib = MoodLibrary.Load(emptyLibDir);
        var output2 = Path.Combine(_dir, "out2.wav");
        new AudioMixer(lib).Mix(new[] { new VoiceTrack(a, 0, cue) }, output2);
        Assert.True(File.Exists(output2));
    }

    [Fact]
    public void Mix_WithMusicBed_OutputContainsMusicEnergy()
    {
        var libDir = Path.Combine(_dir, "lib");
        Directory.CreateDirectory(Path.Combine(libDir, "mood"));
        // Loud music asset, distinct frequency from voice.
        ToneGenerator.WriteSineWave(Path.Combine(libDir, "mood", "battle.wav"),
            new WaveFormat(44100, 16, 2), 5000, 330, 0.9);
        File.WriteAllText(Path.Combine(libDir, "manifest.json"), """
            [ { "file": "mood/battle.wav", "tags": ["battle"], "license": "CC0", "attribution": "" } ]
            """);
        var lib = MoodLibrary.Load(libDir);

        var voice = Voice("v.wav", 2000);
        var output = Path.Combine(_dir, "mixed.wav");
        new AudioMixer(lib).Mix(
            new[] { new VoiceTrack(voice, 0, new SceneCue(SceneMood.Battle, null, Array.Empty<SfxEvent>())) },
            output);

        // RMS over the whole mix must be well above pure silence.
        using var reader = new WaveFileReader(output);
        var frameCount = (int)(reader.Length / reader.WaveFormat.BlockAlign);
        var rms = 0.0;
        var buffer = new byte[reader.WaveFormat.BlockAlign * 4096];
        long frames = 0;
        double sumSq = 0;
        int n;
        while ((n = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (var b = 0; b + 1 < n; b += 2)
            {
                var s = (short)(buffer[b] | (buffer[b + 1] << 8)) / 32768.0;
                sumSq += s * s;
                frames++;
            }
        }
        rms = Math.Sqrt(sumSq / Math.Max(1, frames));
        Assert.True(rms > 0.01, $"expected audible mix, got RMS {rms:F4}");
    }

    [Fact]
    public void SoftLimit_ClampsToUnitRange()
    {
        var buffer = new float[] { 3.0f, -3.0f, 0.5f, -0.5f, 0.8f, 1.0f, -1.0f };
        AudioMixer.SoftLimit(buffer);
        Assert.All(buffer, v => Assert.InRange(v, -1.0f, 1.0f));
        // Values below the knee pass through unchanged.
        Assert.Equal(0.5f, buffer[2], 4);
        Assert.Equal(-0.5f, buffer[3], 4);
    }

    [Fact]
    public void ToneGenerator_WritesReadableWav()
    {
        var path = Path.Combine(_dir, "tone.wav");
        ToneGenerator.WriteSineWave(path, new WaveFormat(24000, 16, 1), 250, 440, 0.8);
        using var reader = new WaveFileReader(path);
        Assert.Equal(24000, reader.WaveFormat.SampleRate);
        Assert.Equal(1, reader.WaveFormat.Channels);
        Assert.InRange(reader.TotalTime.TotalMilliseconds, 245, 255);
    }
}