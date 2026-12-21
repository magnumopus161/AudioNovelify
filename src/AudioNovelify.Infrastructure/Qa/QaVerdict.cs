namespace AudioNovelify.Infrastructure.Qa;

/// <summary>Outcome of one QA pass over a rendered chunk (roadmap M1 ChunkInspector).</summary>
public enum QaStatus
{
    /// <summary>No flags: duration-vs-text, silence and clipping all inside limits.</summary>
    Ok,

    /// <summary>One or more flags; surfaced in the review panel, never auto-blocking.</summary>
    Flag,

    /// <summary>The input wav could not be inspected at all (unreadable/undecodable file).</summary>
    Error,

    /// <summary>QA could not run (e.g. normalization skipped because ffmpeg is missing).</summary>
    Skipped,
}

/// <summary>
/// Verdict for one rendered chunk: status, the union of flags found, and the
/// measured values behind them. Produced by <see cref="ChunkQaService"/> and
/// persisted by <see cref="QaReportStore"/>.
/// </summary>
public sealed record QaVerdict(
    QaStatus Status,
    IReadOnlyList<string> Flags,
    double MeasuredDurationMs,
    int LeadingSilenceMs = 0,
    int TrailingSilenceMs = 0,
    double ClippedRatio = 0.0,
    long ClippedLongestRun = 0);
