using System.Text;
using System.Text.RegularExpressions;

namespace AudioNovelify.Core;

/// <summary>
/// How a pronunciation replacement should be rendered for the TTS provider.
/// There is no provider markup seam in TtsGateway/TtsOptions yet, so the default
/// (<see cref="Plain"/>) emits the replacement text directly; provider-specific
/// markup (ElevenLabs SSML/alias spellings, instruct-text wrapping) is a follow-up
/// documented in PronunciationTextPreprocessor's integration notes.
/// </summary>
public enum PronunciationMarkup
{
    /// <summary>Replace the surface form with the raw phonetic text.</summary>
    Plain,

    /// <summary>Wrap the phonetic text in square brackets, e.g. [fɛn].</summary>
    Bracketed,
}

/// <summary>
/// Applies a <see cref="PronunciationDictionary"/> to script text before TTS: every
/// dictionary surface is replaced with its phonetic form, longest match first and on
/// word boundaries only (so "Ann" never matches inside "Anna"). Pure and idempotent;
/// an empty dictionary passes text through with zero allocations of match machinery.
/// </summary>
public static class PronunciationTextPreprocessor
{
    /// <summary>
    /// Returns <paramref name="text"/> with every dictionary entry applied.
    /// When the dictionary is null or empty the input is returned unchanged.
    /// When no replacement fires the original string instance is returned so callers
    /// can cheaply detect "nothing changed".
    /// </summary>
    public static string Apply(string text, PronunciationDictionary? dictionary, PronunciationMarkup markup = PronunciationMarkup.Plain)
    {
        if (string.IsNullOrEmpty(text) || dictionary is null || dictionary.IsEmpty)
            return text;

        var entries = dictionary.Entries;
        if (entries.Count == 0)
            return text;

        // Longest surface first: guarantees "Annunciation"'s "Ann" entry cannot pre-empt
        // a longer overlapping entry such as "Annunciation" itself.
        var ordered = entries
            .OrderByDescending(e => e.Surface.Length)
            .ThenBy(e => e.Surface, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new StringBuilder(text.Length);
        var i = 0;
        var changed = false;

        while (i < text.Length)
        {
            var matched = false;
            foreach (var entry in ordered)
            {
                var len = entry.Surface.Length;
                if (i + len > text.Length)
                    continue;
                if (!text.AsSpan(i, len).Equals(entry.Surface, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!IsOnWordBoundary(text, i, len))
                    continue;

                result.Append(Format(entry.Phonetic, markup));
                i += len;
                matched = true;
                changed = true;
                break;
            }

            if (!matched)
            {
                result.Append(text[i]);
                i++;
            }
        }

        return changed ? result.ToString() : text;
    }

    // Word-boundary check: the characters immediately before/after the match must not
    // be letters or digits. Unicode letters are included so vi/zh surfaces behave.
    private static bool IsOnWordBoundary(string text, int start, int length)
    {
        if (start > 0 && IsWordChar(text[start - 1]))
            return false;
        var end = start + length;
        return end >= text.Length || !IsWordChar(text[end]);
    }

    private static bool IsWordChar(char c) =>
        char.IsLetterOrDigit(c) || c == '_' || c == '\'';

    private static string Format(string phonetic, PronunciationMarkup markup) =>
        markup switch
        {
            PronunciationMarkup.Bracketed => "[" + phonetic + "]",
            _ => phonetic,
        };
}