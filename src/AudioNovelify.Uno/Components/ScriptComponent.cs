using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;
using WinUI = Microsoft.UI.Xaml.Controls;

namespace AudioNovelify.Uno.Components;

public sealed class ScriptComponent : Component
{
    private const string DefaultAnnotateSystem =
        "Split book text into JSON chunks with speaker, text, emotion, intensity, instruct.";
    private const string DefaultAnnotateUser = "Annotate this book text as a JSON array:";

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var (bookText, setBookText) = UseState("");
        var (status, setStatus) = UseState("");
        var (isBusy, setIsBusy) = UseState(false);
        var (rows, setRows) = UseState(new List<ScriptRow>());

        UseEffect(() => setRows(services.Db.ScriptRows.OrderBy(r => r.Id).ToList()), []);

        async Task LoadTxtAsync(string path)
        {
            try
            {
                var content = await File.ReadAllTextAsync(path);
                setBookText(content);
                setStatus($"Loaded {Path.GetFileName(path)}.");
            }
            catch (Exception ex)
            {
                setStatus($"Load failed: {ex.Message}");
            }
        }

        Task GenerateAsync()
        {
            if (string.IsNullOrWhiteSpace(bookText))
            {
                setStatus("Enter book text first.");
                return Task.CompletedTask;
            }

            return ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Annotating script...", async () =>
            {
                var cfg = services.Config;
                var (sysPrompt, usrPrompt) = PromptService.Resolve(
                    cfg.AnnotatePromptPath, DefaultAnnotateSystem, DefaultAnnotateUser);
                var annotator = new LlmScriptAnnotator(
                    services.Http, cfg.LlmBaseUrl, cfg.LlmApiKey, cfg.LlmModel, sysPrompt, usrPrompt);
                var chunks = await annotator.AnnotateAsync(bookText);

                services.Db.ScriptRows.RemoveRange(services.Db.ScriptRows);
                foreach (var c in chunks)
                {
                    services.Db.ScriptRows.Add(new ScriptRow
                    {
                        Speaker = c.Speaker,
                        Text = c.Text,
                        Emotion = c.Emotion,
                        Intensity = c.Intensity,
                        Instruct = c.Instruct,
                        Status = "pending",
                    });
                }
                await services.Db.SaveChangesAsync();
                var updated = services.Db.ScriptRows.OrderBy(r => r.Id).ToList();
                setRows(updated);
                setStatus($"Generated {updated.Count} chunks.");
            }, "Generate failed");
        }

        Task ReviewAsync()
        {
            var existing = services.Db.ScriptRows.OrderBy(r => r.Id).ToList();
            if (existing.Count == 0)
            {
                setStatus("No script rows to review.");
                return Task.CompletedTask;
            }

            return ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Reviewing script...", async () =>
            {
                var cfg = services.Config;
                var current = existing
                    .Select(r => new ScriptChunk(r.Id, r.Speaker, r.Text, r.Emotion, r.Intensity, r.Instruct, r.Status, r.PauseAfterMs))
                    .ToList();
                var reviewer = new LlmScriptReviewer(services.Http, cfg.LlmBaseUrl, cfg.LlmApiKey, cfg.LlmModel);
                var reviewed = await reviewer.ReviewAsync(current);
                foreach (var c in reviewed)
                {
                    var row = services.Db.ScriptRows.Find(c.Id);
                    if (row is not null)
                    {
                        row.Emotion = c.Emotion;
                        row.Intensity = c.Intensity;
                        row.Instruct = c.Instruct;
                    }
                }
                await services.Db.SaveChangesAsync();
                setRows(services.Db.ScriptRows.OrderBy(r => r.Id).ToList());
                setStatus("Reviewed.");
            }, "Review failed");
        }

        return ReactorHelpers.PageScroll("Script",
            TextBox(bookText, setBookText, placeholderText: "Paste book text or .txt content here", header: "Book Text")
                .OnMount(el =>
                {
                    var tb = (WinUI.TextBox)el;
                    tb.AcceptsReturn = true;
                    tb.TextWrapping = TextWrapping.Wrap;
                    tb.MinHeight = 180;
                }),
            HStack(12,
                Button("Generate Annotated Script", () => _ = GenerateAsync()).MaterialFilled().IsEnabled(!isBusy),
                Button("Review Script", () => _ = ReviewAsync()).MaterialTonal().IsEnabled(!isBusy),
                ReactorHelpers.BrowseFileButton("Load .txt...", path => _ = LoadTxtAsync(path), isEnabled: !isBusy),
                isBusy ? ProgressIndeterminate().Width(120) : Empty()
            ),
            Material3.BodySecondary(status),
            VStack(8,
                ForEach(rows, r =>
                    Material3.Card(VStack(4,
                        HStack(8,
                            Material3.TitleSmall(r.Speaker),
                            Material3.Label($"[{r.Emotion}]")
                        ),
                        Material3.Body(r.Text)
                    )).Padding(12).WithKey($"row-{r.Id}")
                )
            )
        );
    }
}
