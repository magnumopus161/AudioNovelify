using AudioNovelify.SoundStage;

namespace AudioNovelify.TimelinePreview;

/// <summary>One scene's placement inside the strip viewport, in pixels.</summary>
/// <param name="Scene">The source scene.</param>
/// <param name="X">Left edge in viewport pixels.</param>
/// <param name="Width">Rendered width in pixels (clamped >= 0).</param>
public sealed record PreviewSceneRect(PreviewScene Scene, double X, double Width)
{
    /// <summary>Right edge in viewport pixels.</summary>
    public double Right => X + Width;
}

/// <summary>Viewport metadata for one layout pass.</summary>
/// <param name="TotalDurationMs">Full program length the strip maps from.</param>
/// <param name="ViewportWidthPx">Visible strip width in pixels.</param>
/// <param name="Zoom">Pixels per millisecond after zooming (>= 1 relative to fit).</param>
/// <param name="ContentWidthPx">Total strip width at the current zoom.</param>
/// <param name="ScrollOffsetMs">Timeline position (ms) at the left edge of the viewport.</param>
/// <param name="VisibleRangeMs">Timeline window (ms) currently inside the viewport.</param>
/// <param name="SceneCount">Number of scenes mapped into the strip.</param>
public sealed record PreviewViewportInfo(
    int TotalDurationMs,
    double ViewportWidthPx,
    double Zoom,
    double ContentWidthPx,
    int ScrollOffsetMs,
    (int StartMs, int EndMs) VisibleRangeMs,
    int SceneCount);

/// <summary>
/// Pure layout math for the horizontal scene strip: scene placement in px,
/// zoom factor, visible window and px -> scene hit-testing. No UI, no
/// dependencies beyond <see cref="PreviewScene"/>; unit-testable standalone.
/// </summary>
public sealed class PreviewRenderModel
{
    /// <summary>Minimum rendered width of any scene, so tiny scenes stay clickable.</summary>
    public const double MinSceneWidthPx = 4.0;

    private readonly IReadOnlyList<PreviewScene> _scenes;

    public PreviewRenderModel(IReadOnlyList<PreviewScene> scenes)
    {
        ArgumentNullException.ThrowIfNull(scenes);
        _scenes = scenes;
    }

    /// <summary>Full program length covered by the scenes (max EndMs).</summary>
    public int TotalDurationMs => _scenes.Count == 0
        ? 0
        : Math.Max(0, _scenes.Max(s => s.EndMs));

    /// <summary>
    /// Fits the whole strip into <paramref name="viewportWidthPx"/>. Returns
    /// the zoom factor in px/ms (1 when total duration is 0).
    /// </summary>
    public double FitZoom(int viewportWidthPx)
    {
        var total = TotalDurationMs;
        if (total <= 0 || viewportWidthPx <= 0)
            return 1.0;
        return (double)viewportWidthPx / total;
    }

    /// <summary>
    /// Lays out every scene at <paramref name="zoom"/> (px per ms; 0 or
    /// negative means "fit"). Widths are proportional to duration but never
    /// narrower than <see cref="MinSceneWidthPx"/>; x positions accumulate
    /// the clamped widths so the strip stays contiguous and gap-free.
    /// </summary>
    public IReadOnlyList<PreviewSceneRect> Layout(double viewportWidthPx, double zoom = 0)
    {
        var effectiveZoom = zoom > 0 ? zoom : FitZoom((int)Math.Round(viewportWidthPx));
        var rects = new List<PreviewSceneRect>(_scenes.Count);
        var x = 0.0;
        foreach (var scene in _scenes)
        {
            var width = Math.Max(MinSceneWidthPx, scene.DurationMs * effectiveZoom);
            rects.Add(new PreviewSceneRect(scene, x, width));
            x += width;
        }
        return rects;
    }

    /// <summary>
    /// Viewport metadata for a layout pass: zoom, content width, and the
    /// timeline window visible at <paramref name="scrollOffsetMs"/> (clamped
    /// so the window never runs past the end of the content).
    /// </summary>
    public PreviewViewportInfo GetViewportInfo(
        double viewportWidthPx,
        int scrollOffsetMs = 0,
        double zoom = 0)
    {
        var total = TotalDurationMs;
        var effectiveZoom = zoom > 0 ? zoom : FitZoom((int)Math.Round(viewportWidthPx));
        var contentWidthPx = _scenes.Sum(s => Math.Max(MinSceneWidthPx, s.DurationMs * effectiveZoom));
        var offset = Math.Max(0, scrollOffsetMs);
        var visibleDurationMs = effectiveZoom > 0
            ? (int)(viewportWidthPx / effectiveZoom)
            : total;
        var start = Math.Min(offset, Math.Max(0, total - Math.Max(0, visibleDurationMs)));
        var end = Math.Min(total, start + Math.Max(0, visibleDurationMs));
        return new PreviewViewportInfo(
            TotalDurationMs: total,
            ViewportWidthPx: viewportWidthPx,
            Zoom: effectiveZoom,
            ContentWidthPx: contentWidthPx,
            ScrollOffsetMs: start,
            VisibleRangeMs: (start, end),
            SceneCount: _scenes.Count);
    }

    /// <summary>
    /// Maps a pixel x inside the strip to a scene index (hit-test). Returns
    /// -1 for empty strips, x below the first scene, or x beyond the last
    /// scene's right edge. Inverse of <see cref="Layout"/>: any px a layout
    /// pass produced always hit-tests to the scene that produced it.
    /// </summary>
    public int HitTest(double x, double viewportWidthPx, double zoom = 0)
    {
        var rects = Layout(viewportWidthPx, zoom);
        for (var i = 0; i < rects.Count; i++)
        {
            var r = rects[i];
            if (x >= r.X && x < r.Right)
                return i;
        }
        return -1;
    }
}
