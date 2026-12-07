using AudioNovelify.Gateway;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

public sealed class TrainingComponent : Component
{
    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var (adapter, setAdapter) = UseState("");
        var (dataset, setDataset) = UseState("");
        var (epochs, setEpochs) = UseState(25.0);
        var (models, setModels) = UseState(new List<LoraModel>());
        var (status, setStatus) = UseState("");
        var (isBusy, setIsBusy) = UseState(false);
        var pollCtsRef = UseRef<CancellationTokenSource?>(null);

        async Task LoadModelsAsync()
        {
            try
            {
                var list = await services.Lora.ListModelsAsync();
                setModels(list.ToList());
            }
            catch (Exception ex)
            {
                setStatus($"Sidecar unavailable: {ex.Message}");
            }
        }

        void CancelPolling()
        {
            if (pollCtsRef.Current is null)
                return;
            pollCtsRef.Current.Cancel();
            pollCtsRef.Current.Dispose();
            pollCtsRef.Current = null;
        }

        UseEffect(() =>
        {
            _ = LoadModelsAsync();
            return CancelPolling;
        }, []);

        async Task PollJobAsync(string jobId, CancellationToken ct)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var st = await services.Lora.GetStatusAsync(jobId, ct);
                    setStatus($"{st.Status} {st.Progress:P0}");
                    if (st.Status is "done" or "error")
                    {
                        await LoadModelsAsync();
                        setIsBusy(false);
                        return;
                    }
                    if (!await timer.WaitForNextTickAsync(ct))
                        return;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                setIsBusy(false);
                setStatus($"Polling failed: {ex.Message}");
            }
        }

        async Task StartTrainingAsync()
        {
            if (string.IsNullOrWhiteSpace(adapter) || string.IsNullOrWhiteSpace(dataset))
            {
                setStatus("Provide both an adapter name and dataset name.");
                return;
            }

            CancelPolling();
            var cts = new CancellationTokenSource();
            pollCtsRef.Current = cts;
            setIsBusy(true);

            try
            {
                var ep = Math.Max(1, (int)Math.Round(epochs));
                var jobId = await services.Lora.StartTrainAsync(
                    new LoraTrainRequest(adapter.Trim(), dataset.Trim(), ep, "5e-6", 32, 64),
                    cts.Token);
                setStatus($"Training {jobId}...");
                _ = PollJobAsync(jobId, cts.Token);
            }
            catch (Exception ex)
            {
                setIsBusy(false);
                setStatus($"Training failed: {ex.Message}");
            }
        }

        return ReactorHelpers.PageScroll("LoRA Training",
            TextBox(adapter, setAdapter, header: "Adapter"),
            TextBox(dataset, setDataset, header: "Dataset"),
            NumberBox(epochs, v => setEpochs(double.IsNaN(v) ? 1 : Math.Max(1, Math.Round(v))), header: "Epochs"),
            HStack(12,
                Button("Start Training", () => _ = StartTrainingAsync()).MaterialFilled().IsEnabled(!isBusy),
                Button("Refresh Models", () => _ = LoadModelsAsync()).MaterialOutlined().IsEnabled(!isBusy),
                isBusy ? ProgressIndeterminate().Width(120) : Empty()
            ),
            Material3.BodySecondary(status),
            VStack(8,
                ForEach(models, m =>
                    Material3.Card(HStack(8,
                        Material3.TitleSmall(m.Name),
                        Material3.Label(m.AdapterId)
                    )).Padding(12).WithKey($"lora-{m.AdapterId}")
                )
            )
        );
    }
}
