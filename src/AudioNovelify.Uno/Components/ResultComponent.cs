using AudioNovelify.Core;
using AudioNovelify.Infrastructure;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

public sealed class ResultComponent : Component
{
    private static List<(ScriptRow Row, string Wav)> OrderedWavs(AudioNovelify.Uno.Services.AppServices services) =>
        services.Db.ScriptRows
            .OrderBy(r => r.Id)
            .ToList()
            .Select(r => (Row: r, Wav: Path.Combine(services.WavDir, $"chunk_{r.Id:D4}.wav")))
            .Where(p => File.Exists(p.Wav))
            .ToList();

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var (renderedCount, setRenderedCount) = UseState(0);
        var (status, setStatus) = UseState("");
        var (isBusy, setIsBusy) = UseState(false);

        UseEffect(() => setRenderedCount(OrderedWavs(services).Count), []);

        void Refresh() => setRenderedCount(OrderedWavs(services).Count);

        Task MergeAsync()
        {
            var pairs = OrderedWavs(services);
            setRenderedCount(pairs.Count);
            if (pairs.Count == 0)
            {
                setStatus("No rendered audio yet.");
                return Task.CompletedTask;
            }

            return ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Merging audio...", async () =>
            {
                Directory.CreateDirectory(services.WavDir);
                var chunks = pairs.Select(p => new ScriptChunk(
                    p.Row.Id, p.Row.Speaker, p.Row.Text, p.Row.Emotion,
                    p.Row.Intensity, p.Row.Instruct, p.Row.Status, p.Row.PauseAfterMs)).ToList();
                var outPath = Path.Combine(services.WavDir, "audiobook.wav");
                await Task.Run(() => AudioMerger.CombineWithPauses(
                    pairs.Select(p => p.Wav).ToList(), chunks, outPath));
                setStatus($"Merged to {outPath}.");
            }, "Merge failed");
        }

        Task ExportM4bAsync()
        {
            var pairs = OrderedWavs(services);
            setRenderedCount(pairs.Count);
            if (pairs.Count == 0)
            {
                setStatus("No rendered audio yet.");
                return Task.CompletedTask;
            }

            return ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Exporting M4B...", async () =>
            {
                var chapters = pairs.Select(p => ($"Chunk {p.Row.Id}", TimeSpan.Zero)).ToList();
                var outPath = Path.Combine(services.WavDir, "audiobook.m4b");
                await AudiobookExporter.ToM4bAsync(Path.Combine(services.WavDir, "audiobook.wav"), chapters, outPath);
                setStatus($"Exported {outPath}.");
            }, "M4B failed (is ffmpeg on PATH?)");
        }

        void ExportAudacity()
        {
            var pairs = OrderedWavs(services);
            setRenderedCount(pairs.Count);
            if (pairs.Count == 0)
            {
                setStatus("No rendered audio yet.");
                return;
            }

            try
            {
                Directory.CreateDirectory(services.WavDir);
                var map = pairs.GroupBy(p => p.Row.Speaker)
                    .ToDictionary(g => g.Key, g => g.First().Wav);
                var labels = pairs.Select(p => (p.Row.Speaker, 0, p.Row.Text)).ToList();
                var outPath = Path.Combine(services.WavDir, "audacity_export.zip");
                AudiobookExporter.WriteAudacityPackage(map, labels, outPath);
                setStatus($"Exported {outPath}.");
            }
            catch (Exception ex)
            {
                setStatus($"Audacity export failed: {ex.Message}");
            }
        }

        return ReactorHelpers.PageScroll("Result",
            Material3.BodySecondary($"{renderedCount} rendered chunks available."),
            HStack(12,
                Button("Merge All", () => _ = MergeAsync()).MaterialFilled().IsEnabled(!isBusy),
                Button("Export M4B", () => _ = ExportM4bAsync()).MaterialTonal().IsEnabled(!isBusy),
                Button("Export Audacity", ExportAudacity).MaterialTonal().IsEnabled(!isBusy),
                Button("Refresh", Refresh).MaterialOutlined().IsEnabled(!isBusy),
                isBusy ? ProgressIndeterminate().Width(120) : Empty()
            ),
            Material3.BodySecondary(status)
        );
    }
}
