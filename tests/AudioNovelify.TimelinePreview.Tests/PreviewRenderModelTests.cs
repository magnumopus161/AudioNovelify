using AudioNovelify.SoundStage;
using AudioNovelify.TimelinePreview;

namespace AudioNovelify.TimelinePreview.Tests;

public class PreviewRenderModelTests
{
    private static PreviewScene Scene(
        int index, int startMs, int durationMs, string speaker = "Alice",
        SceneMood mood = SceneMood.None) =>
        new(index, startMs, durationMs, speaker, mood,
            HasImage: true, HasAudio: true,
            QaFlags: [], ChunkIds: [index + 1]);

    [Fact]
    public void Layout_FitZoom_SpansExactlyViewportWidth()
    {
        var model = new PreviewRenderModel([Scene(0, 0, 1000), Scene(1, 1000, 1000)]);
        var rects = model.Layout(800);

        // 0.4 px/ms: each 1000 ms scene = 400 px, total = 800 = viewport.
        Assert.Equal(800, rects.Sum(r => r.Width), 3);
        Assert.Equal(0, rects[0].X, 3);
        Assert.Equal(400, rects[0].Width, 3);
        Assert.Equal(400, rects[1].X, 3);
    }

    [Fact]
    public void Layout_ExplicitZoom_AppliesPxPerMs()
    {
        var model = new PreviewRenderModel([Scene(0, 0, 1000)]);
        var rects = model.Layout(800, zoom: 0.25);
        Assert.Equal(250, rects[0].Width, 3);
    }

    [Fact]
    public void Layout_TinyScene_ClampedToMinWidth()
    {
        var model = new PreviewRenderModel([Scene(0, 0, 1), Scene(1, 1, 999)]);
        var rects = model.Layout(1000, zoom: 10); // 1 ms scene -> 10 px (< 24 px)
        Assert.True(rects[0].Width >= PreviewRenderModel.MinSceneWidthPx);
        // Contiguous: second scene starts where the first ends.
        Assert.Equal(rects[0].Right, rects[1].X, 3);
    }

    [Fact]
    public void Layout_EmptySceneList_ReturnsEmpty()
    {
        var model = new PreviewRenderModel([]);
        Assert.Empty(model.Layout(800));
        Assert.Equal(0, model.TotalDurationMs);
    }

    [Fact]
    public void Layout_ZeroDurations_AllMinWidthNoCrash()
    {
        var model = new PreviewRenderModel([Scene(0, 0, 0), Scene(1, 0, 0)]);
        var rects = model.Layout(800);
        Assert.All(rects, r => Assert.Equal(PreviewRenderModel.MinSceneWidthPx, r.Width, 3));
    }

    [Fact]
    public void FitZoom_ZeroTotal_ReturnsOne()
    {
        var model = new PreviewRenderModel([]);
        Assert.Equal(1.0, model.FitZoom(800));
    }

    [Fact]
    public void GetViewportInfo_Fit_CoversWholeProgram()
    {
        var model = new PreviewRenderModel([Scene(0, 0, 1000), Scene(1, 1000, 500)]);
        var info = model.GetViewportInfo(300);

        Assert.Equal(1500, info.TotalDurationMs);
        Assert.Equal(300, info.ViewportWidthPx, 3);
        Assert.Equal(0.2, info.Zoom, 6);
        Assert.Equal(300, info.ContentWidthPx, 3);
        Assert.Equal((0, 1500), info.VisibleRangeMs);
        Assert.Equal(2, info.SceneCount);
    }

    [Fact]
    public void GetViewportInfo_ZoomedIn_WindowClampsToContent()
    {
        var model = new PreviewRenderModel([Scene(0, 0, 10000)]);
        var info = model.GetViewportInfo(100, zoom: 0.05); // 100 px @ 0.05 = 2000 ms window

        // No scroll offset: the window sits at the start of the content.
        Assert.Equal((0, 2000), info.VisibleRangeMs);
        Assert.Equal(0, info.ScrollOffsetMs);
    }

    [Fact]
    public void GetViewportInfo_OffsetPastEnd_ClampsWindowInsideContent()
    {
        var model = new PreviewRenderModel([Scene(0, 0, 10000)]);
        // Window of 2000 ms; offset 20000 is far past the end, so the window
        // clamps to the last 2000 ms of the program.
        var info = model.GetViewportInfo(100, scrollOffsetMs: 20000, zoom: 0.05);
        Assert.Equal((8000, 10000), info.VisibleRangeMs);
        Assert.Equal(8000, info.ScrollOffsetMs);
    }

    [Fact]
    public void GetViewportInfo_Scrolled_WindowFollowsOffset()
    {
        var model = new PreviewRenderModel([Scene(0, 0, 10000)]);
        var info = model.GetViewportInfo(100, scrollOffsetMs: 2000, zoom: 0.05);
        Assert.Equal((2000, 4000), info.VisibleRangeMs);
    }

    [Fact]
    public void GetViewportInfo_NegativeOffset_ClampedToZero()
    {
        var model = new PreviewRenderModel([Scene(0, 0, 10000)]);
        var info = model.GetViewportInfo(100, scrollOffsetMs: -500, zoom: 0.05);
        Assert.Equal((0, 2000), info.VisibleRangeMs);
    }

    [Fact]
    public void HitTest_PixelMapsBackToScene_ExactInverse()
    {
        var scenes = new[]
        {
            Scene(0, 0, 1000), Scene(1, 1000, 500), Scene(2, 1500, 2500),
        };
        var model = new PreviewRenderModel(scenes);
        var rects = model.Layout(400);

        // Every rect's midpoint hit-tests to its own scene.
        for (var i = 0; i < rects.Count; i++)
            Assert.Equal(i, model.HitTest(rects[i].X + rects[i].Width / 2, 400));

        // Left/right edges: x inside [X, Right) maps to the scene; Right of
        // the last rect maps to -1 (past the strip).
        Assert.Equal(0, model.HitTest(rects[0].X, 400));
        Assert.Equal(1, model.HitTest(rects[1].X + 0.01, 400));
        Assert.Equal(-1, model.HitTest(rects[2].Right + 1, 400));
    }

    [Fact]
    public void HitTest_EmptyStrip_ReturnsMinusOne()
    {
        var model = new PreviewRenderModel([]);
        Assert.Equal(-1, model.HitTest(100, 400));
    }

    [Fact]
    public void HitTest_ExplicitZoom_UsesSameZoomAsLayout()
    {
        var model = new PreviewRenderModel([Scene(0, 0, 1000), Scene(1, 1000, 1000)]);
        // 0.2 px/ms: scene 0 spans [0, 200), scene 1 spans [200, 400).
        Assert.Equal(0, model.HitTest(150, 400, zoom: 0.2));
        Assert.Equal(1, model.HitTest(250, 400, zoom: 0.2));
        Assert.Equal(-1, model.HitTest(401, 400, zoom: 0.2));
    }

    [Fact]
    public void TotalDurationMs_UsesMaxEndNotLastScene()
    {
        // Out-of-order end: scene with the greatest EndMs wins.
        var model = new PreviewRenderModel([Scene(0, 0, 3000), Scene(1, 2500, 100)]);
        Assert.Equal(3000, model.TotalDurationMs);
    }

    [Fact]
    public void Constructor_NullScenes_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new PreviewRenderModel(null!));
    }
}
