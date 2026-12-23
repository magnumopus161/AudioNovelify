using AudioNovelify.TimelinePreview;
using AudioNovelify.Uno.Services;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;
using WinUI = Microsoft.UI.Xaml.Controls;

namespace AudioNovelify.Uno.Components;

/// <summary>
/// Scene timeline for the active project: a proportional strip plus the same
/// scenes as text. Paged, because a novel has thousands of chunks and nothing
/// here is virtualized.
/// </summary>
public sealed class TimelineComponent : Component
{
    private const int ScenesPerPage = 100;
    private const double StripWidthPx = 900;
    private static readonly string[] ZoomChoices = ["Fit", "2x", "4x"];

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var projectCtx = UseContext(AppContexts.Project);
        if (projectCtx.ActiveProject is not { } project)
            return ReactorHelpers.NoProjectSelected("Timeline", projectCtx.NavigateTo, projectCtx.OpenCreateProject);

        var (scenes, setScenes) = UseState<IReadOnlyList<PreviewScene>?>(null);
        var (status, setStatus) = UseState("");
        var (tick, setTick) = UseState(0);
        var (page, setPage) = UseState(0);
        var (selected, setSelected) = UseState(-1);
        var (zoom, setZoom) = UseState(0);

        UseEffect(() =>
        {
            var disposed = false;
            async Task LoadAsync()
            {
                try
                {
                    var built = await Task.Run(() => BuildScenesAsync(services, project.Id));
                    if (disposed)
                        return;
                    setScenes(built);
                    setStatus("");
                }
                catch (Exception ex)
                {
                    services.LogError($"Timeline load failed [project={project.Id}]: {ex}");
                    if (!disposed)
                        setStatus($"Failed to build timeline: {ex.Message}");
                }
            }
            _ = LoadAsync();
            return () => disposed = true;
        }, [project.Id, tick]);

        async Task ExportSvgAsync(IReadOnlyList<PreviewScene> all)
        {
            try
            {
                services.EnsureProjectDirs(project.Id);
                var path = Path.Combine(services.ProjectExportsDir(project.Id), "timeline.svg");
                await File.WriteAllTextAsync(path, PreviewSvgExporter.Export(all));
                setStatus($"Exported timeline image to {path}.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                setStatus($"Timeline export failed: {ex.Message}");
            }
        }

        var actions = HStack(8,
            Button("Refresh", () => setTick(tick + 1)).SecondaryButton(),
            Button("Export image (SVG)", () => { if (scenes is { Count: > 0 }) _ = ExportSvgAsync(scenes); })
                .SecondaryButton()
                .IsEnabled(scenes is { Count: > 0 }));

        Element body;
        if (scenes is null)
        {
            body = StudioUI.MutedText(status.Length == 0 ? "Loading..." : "No data.");
        }
        else if (scenes.Count == 0)
        {
            body = StudioUI.EmptyState("No scenes yet", "Annotate a script to see its timeline.");
        }
        else
        {
            var pageCount = (scenes.Count + ScenesPerPage - 1) / ScenesPerPage;
            var current = Math.Clamp(page, 0, pageCount - 1);
            var visible = scenes.Skip(current * ScenesPerPage).Take(ScenesPerPage).ToList();
            var factor = 1 << Math.Clamp(zoom, 0, ZoomChoices.Length - 1);

            // Layout scales by total end time, so each page is re-based to start at zero.
            var pageStart = visible[0].StartMs;
            var rects = new PreviewRenderModel(visible.Select(s => s with { StartMs = s.StartMs - pageStart }).ToList())
                .Layout(StripWidthPx * factor);

            var segments = rects.Zip(visible, (rect, scene) =>
            {
                var isSelected = scene.Index == selected;
                var segment = Button(
                    rect.Width >= 28 ? PreviewSvgExporter.Initials(scene.Speaker) : "",
                    () => setSelected(scene.Index));
                segment = isSelected ? segment.PrimaryButton() : segment.SecondaryButton();
                return (Element)segment
                    .AutomationName(Describe(scene) + (isSelected ? ", selected" : ""))
                    .AutomationId($"timeline-scene-{scene.Index}")
                    .Width(rect.Width)
                    .Height(44)
                    .MinWidth(0)
                    .Padding(0);
            }).ToArray();

            var strip = ScrollViewer(HStack(0, segments)) with
            {
                HorizontalScrollMode = WinUI.ScrollMode.Auto,
                HorizontalScrollBarVisibility = WinUI.ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = WinUI.ScrollBarVisibility.Disabled,
            };

            var controls = HStack(8,
                Button("Previous", () => setPage(current - 1)).SecondaryButton().IsEnabled(current > 0),
                StudioUI.MutedText($"Page {current + 1} of {pageCount} · {scenes.Count} scenes")
                    .VAlign(VerticalAlignment.Center),
                Button("Next", () => setPage(current + 1)).SecondaryButton().IsEnabled(current < pageCount - 1),
                ComboBox(ZoomChoices, zoom, i => { if (i >= 0) setZoom(i); })
                    .AutomationName("Timeline zoom").AutomationId("timeline-zoom").StudioInput());

            var children = new List<Element> { controls, StudioUI.Panel(strip, padding: 10) };

            if (selected >= 0 && selected < scenes.Count)
            {
                var scene = scenes[selected];
                children.Add(StudioUI.Panel(VStack(6,
                    StudioUI.CardTitle($"Selected: scene {scene.Index + 1}"),
                    StudioUI.BodyText(Describe(scene)),
                    StudioUI.MutedText("Chunks: " + string.Join(", ", scene.ChunkIds)),
                    Button("Open Editor", () => projectCtx.NavigateTo("editor")).SecondaryButton())));
            }

            children.AddRange(visible.Select(s => (Element)StudioUI.ListRow(
                StudioUI.BodyText(Describe(s)), highlighted: s.Index == selected)));
            body = VStack(10, children.ToArray());
        }

        return StudioUI.ProjectWorkspacePage(
            projectCtx, project, "Timeline",
            "Scenes in playback order, sized by duration. Unrendered chunks use estimates.",
            actions, status, body);
    }

    private static string Describe(PreviewScene s)
    {
        var speaker = s.Speaker.Length == 0 ? "No speaker" : s.Speaker;
        var flags = s.QaFlags.Count == 0 ? "no issues" : string.Join(", ", s.QaFlags);
        return $"{s.Index + 1}. {Time(s.StartMs)}-{Time(s.EndMs)} · {speaker} · mood {s.Mood} · {flags}";
    }

    private static string Time(int ms) => TimeSpan.FromMilliseconds(ms).ToString(@"h\:mm\:ss");

    private static async Task<IReadOnlyList<PreviewScene>> BuildScenesAsync(AppServices services, int projectId)
    {
        var rows = (await services.Projects.GetScriptRowsAsync(projectId)).ToList();
        var audio = (await AudioSourcePlanner.ResolveAsync(
                rows, services.ProjectWavDir(projectId), services.Takes.ResolveActiveWavPathAsync))
            .Pairs.ToDictionary(p => p.Row.Id, p => p.Wav);
        var images = new FolderSceneImageProvider(services.SceneImagesDir);

        return TimelinePreviewBuilder.Build(rows.Select(r => new TimelinePreviewInput(
            Row: r,
            WavPath: audio.GetValueOrDefault(r.Id),
            DurationHintMs: OutputPlan.ComputeDurationsMs(
                [new RenderedClip(r.Id, "", 0, r.Text, r.Speaker)], defaultMs: 1000)[0],
            CueMood: null, // per-chunk cues are not persisted yet
            HasImage: images.ResolveImage(r.Id) is { } image && File.Exists(image))));
    }
}
