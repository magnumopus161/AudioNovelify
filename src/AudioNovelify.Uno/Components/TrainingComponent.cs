using AudioNovelify.Gateway;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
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
                System.Diagnostics.Trace.TraceInformation("LoRA job polling canceled.");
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

        var actions = HStack(8,
            isBusy ? ProgressIndeterminate().Width(100) : Empty(),
            Button("Refresh Models", () => _ = LoadModelsAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Start Training", () => _ = StartTrainingAsync()).PrimaryButton().IsEnabled(!isBusy));

        var jobPanel = StudioUI.Panel(VStack(12,
            StudioUI.SectionTitle("Training Job"),
            TextBox(adapter, setAdapter, placeholderText: "my-narrator-lora", header: "Adapter Name").StudioInput(),
            TextBox(dataset, setDataset, placeholderText: "dataset project name", header: "Dataset").StudioInput(),
            NumberBox(epochs, v => setEpochs(double.IsNaN(v) ? 1 : Math.Max(1, Math.Round(v))), header: "Epochs").StudioInput(),
            StudioUI.Divider(),
            StudioUI.FieldLabel("TRAINING PRESET"),
            HStack(8,
                StudioUI.Badge("LR 5e-6"),
                StudioUI.Badge("Rank 32"),
                StudioUI.Badge("Alpha 64")
            )
        ));

        var modelsPanel = StudioUI.Panel(VStack(12,
            StudioUI.Columns(8,
                (GridSize.Star(1), StudioUI.SectionTitle("Trained Adapters")),
                (GridSize.Auto, StudioUI.Badge($"{models.Count} models", models.Count > 0 ? BadgeTone.Accent : BadgeTone.Neutral))),
            models.Count == 0
                ? StudioUI.EmptyState("No trained adapters found", "Start a LoRA training job on the left or click Refresh Models once the sidecar is online.")
                : VStack(8,
                    ForEach(models, m =>
                        StudioUI.ListRow(StudioUI.Columns(10,
                            (GridSize.Star(1), StudioUI.CardTitle(m.Name).VAlign(VerticalAlignment.Center)),
                            (GridSize.Auto, StudioUI.Badge(m.AdapterId, BadgeTone.Accent))))
                            .WithKey($"lora-{m.AdapterId}")
                    )
                )
        ));

        return StudioUI.WorkspacePage(
            "LoRA Training",
            "Fine-tune custom LoRA voice adapters from curated datasets.",
            actions,
            status,
            StudioUI.Columns(20,
                (GridSize.Star(1), jobPanel.VAlign(VerticalAlignment.Top)),
                (GridSize.Star(1), modelsPanel.VAlign(VerticalAlignment.Top))));
    }
}
