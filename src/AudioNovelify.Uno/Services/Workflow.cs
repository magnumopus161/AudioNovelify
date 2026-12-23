using AudioNovelify.Core;

namespace AudioNovelify.Uno.Services;

/// <summary>One step of the standard path through a project; <see cref="Page"/> is its navigation tag.</summary>
public sealed record WorkflowStep(string Title, string Page, string State, bool IsNext, bool Done);

/// <summary>Import, generate, review characters, render, export.</summary>
public static class Workflow
{
    /// <summary>Speakers with neither a voice nor a usable reference WAV, after following aliases.</summary>
    public static IReadOnlyList<string> UnvoicedSpeakers(
        IEnumerable<string> speakers,
        IEnumerable<CharacterVoiceProfile> characters,
        bool referenceWavCounts)
    {
        var resolver = new CharacterVoiceResolverInstance(characters, "");
        return speakers
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(speaker =>
            {
                var voice = resolver.Resolve(speaker);
                return voice.Voice.Length == 0 && !(referenceWavCounts && voice.ReferenceWavPath.Length > 0);
            })
            .ToList();
    }

    public static IReadOnlyList<WorkflowStep> Steps(
        bool hasSource,
        IReadOnlyList<(string Speaker, string Status)> rows,
        IEnumerable<CharacterVoiceProfile> characters,
        bool referenceWavCounts)
    {
        var hasScript = rows.Count > 0;
        var unvoiced = UnvoicedSpeakers(rows.Select(r => r.Speaker), characters, referenceWavCounts).Count;
        var rendered = rows.Count(r => r.Status == "done");
        var allRendered = hasScript && rendered == rows.Count;

        (string Title, string Page, string State, bool Done)[] steps =
        [
            ("Import", "script", hasSource ? "done" : "no text yet", hasSource),
            ("Generate script", "script", hasScript ? $"{rows.Count} chunks" : "not generated", hasScript),
            ("Review characters", "voices",
                !hasScript ? "waiting" : unvoiced > 0 ? $"{unvoiced} without a voice" : "done",
                hasScript && unvoiced == 0),
            ("Render", "editor", hasScript ? $"{rendered} of {rows.Count} rendered" : "waiting", allRendered),
            // Exports leave no record, so this step is never marked done.
            ("Export", "result", allRendered ? "ready" : "waiting", false),
        ];

        var next = Array.FindIndex(steps, s => !s.Done);
        return steps.Select((s, i) => new WorkflowStep(s.Title, s.Page, s.State, i == next, s.Done)).ToList();
    }
}
