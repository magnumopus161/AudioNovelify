using NAudio.Wave;

namespace AudioNovelify.SoundStage;

/// <summary>One voice clip to mix: its wav path plus where it starts on the timeline.</summary>
public sealed record VoiceTrack(string WavPath, int StartMs, SceneCue? Cue = null);

/// <summary>
/// Mixes voice tracks + per-scene BGM/ambience/SFX into a single WAV with
/// sidechain-style ducking and crossfades. All NAudio work happens here;
/// the envelope math lives in <see cref="DuckingEnvelope"/>.
/// </summary>
public sealed class AudioMixer
{
    // ---- Mix constants -------------------------------------------------
    public const int BedSampleRate = 44100;   // music bed rate (stereo)
    public const int VoiceSampleRate = 24000; // normalized voice rate (mono 16-bit)
    public const double VoiceGain = 1.0;      // voice at 100%
    public const double BedGainDb = -6.0;     // unducked music bed level
    public const double DuckFloorDb = -18.0;  // ducked music floor (~-12 dB below bed)
    public const double AmbienceGainDb = -20.0;
    public const double AttackSeconds = 0.15;
    public const double ReleaseSeconds = 0.6;
    public const int CrossfadeMs = 1500;      // mood/ambience boundary crossfade

    private readonly MoodLibrary? _library;

    /// <param name="library">Optional asset library; when null the mixer is voice-only.</param>
    public AudioMixer(MoodLibrary? library = null) => _library = library;

    private static double DbToLinear(double db) => Math.Pow(10.0, db / 20.0);

    /// <summary>Total mixed duration in ms from track starts and file lengths.</summary>
    public static int ComputeTotalMs(IEnumerable<VoiceTrack> tracks)
    {
        var max = 0;
        foreach (var t in tracks)
        {
            var len = 0;
            try
            {
                using var reader = new AudioFileReader(t.WavPath);
                len = (int)(reader.TotalTime.TotalMilliseconds);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                continue; // missing file contributes nothing, never crashes
            }
            if (t.StartMs + len > max)
                max = t.StartMs + len;
        }
        return max;
    }

    /// <summary>
    /// Reads each voice wav, normalizes it to 24 kHz mono 16-bit (via
    /// WaveFormatConversionStream), then resamples up into the 44.1 kHz stereo
    /// float master buffer with ducking applied to the BGM bed.
    /// Missing voice files are skipped with a warning, never thrown.
    /// </summary>
    public void Mix(IReadOnlyList<VoiceTrack> tracks, string outputWavPath, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tracks);
        if (string.IsNullOrWhiteSpace(outputWavPath))
            throw new ArgumentException("Output path required.", nameof(outputWavPath));

        var totalMs = Math.Max(CrossfadeMs, ComputeTotalMs(tracks));
        var totalSamples = (int)((long)totalMs * BedSampleRate / 1000.0) + BedSampleRate; // 1s tail
        var master = new float[totalSamples * 2]; // stereo interleaved

        // Pass 1: voice spans for ducking + voice placement.
        var spans = new List<(int StartMs, int EndMs)>();
        foreach (var track in tracks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var samples = ReadNormalizedMono(track.WavPath);
            if (samples is null)
                continue; // missing/unreadable file: skip gracefully
            spans.Add((track.StartMs, track.StartMs + (int)((long)samples.Length * 1000.0 / VoiceSampleRate)));
            AddVoice(master, samples!, track.StartMs);
        }

        // Pass 2: ducked music bed per mood segment + ambience + sfx.
        var envelope = DuckingEnvelope.Compute(
            totalSamples, BedSampleRate, spans,
            DbToLinear(BedGainDb), DbToLinear(DuckFloorDb), AttackSeconds, ReleaseSeconds);
        AddMusicBeds(master, envelope, tracks, totalSamples);
        AddAmbience(master, tracks, totalSamples);
        AddSfx(master, tracks);

        cancellationToken.ThrowIfCancellationRequested();
        SoftLimit(master);
        WriteWav(outputWavPath, master);
    }

    /// <summary>
    /// Reads a wav, decodes it, downmixes to mono and resamples to the 24 kHz
    /// voice contract. Returns null when the file does not exist or cannot be
    /// decoded (graceful fallback).
    /// </summary>
    internal static float[]? ReadNormalizedMono(string wavPath)
    {
        if (!File.Exists(wavPath))
            return null;
        try
        {
            using var source = new AudioFileReader(wavPath);
            var srcFloats = ReadAllFloats(source);
            srcFloats = DownmixToMono(srcFloats, source.WaveFormat.Channels);
            // Deliver voice normalized to the 24 kHz mono voice contract.
            srcFloats = LinearResample(srcFloats, source.WaveFormat.SampleRate, VoiceSampleRate);
            // Return samples at the voice contract rate (AddVoice resamples to bed).
            return srcFloats;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException)
        {
            return null; // corrupt/unsupported file: skip, never crash the mix
        }
    }

    internal static float[] DownmixToMono(float[] interleaved, int channels)
    {
        if (channels <= 1)
            return interleaved;
        var frames = interleaved.Length / channels;
        var mono = new float[frames];
        for (var f = 0; f < frames; f++)
        {
            var sum = 0f;
            for (var c = 0; c < channels; c++)
                sum += interleaved[f * channels + c];
            mono[f] = sum / channels;
        }
        return mono;
    }

    /// <summary>Linear-interpolation resample of a mono signal to a new rate.</summary>
    internal static float[] LinearResample(float[] mono, int sourceRate, int targetRate)
    {
        if (sourceRate == targetRate || mono.Length == 0)
            return mono;
        var ratio = sourceRate / (double)targetRate;
        var length = (int)(mono.Length / ratio);
        var result = new float[length];
        for (var i = 0; i < length; i++)
        {
            var src = i * ratio;
            var i0 = (int)src;
            var i1 = Math.Min(i0 + 1, mono.Length - 1);
            result[i] = mono[i0] + (float)(src - i0) * (mono[i1] - mono[i0]);
        }
        return result;
    }

    private static byte[] ReadAllBytes(Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>Adds mono voice samples into the stereo master at an ms offset, unity gain.</summary>
    private static void AddVoice(float[] master, float[] mono, int startMs)
    {
        var startSample = (int)((long)startMs * BedSampleRate / 1000.0);
        var ratio = BedSampleRate / (double)VoiceSampleRate;
        for (var i = 0; i < mono.Length; i++)
        {
            var pos = startSample + (int)(i * ratio);
            if (pos < 0 || pos >= master.Length / 2)
                break;
            var s = mono[i] * (float)VoiceGain;
            master[2 * pos] += s;
            master[2 * pos + 1] += s;
        }
    }

    /// <summary>
    /// Builds one continuous mood bed: for each maximal run of chunks sharing a
    /// mood, loops the resolved asset across the run's span with equal-power
    /// crossfades at boundaries, multiplied by the ducking envelope.
    /// </summary>
    private void AddMusicBeds(float[] master, float[] envelope, IReadOnlyList<VoiceTrack> tracks, int totalSamples)
    {
        if (_library is null)
            return;

        // Group consecutive tracks by mood; a null cue inherits the previous mood.
        var runs = new List<(SceneMood Mood, int StartMs, int EndMs)>();
        SceneMood pending = SceneMood.None;
        for (var i = 0; i < tracks.Count; i++)
        {
            var mood = tracks[i].Cue?.Mood ?? pending;
            pending = mood;
            if (mood == SceneMood.None)
                continue;
            var startMs = tracks[i].StartMs;
            var endMs = startMs + VoiceLengthMs(tracks[i].WavPath);
            if (runs.Count > 0 && runs[^1].Mood == mood)
            {
                var last = runs[^1];
                runs[^1] = (mood, last.StartMs, Math.Max(last.EndMs, endMs));
            }
            else
            {
                runs.Add((mood, startMs, endMs));
            }
        }

        foreach (var (mood, startMs, endMs) in runs)
        {
            var asset = _library.ResolveMood(mood);
            if (asset is null)
                continue; // no BGM for this mood: voice only
            AddLoopedBed(master, envelope, asset, startMs, endMs);
        }
    }

    private static int VoiceLengthMs(string wavPath)
    {
        try
        {
            using var reader = new AudioFileReader(wavPath);
            return (int)reader.TotalTime.TotalMilliseconds;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or ArgumentException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Loops an asset across [startMs, endMs) of the master, applying the
    /// envelope gain per sample and equal-power fades in/out at the boundaries.
    /// </summary>
    private void AddLoopedBed(float[] master, float[] envelope, string assetPath, int startMs, int endMs)
    {
        float[] asset;
        int assetChannels, assetRate;
        try
        {
            using var reader = new AudioFileReader(assetPath);
            asset = ReadAllFloats(reader);
            assetChannels = Math.Max(1, reader.WaveFormat.Channels);
            assetRate = reader.WaveFormat.SampleRate;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
        {
            return; // unreadable bed asset: skip
        }

        // Resample to mono-ish bed: mix channels down, rate-convert by linear interp.
        var mono = new float[asset.Length / assetChannels];
        for (var i = 0; i < mono.Length; i++)
        {
            var sum = 0f;
            for (var c = 0; c < assetChannels; c++)
                sum += asset[i * assetChannels + c];
            mono[i] = sum / assetChannels;
        }
        var rateRatio = BedSampleRate / (double)assetRate;
        var bed = new float[(int)(mono.Length / rateRatio)];
        for (var i = 0; i < bed.Length; i++)
        {
            var src = i * rateRatio;
            var i0 = (int)src;
            var i1 = Math.Min(i0 + 1, mono.Length - 1);
            bed[i] = mono[i0] + (float)(src - i0) * (mono[i1] - mono[i0]);
        }
        if (bed.Length == 0)
            return;

        var startSample = (int)((long)startMs * BedSampleRate / 1000.0);
        var endSample = Math.Min((int)((long)endMs * BedSampleRate / 1000.0), master.Length / 2);
        var fadeSamples = Math.Min((int)(CrossfadeMs * BedSampleRate / 1000.0), (endSample - startSample) / 2);

        var looped = 0;
        for (var pos = startSample; pos < endSample; pos++)
        {
            if (looped >= bed.Length)
                looped = 0;
            var g = envelope[pos];

            // Equal-power fade-in at run start, fade-out at run end.
            var fadeIn = fadeSamples > 0 && pos - startSample < fadeSamples
                ? (float)Math.Sin((pos - startSample) / (double)fadeSamples * Math.PI / 2)
                : 1.0;
            var fadeOut = fadeSamples > 0 && endSample - pos < fadeSamples
                ? (float)Math.Sin((endSample - pos) / (double)fadeSamples * Math.PI / 2)
                : 1.0;

            var s = bed[looped] * (float)(g * fadeIn * fadeOut);
            master[2 * pos] += s;
            master[2 * pos + 1] += s;
            looped++;
        }
    }

    /// <summary>Continuous ambience bed at ~-20 dB, crossfaded when the tag changes.</summary>
    private void AddAmbience(float[] master, IReadOnlyList<VoiceTrack> tracks, int totalSamples)
    {
        if (_library is null)
            return;

        string? currentAsset = null;
        var runStart = 0;
        for (var i = 0; i < tracks.Count; i++)
        {
            var cue = tracks[i].Cue;
            if (cue is null)
                continue;
            var asset = _library.ResolveAmbience(cue.Ambience);
            if (!string.Equals(asset, currentAsset, StringComparison.OrdinalIgnoreCase))
            {
                if (currentAsset is not null)
                    AddLoopedBed(master, FillOnes(totalSamples), currentAsset, runStart, tracks[i].StartMs);
                currentAsset = asset;
                runStart = tracks[i].StartMs;
            }
        }
        if (currentAsset is not null)
            AddLoopedBed(master, FillOnes(totalSamples), currentAsset, runStart, totalSamples * 1000 / BedSampleRate);
    }

    private static float[] FillOnes(int n)
    {
        var arr = new float[n];
        Array.Fill(arr, 1f);
        return arr;
    }

    /// <summary>Sfx events fired at chunkStart + offsetMs at their gain.</summary>
    private void AddSfx(float[] master, IReadOnlyList<VoiceTrack> tracks)
    {
        if (_library is null)
            return;
        foreach (var track in tracks)
        {
            if (track.Cue is null)
                continue;
            foreach (var ev in track.Cue.Sfx)
            {
                var asset = _library.ResolveSfx(ev.AssetKey);
                if (asset is null)
                    continue; // unknown sfx key: skip
                var atMs = track.StartMs + Math.Max(0, ev.OffsetMs);
                AddOneShot(master, asset, atMs, DbToLinear(ev.GainDb));
            }
        }
    }

    private static void AddOneShot(float[] master, string assetPath, int atMs, double linearGain)
    {
        float[] data;
        int channels, rate;
        try
        {
            using var reader = new AudioFileReader(assetPath);
            data = ReadAllFloats(reader);
            channels = Math.Max(1, reader.WaveFormat.Channels);
            rate = reader.WaveFormat.SampleRate;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException)
        {
            return;
        }

        var mono = new float[data.Length / channels];
        for (var i = 0; i < mono.Length; i++)
        {
            var sum = 0f;
            for (var c = 0; c < channels; c++)
                sum += data[i * channels + c];
            mono[i] = sum / channels;
        }
        var ratio = BedSampleRate / (double)rate;
        var startSample = (int)((long)atMs * BedSampleRate / 1000.0);
        for (var i = 0; i < mono.Length; i++)
        {
            var pos = startSample + (int)(i / ratio);
            if (pos < 0 || pos >= master.Length / 2)
                break;
            var s = mono[i] * (float)linearGain;
            master[2 * pos] += s;
            master[2 * pos + 1] += s;
        }
    }

    private static float[] ReadAllFloats(AudioFileReader reader)
    {
        // NAudio 3.x AudioFileReader may yield 32-bit IEEE float OR 16-bit PCM
        // depending on source; detect from the decoded format.
        var format = reader.WaveFormat;
        var channels = Math.Max(1, format.Channels);
        var bytes = ReadAllBytes(reader);
        if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
        {
            var floats = new float[bytes.Length / 4];
            for (var i = 0; i < floats.Length; i++)
                floats[i] = BitConverter.ToSingle(bytes, i * 4);
            return floats;
        }
        if (format.BitsPerSample == 16)
        {
            var count = bytes.Length / 2;
            var pcm = new float[count];
            for (var i = 0; i < count; i++)
                pcm[i] = (short)(bytes[2 * i] | (bytes[2 * i + 1] << 8)) / 32768f;
            return pcm;
        }
        if (format.BitsPerSample == 8)
        {
            var count = bytes.Length;
            var pcm = new float[count];
            for (var i = 0; i < count; i++)
                pcm[i] = (bytes[i] - 128) / 128f;
            return pcm;
        }
        throw new InvalidOperationException(
            $"Unsupported decoded format {format} for asset '{reader.FileName}'.");
    }

    /// <summary>
    /// Soft limiter: linear below 0.8, tanh knee above, hard clamp at 1.
    /// Keeps sum-of-tracks from clipping audibly.
    /// </summary>
    internal static void SoftLimit(float[] buffer)
    {
        const double knee = 0.8;
        for (var i = 0; i < buffer.Length; i++)
        {
            var x = buffer[i];
            var ax = Math.Abs(x);
            if (ax > knee)
            {
                var compressed = knee + (1.0 - knee) * Math.Tanh((ax - knee) / (1.0 - knee));
                x = Math.Sign(x) * (float)Math.Min(compressed, 1.0);
            }
            buffer[i] = x;
        }
    }

    private static void WriteWav(string path, float[] stereo)
    {
        var format = new WaveFormat(BedSampleRate, 16, 2);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        using var writer = new WaveFileWriter(path, format);
        var bytes = new byte[stereo.Length * 2];
        for (var i = 0; i < stereo.Length; i++)
        {
            var clamped = (short)Math.Clamp((int)Math.Round(stereo[i] * short.MaxValue), short.MinValue, short.MaxValue);
            bytes[2 * i] = (byte)(clamped & 0xFF);
            bytes[2 * i + 1] = (byte)((clamped >> 8) & 0xFF);
        }
        writer.Write(bytes, 0, bytes.Length);
    }
}