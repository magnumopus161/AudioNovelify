using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Uno.Services;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Reactor.Layout;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

/// <summary>Where the active project stands on the standard path; each step opens its page.</summary>
public sealed class WorkflowBar : Component
{
    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var projectCtx = UseContext(AppContexts.Project);
        var (steps, setSteps) = UseState<IReadOnlyList<WorkflowStep>>([]);
        var projectId = projectCtx.ActiveProject?.Id;

        // The project summaries are reloaded after every change a page saves.
        UseEffect(() =>
        {
            var disposed = false;
            async Task LoadAsync()
            {
                if (projectId is not int id)
                    return;
                try
                {
                    var project = await services.Projects.GetProjectAsync(id);
                    var rows = await services.Projects.GetScriptRowsAsync(id);
                    var characters = await services.Projects.GetCharactersAsync(id);
                    if (!disposed)
                        setSteps(Workflow.Steps(
                            !string.IsNullOrWhiteSpace(project?.SourceText),
                            rows.Select(r => (r.Speaker, r.Status)).ToList(),
                            characters.Select(c => new CharacterVoiceProfile(c.Name, c.Voice, c.AliasOf, c.ReferenceWavPath)),
                            TtsCapabilities.UsesReferenceAudio(services.Config.TtsProvider, services.Config.TtsModel)));
                }
                catch (Exception ex)
                {
                    services.LogError($"Reading the workflow state failed [project={id}]: {ex}");
                }
            }

            _ = LoadAsync();
            return () => disposed = true;
        }, [projectId ?? 0, projectCtx.Projects]);

        if (steps.Count == 0)
            return Empty();

        return StudioUI.Wrap(6, 6, steps.Select((step, i) =>
        {
            var label = $"{i + 1}. {step.Title}: {step.State}{(step.IsNext ? " (next)" : "")}";
            var button = Button(label, () => projectCtx.NavigateTo(step.Page))
                .AutomationId($"workflow-{i + 1}")
                .Padding(10, 4);
            return (Element)(step.IsNext ? button.PrimaryButton() : button.SecondaryButton());
        }).ToArray()) with { AlignItems = FlexAlign.Center };
    }
}
