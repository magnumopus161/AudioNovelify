using AudioNovelify.SoundStage;

namespace AudioNovelify.TimelinePreview;

/// <summary>
/// One segment of the scene timeline strip: a contiguous run of chunks that
/// share a speaker and mood, positioned on the millisecond timeline.
/// Produced by <see cref="TimelinePreviewBuilder"/>; consumed by
/// <see cref="PreviewRenderModel"/> (layout/hit-test) and
/// <see cref="PreviewSvgExporter"/> (static SVG preview).
/// </summary>
/// <param name="Index">Zero-based position on the strip, in sorted order.</param>
/// <param name="StartMs">Milliseconds from program start where this segment begins.</param>
/// <param name="DurationMs">Segment length; always clamped to >= 0 by the builder.</param>
/// <param name="Speaker">Speaker display name of the merged run; empty when unknown.</param>
/// <param name="Mood">Scene mood carried by the merged run.</param>
/// <param name="HasImage">True when every covered chunk resolved a scene image.</param>
/// <param name="HasAudio">True when every covered chunk has a readable wav file.</param>
/// <param name="QaFlags">Stable flag codes for preview QA (missing audio/image/text, zero duration).</param>
/// <param name="ChunkIds">Source chunk ids covered by this segment (for click-to-jump wiring).</param>
public sealed record PreviewScene(
    int Index,
    int StartMs,
    int DurationMs,
    string Speaker,
    SoundStage.SceneMood Mood,
    bool HasImage,
    bool HasAudio,
    IReadOnlyList<string> QaFlags,
    IReadOnlyList<int> ChunkIds)
{
    /// <summary>End of the segment on the timeline, in ms.</summary>
    public int EndMs => StartMs + DurationMs;
}
