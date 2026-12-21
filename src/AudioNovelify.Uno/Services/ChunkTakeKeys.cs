using AudioNovelify.Core;
using AudioNovelify.CostStudio;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.Infrastructure.Takes;

namespace AudioNovelify.Uno.Services;

/// <summary>
/// Pure derivation of a script row's take key: the content hash (text + speaker +
/// emotion + voice/render params, per the CostStudio contract) plus the family's
/// voice-params hash. Shared by the render-completion save path and the editor's
/// per-row A/B selector so both sides always compute the SAME key for a row.
/// </summary>
/// <remarks>
/// The parameter set mirrors what the render path feeds into its chunk content key
/// (provider, voice, intensity, seed, take seed) plus the reference-wav clone and
/// language, which also change the audio. Seed derivation uses
/// <see cref="EmotionProsodyMapper.ComputeSeedHint"/>, the same deterministic hint
/// the renderer derives when no explicit TakeSeed is set, so a re-render of
/// unchanged content lands on the same hash.
/// </remarks>
public static class ChunkTakeKeys
{
    /// <summary>
    /// Builds the take key for one script row under the editor's render options.
    /// </summary>
    public static TakeKey ForRow(ScriptRow row, TtsOptions options, CharacterVoiceProfile? resolvedVoice)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(options);

        var voice = resolvedVoice?.Voice ?? options.Voice;
        var referenceWav = resolvedVoice?.ReferenceWavPath ?? options.ReferenceWavPath;
        var seedHint = EmotionProsodyMapper.ComputeSeedHint(
            row.Text, row.Speaker, row.Emotion, row.Intensity);
        var takeSeed = options.TakeSeed ?? seedHint;

        var parameters = ContentKeyParams.Of(
            ("provider", options.Mode),
            ("voice", voice),
            ("language", options.Language),
            ("ref", referenceWav ?? string.Empty),
            ("intensity", row.Intensity.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)),
            ("seed", seedHint.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("take_seed", takeSeed.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        return TakeKeyBuilder.Build(row.Text, row.Speaker, row.Emotion, parameters);
    }
}