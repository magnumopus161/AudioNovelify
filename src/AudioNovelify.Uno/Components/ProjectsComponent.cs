using AudioNovelify.Infrastructure;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using WinUI = Microsoft.UI.Xaml.Controls;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

public sealed class ProjectsComponent : Component
{
    private enum ProjectDialogKind
    {
        None,
        Create,
        Edit,
        Delete,
    }

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var projectCtx = UseContext(AppContexts.Project);
        var active = projectCtx.ActiveProject;
        var activeSummary = active is not null
            ? projectCtx.Projects.FirstOrDefault(p => p.Id == active.Id)
            : null;

        var (dialogKind, setDialogKind) = UseState(ProjectDialogKind.None);
        var (dialogTarget, setDialogTarget) = UseState<ProjectSummary?>(null);
        var (formName, setFormName) = UseState("");
        var (formDesc, setFormDesc) = UseState("");
        var formNameRef = UseRef("");
        var formDescRef = UseRef("");
        var formNameBoxRef = UseRef<WinUI.TextBox?>(null);
        var formDescBoxRef = UseRef<WinUI.TextBox?>(null);
        var (dialogError, setDialogError) = UseState("");

        var (status, setStatus) = UseState("");
        var (isBusy, setIsBusy) = UseState(false);

        void ResetFormFields(string name, string desc)
        {
            formNameRef.Current = name;
            formDescRef.Current = desc;
            setFormName(name);
            setFormDesc(desc);
            if (formNameBoxRef.Current is { } nameBox)
                nameBox.Text = name;
            if (formDescBoxRef.Current is { } descBox)
                descBox.Text = desc;
        }

        void OpenCreateDialog()
        {
            setDialogTarget(null);
            setDialogError("");
            ResetFormFields("", "");
            setDialogKind(ProjectDialogKind.Create);
        }

        void OpenEditDialog(ProjectSummary target)
        {
            setDialogTarget(target);
            setDialogError("");
            ResetFormFields(target.Name, target.Description);
            setDialogKind(ProjectDialogKind.Edit);
        }

        void OpenDeleteDialog(ProjectSummary target)
        {
            setDialogTarget(target);
            setDialogError("");
            setDialogKind(ProjectDialogKind.Delete);
        }

        void CloseDialog()
        {
            if (isBusy)
                return;

            setDialogKind(ProjectDialogKind.None);
            setDialogTarget(null);
            setDialogError("");
        }

        UseEffect(() =>
        {
            if (projectCtx.PendingCreateProject)
            {
                projectCtx.ConsumeCreateProject();
                OpenCreateDialog();
            }
        }, [projectCtx.PendingCreateProject]);

        Task SubmitFormAsync()
        {
            var liveName = formNameBoxRef.Current?.Text ?? formNameRef.Current ?? formName;
            var liveDesc = formDescBoxRef.Current?.Text ?? formDescRef.Current ?? formDesc;
            if (string.IsNullOrWhiteSpace(liveName))
            {
                setDialogError("Enter a project name.");
                return Task.CompletedTask;
            }

            var isEdit = dialogKind == ProjectDialogKind.Edit && dialogTarget is not null;
            var target = dialogTarget;
            var busyMsg = isEdit ? "Saving project changes..." : "Creating project...";
            var errorPrefix = isEdit ? "Save failed" : "Create failed";

            return ReactorHelpers.RunBusyAsync(setIsBusy, setDialogError, busyMsg, async () =>
            {
                if (isEdit && target is not null)
                {
                    await services.Projects.UpdateProjectAsync(target.Id, liveName, liveDesc);
                    setDialogError("");
                    setDialogKind(ProjectDialogKind.None);
                    setDialogTarget(null);
                    projectCtx.RefreshProjects();
                    setStatus($"Saved changes to '{liveName.Trim()}'.");
                }
                else
                {
                    var created = await services.Projects.CreateProjectAsync(liveName, liveDesc);
                    services.EnsureProjectDirs(created.Id);
                    ResetFormFields("", "");
                    setDialogError("");
                    setDialogKind(ProjectDialogKind.None);
                    setDialogTarget(null);
                    projectCtx.SelectProject(created.Id);
                    projectCtx.RefreshProjects();
                    setStatus($"Created project '{created.Name}'.");
                }
            }, errorPrefix);
        }

        Task ConfirmDeleteAsync()
        {
            if (dialogTarget is not { } target)
                return Task.CompletedTask;

            return ReactorHelpers.RunBusyAsync(setIsBusy, setDialogError, $"Deleting '{target.Name}'...", async () =>
            {
                await services.Projects.DeleteProjectAsync(target.Id);
                services.DeleteProjectDirs(target.Id);
                if (services.Config.ActiveProjectId == target.Id)
                {
                    services.Config.ActiveProjectId = null;
                    await services.Config.SaveAsync();
                }
                setDialogError("");
                setDialogKind(ProjectDialogKind.None);
                setDialogTarget(null);
                projectCtx.RefreshProjects();
                setStatus($"Deleted project '{target.Name}'.");
            }, "Delete failed");
        }

        var actions = HStack(8,
            isBusy ? ProgressIndeterminate().Width(100) : Empty(),
            StudioUI.Badge($"{projectCtx.Projects.Count} projects", BadgeTone.Accent),
            Button("+ New Project", OpenCreateDialog).PrimaryButton().IsEnabled(!isBusy));

        var bodySections = new List<Element>();

        if (active is not null && activeSummary is not null)
        {
            var quickJumps = new (string Label, string Tag)[]
            {
                ("Script", "script"),
                ("Characters & Voices", "voices"),
                ("Voice Designer", "designer"),
                ("Editor", "editor"),
                ("Result", "result"),
            };

            var infoLines = new List<Element>
            {
                StudioUI.FieldLabel("ACTIVE PROJECT"),
                HStack(8,
                    StudioUI.SectionTitle(active.Name),
                    StudioUI.Badge($"{activeSummary.ScriptCount} chunks"),
                    StudioUI.Badge($"{activeSummary.CharacterCount} chars"),
                    StudioUI.Badge($"{activeSummary.RenderedCount} rendered", activeSummary.RenderedCount > 0 ? BadgeTone.Success : BadgeTone.Neutral)),
            };
            if (!string.IsNullOrWhiteSpace(active.Description))
                infoLines.Add(StudioUI.MutedText(active.Description));

            var jumpButtons = quickJumps
                .Select(j => Button(j.Label, () => projectCtx.NavigateTo(j.Tag)).SecondaryButton().IsEnabled(!isBusy))
                .ToArray();

            bodySections.Add(StudioUI.Panel(VStack(12,
                StudioUI.Columns(12,
                    (GridSize.Star(1), VStack(4, infoLines.ToArray())),
                    (GridSize.Auto, Button("Edit", () => OpenEditDialog(activeSummary))
                        .SecondaryButton()
                        .VAlign(VerticalAlignment.Top)
                        .IsEnabled(!isBusy))),
                StudioUI.Divider(),
                HStack(8, jumpButtons))));
        }

        bodySections.Add(StudioUI.Columns(8,
            (GridSize.Star(1), StudioUI.SectionTitle("Project Library")),
            (GridSize.Auto, StudioUI.Badge($"{projectCtx.Projects.Count} total"))));

        bodySections.Add(projectCtx.Projects.Count == 0
            ? StudioUI.Panel(VStack(12,
                StudioUI.CardTitle("No projects yet"),
                StudioUI.MutedText("Create your first audiobook project to isolate scripts, characters, voices, and exports."),
                HStack(0, Button("+ Create First Project", OpenCreateDialog).PrimaryButton().IsEnabled(!isBusy))))
            : VStack(10,
                ForEach(projectCtx.Projects, p =>
                    StudioUI.ListRow(
                        StudioUI.Columns(12,
                            (GridSize.Star(1), VStack(6,
                                HStack(8,
                                    StudioUI.CardTitle(p.Name),
                                    active?.Id == p.Id ? StudioUI.Badge("Active", BadgeTone.Accent) : Empty()
                                ),
                                string.IsNullOrWhiteSpace(p.Description) ? Empty() : StudioUI.MutedText(p.Description),
                                HStack(8,
                                    StudioUI.Badge($"{p.ScriptCount} chunks"),
                                    StudioUI.Badge($"{p.CharacterCount} chars"),
                                    StudioUI.Badge($"{p.RenderedCount} rendered", p.RenderedCount > 0 ? BadgeTone.Success : BadgeTone.Neutral)
                                )
                            )),
                            (GridSize.Auto, HStack(6,
                                Button("Open", () =>
                                {
                                    projectCtx.SelectProject(p.Id);
                                    projectCtx.NavigateTo("script");
                                }).PrimaryButton().IsEnabled(!isBusy),
                                Button("Select", () => projectCtx.SelectProject(p.Id)).SecondaryButton().IsEnabled(!isBusy && active?.Id != p.Id),
                                Button("Edit", () => OpenEditDialog(p)).SecondaryButton().IsEnabled(!isBusy),
                                Button("Delete", () => OpenDeleteDialog(p)).DangerButton().IsEnabled(!isBusy)
                            ).VAlign(VerticalAlignment.Center))),
                        highlighted: active?.Id == p.Id).WithKey($"proj-{p.Id}")
                )
            ));

        var workspacePage = StudioUI.WorkspacePage(
            "Projects",
            "Create, switch, and organize independent audiobook projects.",
            actions,
            string.IsNullOrWhiteSpace(status) ? services.StorageWarning : status,
            VStack(16, bodySections.ToArray()),
            maxWidth: 1100);

        Element? modal = null;
        if (dialogKind is ProjectDialogKind.Create or ProjectDialogKind.Edit)
        {
            var isEdit = dialogKind == ProjectDialogKind.Edit && dialogTarget is not null;
            var modalBody = VStack(12,
                TextBox(formName, v => { formNameRef.Current = v; setFormName(v); },
                        placeholderText: "e.g. Chapter 1 - Mistborn",
                        header: "Project Name")
                    .OnMount(el => formNameBoxRef.Current = el as WinUI.TextBox)
                    .StudioInput(),
                TextBox(formDesc, v => { formDescRef.Current = v; setFormDesc(v); },
                        placeholderText: "Optional project notes or book summary",
                        header: "Description")
                    .OnMount(el =>
                    {
                        var tb = el as WinUI.TextBox;
                        formDescBoxRef.Current = tb;
                        if (tb is not null)
                        {
                            tb.AcceptsReturn = true;
                            // Text was assigned while AcceptsReturn was false, which cuts it to
                            // the first line. Assign the whole description again.
                            tb.Text = formDesc;
                            formDescRef.Current = formDesc;
                            tb.TextWrapping = TextWrapping.Wrap;
                            tb.MinHeight = 84;
                        }
                    })
                    .StudioInput());

            var modalFooter = HStack(8,
                    Button("Cancel", CloseDialog).SecondaryButton().IsEnabled(!isBusy),
                    Button(isEdit ? "Save Changes" : "Create Project", () => _ = SubmitFormAsync())
                        .PrimaryButton()
                        .IsEnabled(!isBusy))
                .HAlign(HorizontalAlignment.Right);

            modal = StudioUI.ModalOverlay(
                    isEdit ? $"Edit Project — {dialogTarget!.Name}" : "New Audiobook Project",
                    isEdit
                        ? "Update project title and notes. Script, characters, and rendered audio remain intact."
                        : "Each project isolates its own script chunks, character voices, reference WAVs, and exports.",
                    modalBody,
                    modalFooter,
                    CloseDialog,
                    status: dialogError,
                    canClose: !isBusy,
                    maxWidth: 500)
                .WithKey($"project-modal-{dialogKind}-{dialogTarget?.Id ?? 0}");
        }
        else if (dialogKind == ProjectDialogKind.Delete && dialogTarget is { } delTarget)
        {
            var summaryChildren = new List<Element> { StudioUI.CardTitle(delTarget.Name) };
            if (!string.IsNullOrWhiteSpace(delTarget.Description))
                summaryChildren.Add(StudioUI.MutedText(delTarget.Description));
            summaryChildren.Add(HStack(8,
                StudioUI.Badge($"{delTarget.ScriptCount} chunks"),
                StudioUI.Badge($"{delTarget.CharacterCount} chars"),
                StudioUI.Badge($"{delTarget.RenderedCount} rendered", delTarget.RenderedCount > 0 ? BadgeTone.Success : BadgeTone.Neutral)));

            var warningBody = VStack(12,
                StudioUI.Panel(VStack(8, summaryChildren.ToArray()), padding: 14),
                StudioUI.BodyText("This permanently deletes the project from the database along with its script rows, character voice assignments, rendered WAVs, and exports on disk."));

            var deleteFooter = HStack(8,
                    Button("Cancel", CloseDialog).SecondaryButton().IsEnabled(!isBusy),
                    Button("Delete Project", () => _ = ConfirmDeleteAsync()).DangerButton().IsEnabled(!isBusy))
                .HAlign(HorizontalAlignment.Right);

            modal = StudioUI.ModalOverlay(
                    $"Delete '{delTarget.Name}'?",
                    "This action cannot be undone.",
                    warningBody,
                    deleteFooter,
                    CloseDialog,
                    status: dialogError,
                    canClose: !isBusy,
                    maxWidth: 460)
                .WithKey($"project-delete-{delTarget.Id}");
        }

        return StudioUI.WithModal(workspacePage, modal);
    }
}
