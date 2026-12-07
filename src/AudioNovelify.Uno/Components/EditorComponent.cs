using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI.ViewModels;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

public sealed class EditorComponent : Component
{
    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var (rows, setRows) = UseState(new List<ScriptRow>());
        var (done, setDone) = UseState(0);
        var (total, setTotal) = UseState(0);
        var (percent, setPercent) = UseState(0);
        var (status, setStatus) = UseState("");

        void RefreshRows() =>
            setRows(services.Db.ScriptRows.OrderBy(r => r.Id).ToList());

        UseEffect(() =>
        {
            void OnProgress(int id, string rowStatus, int d, int t)
            {
                setDone(d);
                setTotal(t);
                setPercent(ProgressAggregator.Percent(d, t));
                setStatus($"Chunk {id}: {EditorViewModel.StatusText(rowStatus)}");
            }

            services.Progress.Changed += OnProgress;
            RefreshRows();
            return () => services.Progress.Changed -= OnProgress;
        }, []);

        UseEffect(() =>
        {
            if (total > 0)
                RefreshRows();
        }, [done, total]);

        void RenderPending()
        {
            var ids = services.Db.ScriptRows
                .Where(r => r.Status == "pending")
                .OrderBy(r => r.Id)
                .Select(r => r.Id)
                .ToList();

            if (ids.Count == 0)
            {
                setStatus("No pending chunks to render.");
                return;
            }

            setTotal(ids.Count);
            setDone(0);
            setPercent(0);
            services.Queue.Enqueue(new RenderJob(ids, new TtsOptions("local", "auto", "English", services.Config.Voice, null)));
            setStatus($"Queued {ids.Count} pending chunks.");
        }

        return ReactorHelpers.PageScroll("Editor",
            HStack(12,
                Button("Render Pending", RenderPending).MaterialFilled(),
                Button("Refresh", RefreshRows).MaterialOutlined()
            ),
            Material3.TitleSmall($"Progress: {percent}% ({done}/{total})"),
            Progress(percent),
            Material3.BodySecondary(status),
            VStack(8,
                ForEach(rows, r =>
                    Material3.Card(HStack(12,
                        Material3.Body(EditorViewModel.DisplayLine(r)).Flex(1),
                        Material3.Label(EditorViewModel.StatusText(r.Status))
                    )).Padding(12).WithKey($"ed-{r.Id}")
                )
            )
        );
    }
}
