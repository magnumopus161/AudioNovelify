using System.Text.Json;
using System.Text.Json.Serialization;
using NAudio.Wave;

namespace AudioNovelify.SoundStage;

/// <summary>
/// Generates a starter BGM library of synthetic-but-musical beds so the app
/// can demo BGM with zero downloads: short looping WAVs (20-60 s) built from
/// simple chord pads / scales with slow LFOs, filtered-noise rain, low-murmur
/// cafe noise, and gentle ambience beds. All output is 16-bit PCM 44.1 kHz
/// stereo; everything is deterministic (same seed in, same bytes out) and
/// licensed synthetic-CC0 with attribution 'generated'.
/// </summary>
public static class SeedLibrary
{
    /// <summary>Output format for every seeded asset.</summary>
    public static readonly WaveFormat Format = new(44100, 16, 2);

    /// <summary>Manifest file name written into the library directory.</summary>
    public const string ManifestFileName = "manifest.json";

    /// <summary>License string used for every seeded asset.</summary>
    public const string SeedLicense = "synthetic-CC0";

    /// <summary>Attribution string used for every seeded asset.</summary>
    public const string SeedAttribution = "generated";

    /// <summary>Smallest seeded bed duration (seconds).</summary>
    public const double MinDurationSeconds = 20.0;

    /// <summary>Largest seeded bed duration (seconds).</summary>
    public const double MaxDurationSeconds = 60.0;

    /// <summary>A mood bed definition: which moods it covers, duration, tags.</summary>
    public sealed record MoodBedSpec(SceneMood Mood, double DurationSeconds, string FileName, IReadOnlyList<string> Tags);

    /// <summary>An ambience bed definition.</summary>
    public sealed record AmbienceBedSpec(string Name, double DurationSeconds, string FileName, IReadOnlyList<string> Tags);

    /// <summary>The six seeded mood beds. One file per SceneMood value.</summary>
    public static readonly IReadOnlyList<MoodBedSpec> MoodBeds = Array.AsReadOnly(new[]
    {
        new MoodBedSpec(SceneMood.Tense,      30.0, "mood-tense.wav",      new[] { "Tense" }),
        new MoodBedSpec(SceneMood.Wholesome,  30.0, "mood-wholesome.wav",  new[] { "Wholesome" }),
        new MoodBedSpec(SceneMood.Battle,     25.0, "mood-battle.wav",     new[] { "Battle" }),
        new MoodBedSpec(SceneMood.Melancholy, 35.0, "mood-melancholy.wav", new[] { "Melancholy" }),
        new MoodBedSpec(SceneMood.Festival,   25.0, "mood-festival.wav",   new[] { "Festival" }),
        new MoodBedSpec(SceneMood.Night,      40.0, "mood-night.wav",      new[] { "Night" }),
    });

    /// <summary>The four seeded ambience beds.</summary>
    public static readonly IReadOnlyList<AmbienceBedSpec> AmbienceBeds = Array.AsReadOnly(new[]
    {
        new AmbienceBedSpec("rain",   45.0, "amb-rain.wav",   new[] { "rain" }),
        new AmbienceBedSpec("cafe",   45.0, "amb-cafe.wav",   new[] { "cafe" }),
        new AmbienceBedSpec("forest", 50.0, "amb-forest.wav", new[] { "forest" }),
        new AmbienceBedSpec("school", 35.0, "amb-school.wav", new[] { "school" }),
    });

    /// <summary>
    /// Renders the seeded bed for <paramref name="mood"/> in memory. Throws
    /// for SceneMood.None or moods with no seed definition.
    /// </summary>
    public static byte[] SynthesizeMoodBed(SceneMood mood)
    {
        var spec = MoodBeds.FirstOrDefault(s => s.Mood == mood);
        if (spec is null)
            throw new ArgumentException($"No seeded bed for mood '{mood}'.", nameof(mood));
        return SynthesizeChordPad(
            spec.DurationSeconds,
            MoodChord(spec.Mood),
            MoodLfo(spec.Mood),
            (int)mood * 7919 + 13);
    }

    /// <summary>
    /// Renders the seeded bed for an ambience name (rain, cafe, forest,
    /// school). Unknown names throw.
    /// </summary>
    public static byte[] SynthesizeAmbienceBed(string ambience)
    {
        var spec = AmbienceBeds.FirstOrDefault(
            s => string.Equals(s.Name, ambience, StringComparison.OrdinalIgnoreCase));
        if (spec is null)
            throw new ArgumentException($"No seeded bed for ambience '{ambience}'.", nameof(ambience));

        return spec.Name.ToLowerInvariant() switch
        {
            "rain" => SynthesizeRain(45.0),
            "cafe" => SynthesizeCafe(45.0),
            "forest" => SynthesizeForest(50.0),
            "school" => SynthesizeSchool(35.0),
            _ => throw new ArgumentException($"Unhandled ambience '{ambience}'."),
        };
    }

    /// <summary>
    /// Writes all seeded mood + ambience WAVs plus manifest.json into
    /// <paramref name="libraryDirectory"/>, returning the manifest entries.
    /// Existing files are overwritten (seed is deterministic).
    /// </summary>
    public static IReadOnlyList<LibraryEntry> Generate(string libraryDirectory)
    {
        if (string.IsNullOrWhiteSpace(libraryDirectory))
            throw new ArgumentException("Library directory must be set.", nameof(libraryDirectory));
        Directory.CreateDirectory(libraryDirectory);

        var entries = new List<LibraryEntry>();

        foreach (var spec in MoodBeds)
        {
            var bytes = SynthesizeMoodBed(spec.Mood);
            var path = Path.Combine(libraryDirectory, spec.FileName);
            WriteWav(path, bytes);
            entries.Add(new LibraryEntry(spec.FileName, spec.Tags, SeedLicense, SeedAttribution));
        }

        foreach (var spec in AmbienceBeds)
        {
            var bytes = SynthesizeAmbienceBed(spec.Name);
            var path = Path.Combine(libraryDirectory, spec.FileName);
            WriteWav(path, bytes);
            entries.Add(new LibraryEntry(spec.FileName, spec.Tags, SeedLicense, SeedAttribution));
        }

        var manifestPath = Path.Combine(libraryDirectory, ManifestFileName);
        var options = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(entries, options));
        return entries;
    }

    private static void WriteWav(string path, byte[] pcm16StereoBytes)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        using var writer = new WaveFileWriter(path, Format);
        writer.Write(pcm16StereoBytes, 0, pcm16StereoBytes.Length);
    }

    // ---- musical definitions ----

    private static IReadOnlyList<double> MoodChord(SceneMood mood) => mood switch
    {
        // Tense: A minor add b5 hovering on a low A pedal.
        SceneMood.Tense => new[] { 110.0, 130.81, 155.56, 220.0 },
        // Wholesome: D major 6 (D F# A B).
        SceneMood.Wholesome => new[] { 146.83, 185.0, 220.0, 293.66 },
        // Battle: low E minor power stack.
        SceneMood.Battle => new[] { 82.41, 123.47, 164.81, 246.94 },
        // Melancholy: A minor 7 (A C E G).
        SceneMood.Melancholy => new[] { 110.0, 130.81, 164.81, 196.0 },
        // Festival: G major add9 (G B D A).
        SceneMood.Festival => new[] { 98.0, 123.47, 146.83, 220.0 },
        // Night: quiet F major 9 (F A C G).
        SceneMood.Night => new[] { 87.31, 110.0, 130.81, 196.0 },
        _ => new[] { 220.0 },
    };

    private static double MoodLfo(SceneMood mood) => mood switch
    {
        SceneMood.Tense => 0.22,      // uneasy slow swell
        SceneMood.Wholesome => 0.05,  // calm
        SceneMood.Battle => 0.45,     // driving pulse
        SceneMood.Melancholy => 0.07,
        SceneMood.Festival => 0.30,   // festive motion
        SceneMood.Night => 0.04,      // very still
        _ => 0.1,
    };

    // ---- synthesis primitives (deterministic; no external assets) ----

    /// <summary>
    /// Simple chord pad: every chord tone is a sine at a slowly detuned
    /// frequency, gated by a shared slow LFO so the bed breathes. Interpolates
    /// linearly between chord voicings for gentle movement. Returns 16-bit
    /// stereo PCM in <see cref="Format"/>.
    /// </summary>
    public static byte[] SynthesizeChordPad(double durationSeconds, IReadOnlyList<double> chordHz, double lfoHz, int seed)
    {
        if (durationSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(durationSeconds));
        if (chordHz.Count == 0) throw new ArgumentException("Chord must have at least one tone.", nameof(chordHz));
        if (lfoHz <= 0) throw new ArgumentOutOfRangeException(nameof(lfoHz));

        var sampleRate = Format.SampleRate;
        var totalSamples = (int)(durationSeconds * sampleRate);

        // Two chord voicings to drift between: the base and a fifth-up transposition.
        var alt = chordHz.Select(f => f * 1.5).ToArray();
        var driftSeconds = durationSeconds / Math.Max(2, (int)(durationSeconds / 12.0));

        // Slight per-voice detune for warmth (deterministic from seed).
        var rng = new Random(seed);
        var detunes = chordHz.Select(_ => 1.0 + (rng.NextDouble() - 0.5) * 0.002).ToArray();

        var buffer = new double[totalSamples];
        for (var i = 0; i < totalSamples; i++)
        {
            var t = i / (double)sampleRate;

            // Slow LFO: 0.6..1.0 amplitude breathing.
            var lfo = 0.8 + 0.2 * Math.Sin(2.0 * Math.PI * lfoHz * t);

            // Crossfade between base and transposed voicing over each drift window.
            var phase = (t % driftSeconds) / driftSeconds;
            var mix = 0.5 - 0.5 * Math.Cos(Math.PI * phase); // 0..1..0 per window

            var sample = 0.0;
            for (var v = 0; v < chordHz.Count; v++)
            {
                var fA = chordHz[v] * detunes[v];
                var fB = alt[v] * detunes[v];
                var f = fA + (fB - fA) * mix;
                var phaseSample = Math.Sin(2.0 * Math.PI * f * t);
                sample += phaseSample / (v + 2.0); // tilt: lower voices louder
            }

            // Soft clip guard then scale to about -12 dBFS peak.
            sample = Math.Tanh(sample * 1.2) * 0.25 * lfo;
            buffer[i] = Math.Clamp(sample, -1.0, 1.0);
        }

        return InterleaveStereo(buffer, buffer);
    }

    /// <summary>
    /// Rain: band-limited-ish noise shaped by a slow envelope, with occasional
    /// low "droplet" plops (short sine bursts). Mono noise, stereo decorrelated.
    /// </summary>
    public static byte[] SynthesizeRain(double durationSeconds, int seed = 101)
    {
        var sampleRate = Format.SampleRate;
        var totalSamples = (int)(durationSeconds * sampleRate);
        var left = RenderRainLayer(totalSamples, sampleRate, seed);
        var right = RenderRainLayer(totalSamples, sampleRate, seed + 555);
        return InterleaveStereo(left, right);
    }

    private static double[] RenderRainLayer(int totalSamples, int sampleRate, int seed)
    {
        var rng = new Random(seed);
        var buffer = new double[totalSamples];
        var lp = 0.0; // one-pole lowpass state for softness
        var hp = 0.0;
        var prev = 0.0;

        for (var i = 0; i < totalSamples; i++)
        {
            var t = i / (double)sampleRate;
            var white = rng.NextDouble() * 2.0 - 1.0;

            // Lowpass to soften hiss.
            lp += 0.12 * (white - lp);

            // Highpass to remove rumble.
            hp += 0.0005 * (lp - prev);
            prev = lp;
            var shaped = lp - hp;

            // Slow swell so it does not feel static.
            var swell = 0.75 + 0.25 * Math.Sin(2.0 * Math.PI * 0.03 * t);

            buffer[i] = shaped * 0.9 * swell;
        }

        // Occasional droplets: short decaying sine plops.
        var droplets = totalSamples / (sampleRate * 2);
        for (var d = 0; d < droplets; d++)
        {
            var start = rng.Next(sampleRate / 4, Math.Max(sampleRate / 4 + 1, totalSamples - sampleRate));
            var freq = 400.0 + rng.NextDouble() * 800.0;
            var len = (int)(sampleRate * 0.06);
            for (var i = 0; i < len && start + i < totalSamples; i++)
            {
                var env = Math.Exp(-i / (double)(len * 0.3));
                buffer[start + i] += Math.Sin(2.0 * Math.PI * freq * i / sampleRate) * env * 0.35;
            }
        }

        for (var i = 0; i < totalSamples; i++)
            buffer[i] = Math.Clamp(buffer[i] * 0.3, -1.0, 1.0);
        return buffer;
    }

    /// <summary>
    /// Cafe: low-frequency murmur noise (heavily lowpassed brown-ish noise)
    /// with slow amplitude wander, plus faint random "clink" transients.
    /// </summary>
    public static byte[] SynthesizeCafe(double durationSeconds, int seed = 202)
    {
        var sampleRate = Format.SampleRate;
        var totalSamples = (int)(durationSeconds * sampleRate);
        var left = RenderCafeLayer(totalSamples, sampleRate, seed);
        var right = RenderCafeLayer(totalSamples, sampleRate, seed + 777);
        return InterleaveStereo(left, right);
    }

    private static double[] RenderCafeLayer(int totalSamples, int sampleRate, int seed)
    {
        var rng = new Random(seed);
        var buffer = new double[totalSamples];
        var brown = 0.0;

        for (var i = 0; i < totalSamples; i++)
        {
            var t = i / (double)sampleRate;
            var white = rng.NextDouble() * 2.0 - 1.0;
            brown = 0.985 * brown + 0.015 * white; // brown noise

            // Slow conversational wander (two unrelated slow sines).
            var wander = 0.7
                + 0.15 * Math.Sin(2.0 * Math.PI * 0.06 * t)
                + 0.15 * Math.Sin(2.0 * Math.PI * 0.11 * t + 1.3);

            buffer[i] = brown * 6.0 * wander; // brown noise is quiet; bring up
        }

        // Faint clinks: very short high sines, sparse.
        var clinks = totalSamples / (sampleRate * 6);
        for (var c = 0; c < clinks; c++)
        {
            var start = rng.Next(totalSamples / 8);
            var freq = 1800.0 + rng.NextDouble() * 1600.0;
            var len = (int)(sampleRate * 0.03);
            for (var i = 0; i < len && start + i < totalSamples; i++)
            {
                var env = Math.Exp(-i / (double)(len * 0.25));
                buffer[start + i] += Math.Sin(2.0 * Math.PI * freq * i / sampleRate) * env * 0.06;
            }
        }

        for (var i = 0; i < totalSamples; i++)
            buffer[i] = Math.Clamp(buffer[i] * 0.25, -1.0, 1.0);
        return buffer;
    }

    /// <summary>
    /// Forest: soft wind bed (very lowpassed noise, slow gusts) plus sparse
    /// high "bird-ish" chirps (quick two-note sine glides).
    /// </summary>
    public static byte[] SynthesizeForest(double durationSeconds, int seed = 303)
    {
        var sampleRate = Format.SampleRate;
        var totalSamples = (int)(durationSeconds * sampleRate);
        var rng = new Random(seed);
        var buffer = new double[totalSamples];
        var lp = 0.0;

        for (var i = 0; i < totalSamples; i++)
        {
            var t = i / (double)sampleRate;
            var white = rng.NextDouble() * 2.0 - 1.0;
            lp += 0.03 * (white - lp); // heavy lowpass = wind

            var gust = 0.6 + 0.4 * Math.Sin(2.0 * Math.PI * 0.02 * t + Math.Sin(2.0 * Math.PI * 0.007 * t) * 2.0);
            buffer[i] = lp * 8.0 * gust;
        }

        // Sparse bird chirps: two quick gliding notes.
        var chirps = totalSamples / (sampleRate * 7);
        for (var c = 0; c < chirps; c++)
        {
            var start = rng.Next(totalSamples / 4);
            var baseFreq = 2200.0 + rng.NextDouble() * 1800.0;
            for (var note = 0; note < 2; note++)
            {
                var len = (int)(sampleRate * 0.09);
                var f0 = baseFreq * (note == 0 ? 1.0 : 1.18);
                var f1 = f0 * (1.0 + (rng.NextDouble() - 0.5) * 0.25);
                for (var i = 0; i < len && start + note * len + i < totalSamples; i++)
                {
                    var frac = i / (double)len;
                    var f = f0 + (f1 - f0) * frac;
                    var env = Math.Sin(Math.PI * frac);
                    buffer[start + note * len + i] +=
                        Math.Sin(2.0 * Math.PI * f * i / sampleRate) * env * 0.08;
                }
            }
        }

        for (var i = 0; i < totalSamples; i++)
            buffer[i] = Math.Clamp(buffer[i] * 0.25, -1.0, 1.0);
        return InterleaveStereo(buffer, buffer);
    }

    /// <summary>
    /// School: quiet room tone (soft brown noise) plus a faint, slow bell-like
    /// distant tone so it reads as an institutional interior.
    /// </summary>
    public static byte[] SynthesizeSchool(double durationSeconds, int seed = 404)
    {
        var sampleRate = Format.SampleRate;
        var totalSamples = (int)(durationSeconds * sampleRate);
        var rng = new Random(seed);
        var buffer = new double[totalSamples];
        var brown = 0.0;

        for (var i = 0; i < totalSamples; i++)
        {
            var t = i / (double)sampleRate;
            var white = rng.NextDouble() * 2.0 - 1.0;
            brown = 0.99 * brown + 0.01 * white;

            var hum = 0.5 + 0.1 * Math.Sin(2.0 * Math.PI * 0.05 * t);
            buffer[i] = brown * 5.0 * hum;

            // Distant bell every ~12 s: decaying 660 Hz tone.
            var bellPhase = t % 12.0;
            if (bellPhase < 2.0)
            {
                var env = Math.Exp(-bellPhase * 1.8);
                buffer[i] += Math.Sin(2.0 * Math.PI * 660.0 * t) * env * 0.05
                    + Math.Sin(2.0 * Math.PI * 1320.0 * t) * env * 0.02;
            }
        }

        for (var i = 0; i < totalSamples; i++)
            buffer[i] = Math.Clamp(buffer[i] * 0.25, -1.0, 1.0);
        return InterleaveStereo(buffer, buffer);
    }

    // ---- encoding helpers ----

    private static byte[] InterleaveStereo(double[] left, double[] right)
    {
        var samples = Math.Min(left.Length, right.Length);
        var bytes = new byte[samples * 2 * 2];
        var offset = 0;
        for (var i = 0; i < samples; i++)
        {
            var l = (short)Math.Round(Math.Clamp(left[i], -1.0, 1.0) * short.MaxValue);
            var r = (short)Math.Round(Math.Clamp(right[i], -1.0, 1.0) * short.MaxValue);
            bytes[offset++] = (byte)(l & 0xFF);
            bytes[offset++] = (byte)((l >> 8) & 0xFF);
            bytes[offset++] = (byte)(r & 0xFF);
            bytes[offset++] = (byte)((r >> 8) & 0xFF);
        }
        return bytes;
    }
}