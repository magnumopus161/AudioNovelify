using AudioNovelify.Infrastructure;

namespace AudioNovelify.Uno.Services;

/// <summary>
/// One ordered source pair for the export consumers: the script row, the wav to
/// consume, and whether it came from the take store (an ACTIVE take) or the raw
/// chunk render fallback.
/// </summary>
public sealed record AudioSourcePair(ScriptRow Row, string Wav, bool UsesActiveTake);

/// <summary>
/// Result of <see cref="AudioSourcePlanner.ResolveAsync"/>: the ordered (row, wav)
/// pairs the mixer/export consumers use, plus the provenance detail.
/// </summary>
public sealed record AudioSourceResult(IReadOnlyList<AudioSourcePair> Pairs)
{
    /// <summary>True when at least one pair came from the take store.</summary>
    public bool UsedActiveTakes => Pairs.Any(p => p.UsesActiveTake);

    /// <summary>The plain (row, wav) list, matching the older consumer shape.</summary>
    public IReadOnlyList<(ScriptRow Row, string Wav)> Rows =>
        Pairs.Select(p => (p.Row, p.Wav)).ToList();
}

/// <summary>
/// Resolves the audio each export consumer (mix, merge, video, SRT) reads for a
/// project: the row order from the store, then per row the ACTIVE take's wav when
/// the take store has one recorded (switching the active take must change what the
/// mixer and exporter consume), falling back to the raw chunk render otherwise.
/// </summary>
public static class AudioSourcePlanner
{
    /// <summary>
    /// Builds the ordered source list. <paramref name="activeTakeResolver"/> may be
    /// null (no take history: every row uses its raw render). Never throws for a
    /// missing take wav: the raw render (or nothing, when that is missing too) wins.
    /// Rows with no wav at all are dropped, matching the consumers' existing filter.
    /// </summary>
    public static async Task<AudioSourceResult> ResolveAsync(
        IReadOnlyList<ScriptRow> rows,
        string wavDir,
        Func<int, CancellationToken, Task<string?>>? activeTakeResolver,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentException.ThrowIfNullOrWhiteSpace(wavDir);

        var pairs = new List<AudioSourcePair>(rows.Count);
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();

            string? wav = null;
            var usesActiveTake = false;
            if (activeTakeResolver is not null)
            {
                var take = await activeTakeResolver(row.Id, ct).ConfigureAwait(false);
                // Trust but verify: a take row whose wav vanished on disk must not
                // shadow the raw render (mix/export would then read a dead path).
                if (take is not null && File.Exists(take))
                {
                    wav = take;
                    usesActiveTake = true;
                }
            }

            if (wav is null)
            {
                var raw = Path.Combine(wavDir, $"chunk_{row.Id:D4}.wav");
                wav = File.Exists(raw) ? raw : null;
            }

            if (wav is not null)
                pairs.Add(new AudioSourcePair(row, wav, usesActiveTake));
        }

        return new AudioSourceResult(pairs);
    }
}