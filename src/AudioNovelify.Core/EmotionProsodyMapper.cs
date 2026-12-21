using System.Globalization;

namespace AudioNovelify.Core;

/// <summary>TTS provider families the prosody mapper knows how to target.</summary>
public enum RenderProviderKind
{
    /// <summary>ElevenLabs cloud voice: native style/exaggeration/stability/seed knobs.</summary>
    ElevenLabs,

    /// <summary>Everything else (Qwen3-TTS sidecar, edge-tts, OpenAI-compatible): instruct text.</summary>
    Generic,
}

/// <summary>
/// One render directive produced by <see cref="EmotionProsodyMapper"/>.
/// Pure data; the gateway decides which fields to translate into a provider request.
/// </summary>
/// <param name="Instruct">
/// Style instruction text. On ElevenLabs this overrides the chunk's
/// <c>ScriptChunk.Instruct</c>; on other providers it is the only style channel.
/// </param>
/// <param name="Speed">Speech rate multiplier; 1.0 = unchanged.</param>
/// <param name="PitchOffset">Semitone offset; 0 = unchanged. Providers that cannot pitch-shift ignore it.</param>
/// <param name="SeedHint">Deterministic per-render seed hint; null leaves the provider default.</param>
/// <param name="Style">ElevenLabs "style" parameter (0..1); null = omit.</param>
/// <param name="Exaggeration">ElevenLabs "exaggeration" parameter (0..1); null = omit.</param>
/// <param name="Stability">ElevenLabs "stability" parameter (0..1); null = omit.</param>
public sealed record RenderDirective(
    string Instruct,
    double Speed,
    double PitchOffset,
    int? SeedHint,
    double? Style = null,
    double? Exaggeration = null,
    double? Stability = null);

/// <summary>A per-character, per-emotion override fed into the mapper (cast-packs F5 presets).</summary>
/// <param name="Emotion">Emotion name this preset applies to (case-insensitive).</param>
/// <param name="Instruct">Instruct text that replaces the generated/mapped one when set.</param>
/// <param name="Speed">Optional speed override; null = use the mapped value.</param>
/// <param name="PitchOffset">Optional pitch override; null = use the mapped value.</param>
public sealed record EmotionProsodyPreset(
    string Emotion,
    string? Instruct = null,
    double? Speed = null,
    double? PitchOffset = null);

/// <summary>Input for one mapping call.</summary>
/// <param name="Emotion">Emotion name from the taxonomy (or anything; unknown degrades to neutral).</param>
/// <param name="Intensity">0..1; values outside are clamped. 0 behaves like no emotion emphasis.</param>
/// <param name="Language">ISO language code hint used in generic instruct text ("en"/"vi"/...).</param>
/// <param name="DefaultInstruct">Chunk-level instruct from annotation; the "chunk" source of the resolution order.</param>
public sealed record ProsodyRequest(
    string Emotion,
    double Intensity,
    string Language = "en",
    string? DefaultInstruct = null);

/// <summary>
/// Maps (emotion, intensity, language, optional per-character preset) to a
/// per-provider <see cref="RenderDirective"/>. Pure and deterministic.
///
/// Instruct resolution order: <c>preset[emotion] ?? chunk ?? default</c>
/// (roadmap M1 / cross-cutting decision 12). Provider fields (style/exaggeration/
/// stability, ElevenLabs only) are always derived from the resolved emotion and
/// intensity, never taken from the preset.
/// </summary>
public static class EmotionProsodyMapper
{
    // Per-emotion prosody profiles. Each entry: (baseSpeed, basePitchSemitones, style, exaggeration).
    private static readonly Dictionary<string, (double Speed, double Pitch, double Style, double Exaggeration)> Profiles =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["neutral"]  = (1.00, 0.0, 0.00, 0.00),
            ["happy"]    = (1.06, 1.0, 0.55, 0.45),
            ["sad"]      = (0.90, -1.5, 0.50, 0.35),
            ["angry"]    = (1.10, 1.5, 0.70, 0.75),
            ["fear"]     = (1.05, 1.0, 0.65, 0.70),
            ["surprise"] = (1.04, 1.5, 0.60, 0.65),
            ["disgust"]  = (0.95, -1.0, 0.55, 0.55),
            ["shame"]    = (0.92, -1.0, 0.45, 0.30),
            ["hope"]     = (0.98, 0.5, 0.40, 0.25),
            ["tense"]    = (0.96, 0.0, 0.55, 0.50),
            ["tender"]   = (0.92, 0.0, 0.45, 0.25),
            ["mocking"]  = (1.00, 0.5, 0.50, 0.40),
        };

    // Instruct phrasing per emotion. {0} = intensity adjective ("slightly"/"moderately"/"strongly"),
    // {1} = language label, {2} = chunk instruct suffix slot handled by caller.
    private static readonly Dictionary<string, string> Phrasing =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["neutral"]  = "Read in a calm, even narration tone.",
            ["happy"]    = "Sound happy and bright, with {0} warmth in the delivery.",
            ["sad"]      = "Sound sad and subdued, speaking slowly and quietly.",
            ["angry"]    = "Sound angry and sharp, with clipped, forceful emphasis.",
            ["fear"]     = "Sound fearful and shaken, with a trembling edge in the voice.",
            ["surprise"] = "Sound surprised, with a sudden lift and widened emphasis.",
            ["disgust"]  = "Sound disgusted, with distaste and a slight curl in the tone.",
            ["shame"]    = "Sound ashamed and withdrawn, almost whispering at times.",
            ["hope"]     = "Sound hopeful and gently optimistic, with light forward energy.",
            ["tense"]    = "Sound tense and on edge, keeping the delivery restrained but urgent.",
            ["tender"]   = "Sound tender and gentle, speaking softly and closely.",
            ["mocking"]  = "Sound mocking and teasing, with a sly, drawn-out delivery.",
        };

    private const string DefaultInstructText = "Read in a calm, even narration tone.";

    /// <summary>
    /// Maps a request for the given provider, resolving the instruct from
    /// preset[emotion] ?? chunk ?? default.
    /// </summary>
    public static RenderDirective Map(
        ProsodyRequest request,
        RenderProviderKind provider,
        IReadOnlyList<EmotionProsodyPreset>? presets = null,
        IReadOnlyDictionary<string, string>? presetByEmotion = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        var emotion = Emotion.Normalize(request.Emotion) ?? "neutral";
        var intensity = Clamp01(request.Intensity);
        var profile = Profiles[emotion]; // safe: neutral fallback is present

        // Resolution order: preset[emotion] ?? chunk ?? default.
        var preset = ResolvePreset(presets, presetByEmotion, emotion);
        var chunkInstruct = request.DefaultInstruct?.Trim();
        var instruct =
            preset?.Instruct
            ?? (string.IsNullOrEmpty(chunkInstruct)
                ? BuildDefaultInstruct(emotion, intensity, request.Language)
                : chunkInstruct);

        var speed = preset?.Speed is double ps ? ClampSpeed(ps) : ScaleDelta(profile.Speed, intensity);
        var pitch = preset?.PitchOffset is double pp ? pp : Scale(profile.Pitch, intensity);

        if (provider == RenderProviderKind.ElevenLabs)
        {
            return new RenderDirective(
                Instruct: instruct,
                Speed: speed,
                PitchOffset: pitch,
                SeedHint: null,
                Style: Scale(profile.Style, intensity),
                Exaggeration: Scale(profile.Exaggeration, intensity),
                Stability: StabilityFor(emotion, intensity));
        }

        return new RenderDirective(
            Instruct: instruct,
            Speed: speed,
            PitchOffset: pitch,
            SeedHint: null);
    }

    /// <summary>
    /// Builds a deterministic per-chunk seed hint so re-renders of the same content
    /// are reproducible. Pure hash over the rendered inputs.
    /// </summary>
    public static int ComputeSeedHint(string chunkText, string speaker, string emotion, double intensity)
    {
        var key = string.Join('\u001f',
            chunkText ?? string.Empty,
            speaker ?? string.Empty,
            Emotion.Normalize(emotion) ?? "neutral",
            Clamp01(intensity).ToString("0.###", CultureInfo.InvariantCulture));
        var hash = Fnv1a(key);
        return hash & 0x7fffffff; // positive 31-bit seed
    }

    private static EmotionProsodyPreset? ResolvePreset(
        IReadOnlyList<EmotionProsodyPreset>? presets,
        IReadOnlyDictionary<string, string>? presetByEmotion,
        string emotion)
    {
        if (presets is { Count: > 0 })
        {
            foreach (var p in presets)
            {
                if (string.Equals(p.Emotion?.Trim(), emotion, StringComparison.OrdinalIgnoreCase))
                    return p;
            }
        }

        if (presetByEmotion is { Count: > 0 }
            && presetByEmotion.TryGetValue(emotion, out var text))
        {
            return new EmotionProsodyPreset(emotion, Instruct: text);
        }

        return null;
    }

    private static string BuildDefaultInstruct(string emotion, double intensity, string language)
    {
        if (!Phrasing.TryGetValue(emotion, out var template))
            template = DefaultInstructText;
        var text = string.Format(CultureInfo.InvariantCulture, template, IntensityAdverb(intensity));
        var lang = language?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(lang) && !string.Equals(lang, "en", StringComparison.Ordinal))
            text += $" Speak {lang}. Do not translate.";
        return text;
    }

    private static string IntensityAdverb(double intensity) => intensity switch
    {
        <= 0.2 => "very slightly",
        <= 0.4 => "slightly",
        <= 0.6 => "moderately",
        <= 0.8 => "noticeably",
        _ => "strongly",
    };

    // Strong emotions want lower stability (more expressive); at low intensity everything trends stable.
    private static double StabilityFor(string emotion, double intensity)
    {
        var expressive = emotion switch
        {
            "neutral" => 0.75,
            "angry" or "fear" or "surprise" => 0.35,
            "sad" or "disgust" or "shame" => 0.50,
            _ => 0.60,
        };
        // Blend toward 0.75 (default-stable) as intensity drops.
        return Round2(expressive + (0.75 - expressive) * (1.0 - intensity));
    }

    private static double Scale(double baseValue, double intensity) =>
        Round2(baseValue * intensity);

    /// <summary>Interpolates a rate toward 1.0 (neutral) as intensity drops to 0.</summary>
    private static double ScaleDelta(double neutralRate, double intensity) =>
        Round2(1.0 + (neutralRate - 1.0) * intensity);

    private static double Clamp01(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0.0, 1.0) : 0.0;

    private static double ClampSpeed(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0.5, 2.0) : 1.0;

    private static double Round2(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static int Fnv1a(string text)
    {
        const uint offset = 2166136261;
        const uint prime = 16777619;
        var hash = offset;
        foreach (var c in text)
        {
            hash = (hash ^ c) * prime;
            hash ^= (hash >> 16);
        }
        unchecked { return (int)hash; }
    }
}