using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.Infrastructure.VoicePacks;
using AudioNovelify.UI;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

public sealed class VoicesComponent : Component
{
    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var projectCtx = UseContext(AppContexts.Project);
        if (projectCtx.ActiveProject is not { } project)
            return ReactorHelpers.NoProjectSelected("Characters & Voices", projectCtx.NavigateTo, projectCtx.OpenCreateProject);

        // Design WAV stays off unless the TTS model actually uses reference audio when rendering.

        var canDesign = TtsCapabilities.UsesReferenceAudio(services.Config.TtsProvider, services.Config.TtsModel);

        var fallbackVoice = string.IsNullOrWhiteSpace(services.Config.Voice)
            ? "coral"
            : services.Config.Voice;
        var (characters, setCharacters) = UseState(new List<CharacterRow>());
        var (newName, setNewName) = UseState("");
        var (newVoice, setNewVoice) = UseState("");
        var (newAliasOf, setNewAliasOf) = UseState("");
        var (status, setStatus) = UseState("");
        var (isBusy, setIsBusy) = UseState(false);
        // Voice-pack dialog state (M3 cast packs): pending apply summary + import file path.
        var (packSummary, setPackSummary) = UseState<PackApplyResult?>(null);
        var (importPath, setImportPath) = UseState("");
        // Auto-cast dialog state (M3 cast packs F3): character being cast + ranked candidates.
        var (castingChar, setCastingChar) = UseState<CharacterRow?>(null);
        var (castCandidates, setCastCandidates) = UseState<IReadOnlyList<AutoCastCandidate>?>(null);

        UseEffect(() =>
        {
            var disposed = false;
            async Task LoadAsync()
            {
                try
                {
                    var loaded = await services.Projects.GetCharactersAsync(project.Id);
                    if (!disposed)
                        setCharacters(loaded.ToList());
                }
                catch (Exception ex)
                {
                    if (!disposed)
                        setStatus($"Failed to load characters: {ex.Message}");
                }
            }
            _ = LoadAsync();
            return () => disposed = true;
        }, [project.Id]);

        void UpdateChar(int id, Action<CharacterRow> mutate)
        {
            var next = characters.Select(item =>
            {
                if (item.Id != id)
                    return item;
                var copy = new CharacterRow
                {
                    Id = item.Id,
                    ProjectId = item.ProjectId,
                    Name = item.Name,
                    Voice = item.Voice,
                    AliasOf = item.AliasOf,
                    PersonaDescription = item.PersonaDescription,
                    SampleText = item.SampleText,
                    ReferenceWavPath = item.ReferenceWavPath,
                    Notes = item.Notes,
                };
                mutate(copy);
                return copy;
            }).ToList();
            setCharacters(next);
        }

        Task SyncFromScriptAsync() =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Syncing characters from script...", async () =>
            {
                var synced = await services.Projects.SyncCharactersFromScriptAsync(project.Id);
                setCharacters(synced.ToList());
                projectCtx.RefreshProjects();
                setStatus($"Loaded {synced.Count} characters.");
            }, "Sync failed");

        Task AddCharacterAsync()
        {
            if (string.IsNullOrWhiteSpace(newName))
            {
                setStatus("Enter a character name.");
                return Task.CompletedTask;
            }

            return ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Adding character...", async () =>
            {
                await services.Projects.UpsertCharacterAsync(
                    project.Id,
                    newName,
                    newVoice.Trim(),
                    newAliasOf,
                    "",
                    "",
                    "");
                var refreshed = await services.Projects.GetCharactersAsync(project.Id);
                setCharacters(refreshed.ToList());
                setNewName("");
                setNewVoice("");
                setNewAliasOf("");
                projectCtx.RefreshProjects();
                setStatus($"Saved character '{newName.Trim()}'.");
            }, "Add failed");
        }

        Task GeneratePersonasAsync() =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Generating personas...", async () =>
            {
                var current = characters.Count > 0
                    ? characters
                    : (await services.Projects.SyncCharactersFromScriptAsync(project.Id)).ToList();

                if (current.Count == 0)
                {
                    setStatus("No characters in project. Add one or generate a script first.");
                    return;
                }

                var personaSvc = new PersonaService(services.Llm);
                var scriptRows = await services.Projects.GetScriptRowsAsync(project.Id);
                services.EnsureProjectDirs(project.Id);
                var voicesDir = services.ProjectVoicesDir(project.Id);

                // Accumulated results; each character is persisted as soon as it
                // succeeds so one failure cannot lose the others' work.
                var updated = new List<CharacterRow>(current.Count);
                var generatedCount = 0;
                var failedNames = new List<string>();

                foreach (var ch in current)
                {
                    if (!string.IsNullOrWhiteSpace(ch.AliasOf))
                    {
                        updated.Add(ch);
                        continue;
                    }

                    try
                    {
                        var samples = scriptRows
                            .Where(r => string.Equals(r.Speaker, ch.Name, StringComparison.OrdinalIgnoreCase))
                            .Select(r => r.Text)
                            .Take(20)
                            .ToList();
                        var persona = await personaSvc.GenerateAsync(ch.Name, samples);
                        var sampleText = string.IsNullOrWhiteSpace(persona.SampleText)
                            ? $"Hello, I am {ch.Name}."
                            : persona.SampleText;
                        // Without a backend that uses reference audio, only the persona text is generated.
                        var refPath = ch.ReferenceWavPath;
                        if (canDesign)
                        {
                            var wav = await services.Tts.VoiceDesignAsync(persona.Description, sampleText);
                            var safeName = StoragePaths.SanitizeFileName(ch.Name.ToLowerInvariant(), "speaker");
                            refPath = Path.Combine(voicesDir, $"{safeName}.wav");
                            await File.WriteAllBytesAsync(refPath, wav);
                            await File.WriteAllTextAsync(Path.ChangeExtension(refPath, ".txt"), sampleText);
                        }

                        updated.Add(new CharacterRow
                        {
                            Id = ch.Id,
                            ProjectId = ch.ProjectId,
                            Name = ch.Name,
                            Voice = ch.Voice,
                            AliasOf = ch.AliasOf,
                            PersonaDescription = persona.Description,
                            SampleText = sampleText,
                            ReferenceWavPath = refPath,
                            Notes = ch.Notes,
                        });

                        // Incremental save: persist this character's result before
                        // moving to the next one.
                        await services.Projects.SaveCharactersAsync(project.Id, updated);
                        generatedCount++;
                    }
                    catch (Exception ex)
                    {
                        // One bad character should not abort the rest of the loop.
                        failedNames.Add(ch.Name);
                        System.Diagnostics.Trace.TraceWarning(
                            $"Persona generation failed for '{ch.Name}': {ex.Message}");
                        updated.Add(ch);
                        await services.Projects.SaveCharactersAsync(project.Id, updated);
                    }
                }

                var reloaded = await services.Projects.GetCharactersAsync(project.Id);
                setCharacters(reloaded.ToList());
                projectCtx.RefreshProjects();
                setStatus(failedNames.Count == 0
                    ? $"Generated {generatedCount} character voice personas."
                    : $"Generated {generatedCount} persona(s); failed: {string.Join(", ", failedNames)}.");
            }, "Persona generation failed");

        Task DesignForCharacterAsync(CharacterRow ch) =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, $"Designing voice for {ch.Name}...", async () =>
            {
                var desc = string.IsNullOrWhiteSpace(ch.PersonaDescription)
                    ? $"{ch.Name} speaking voice"
                    : ch.PersonaDescription.Trim();
                var sample = string.IsNullOrWhiteSpace(ch.SampleText)
                    ? $"Hello, I am {ch.Name}."
                    : ch.SampleText.Trim();
                var wav = await services.Tts.VoiceDesignAsync(desc, sample);
                services.EnsureProjectDirs(project.Id);
                var safeName = StoragePaths.SanitizeFileName(ch.Name.ToLowerInvariant(), "speaker");
                var refPath = Path.Combine(services.ProjectVoicesDir(project.Id), $"{safeName}.wav");
                await File.WriteAllBytesAsync(refPath, wav);
                await File.WriteAllTextAsync(Path.ChangeExtension(refPath, ".txt"), sample);

                await services.Projects.UpsertCharacterAsync(
                    project.Id,
                    ch.Name,
                    ch.Voice,
                    ch.AliasOf,
                    desc,
                    sample,
                    refPath,
                    ch.Notes);
                var reloaded = await services.Projects.GetCharactersAsync(project.Id);
                setCharacters(reloaded.ToList());
                projectCtx.RefreshProjects();
                setStatus($"Saved designed voice for {ch.Name}.");
            }, "Design voice failed");

        // ---------- Auto-cast (M3 cast packs F3) ----------

        Task AutoCastForCharacterAsync(CharacterRow ch) =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, $"Auto-casting {ch.Name}...", async () =>
            {
                var catalogClient = new VoiceCatalogClient(services.Http, () => new TtsProviderSettings(
                    TtsProviderSettings.ParseProvider(services.Config.TtsProvider),
                    services.Config.TtsBaseUrl,
                    services.Config.TtsApiKey,
                    services.Config.TtsModel,
                    services.Config.Voice));
                var catalog = await catalogClient.ListAsync();
                if (catalog.Voices.Count == 0)
                {
                    setStatus(catalog.Error ?? "No voice catalog available.");
                    return;
                }

                // Casting hints are best-effort: name + persona description alone
                // already drive the scorer, and an LLM failure must not block.
                CastingHints? hints = null;
                try
                {
                    hints = await new PersonaService(services.Llm).GetCastingHintsAsync(
                        ch.Name, ch.PersonaDescription);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.TraceWarning(
                        $"Casting hints skipped for '{ch.Name}': {ex.Message}");
                }

                var desc = !string.IsNullOrWhiteSpace(ch.PersonaDescription)
                    ? ch.PersonaDescription
                    : ch.SampleText;
                var candidates = AutoCaster.Rank(ch.Name, desc, hints, catalog.Voices, topN: 8);
                setCastCandidates(candidates);
                setCastingChar(ch);
            }, "Auto-cast failed");

        void AssignVoice(CharacterRow ch, string voiceId)
        {
            UpdateChar(ch.Id, x => x.Voice = voiceId);
            var duplicates = characters
                .Where(other => other.Id != ch.Id
                    && !string.IsNullOrWhiteSpace(other.Voice)
                    && string.Equals(other.Voice, voiceId, StringComparison.OrdinalIgnoreCase))
                .Select(other => other.Name)
                .ToList();
            setCastingChar(null);
            setCastCandidates(null);
            setStatus(duplicates.Count > 0
                ? $"Assigned voice to {ch.Name}, but it duplicates {string.Join(", ", duplicates)} - review the cast lint."
                : $"Assigned voice to {ch.Name}. Press Save All to persist.");
        }

        Task SaveAllAsync() =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Saving characters...", async () =>
            {
                await services.Projects.SaveCharactersAsync(project.Id, characters);
                var reloaded = await services.Projects.GetCharactersAsync(project.Id);
                setCharacters(reloaded.ToList());
                projectCtx.RefreshProjects();
                setStatus($"Saved {reloaded.Count} characters.");
            }, "Save failed");

        Task DeleteCharacterAsync(int characterId) =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Deleting character...", async () =>
            {
                await services.Projects.DeleteCharacterAsync(project.Id, characterId);
                var reloaded = await services.Projects.GetCharactersAsync(project.Id);
                setCharacters(reloaded.ToList());
                projectCtx.RefreshProjects();
                setStatus("Deleted character.");
            }, "Delete failed");

        // ---------- Voice packs (M3 cast-packs F1/F2) ----------

        var packStore = new VoicePackStore(Path.Combine(services.DataDir, VoicePackStore.PacksSubfolder));

        Task ImportPackAsync() =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Importing voice pack...", async () =>
            {
                if (string.IsNullOrWhiteSpace(importPath))
                {
                    setStatus("Pick a pack file to import first.");
                    return;
                }

                var pack = packStore.ImportFile(importPath);
                setImportPath("");
                setStatus($"Imported voice pack '{pack.Name}' ({pack.Entries.Count} entries).");
            }, "Import pack failed");

        Task ExportPackAsync(VoicePack pack) =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Exporting voice pack...", async () =>
            {
                var target = Path.Combine(services.ProjectsDir, StoragePaths.SanitizeFileName(pack.Name, "cast") + VoicePackStore.PackFileExtension);
                packStore.Export(pack, target);
                setStatus($"Exported voice pack '{pack.Name}' to {target}.");
            }, "Export pack failed");

        Task ApplyPackAsync(VoicePack pack) =>
            ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, $"Applying voice pack '{pack.Name}'...", async () =>
            {
                var result = packStore.Apply(pack, characters);
                if (result.AppliedCount > 0)
                {
                    await services.Projects.SaveCharactersAsync(project.Id, characters);
                    var reloaded = await services.Projects.GetCharactersAsync(project.Id);
                    setCharacters(reloaded.ToList());
                    projectCtx.RefreshProjects();
                }

                setPackSummary(result);
                setStatus($"Applied voice pack '{pack.Name}': {result.Summary}");
            }, "Apply pack failed");

        var profiles = characters
            .Select(c => new CharacterVoiceProfile(c.Name, c.Voice, c.AliasOf, c.ReferenceWavPath))
            .ToList();
        var voiceResolver = new CharacterVoiceResolverInstance(profiles, fallbackVoice);
        var lintByCharacter = CastLint.LintByCharacter(
            characters.Select(c => voiceResolver.Resolve(c.Name)));

        var actions = HStack(8,
            isBusy ? ProgressIndeterminate().Width(100) : Empty(),
            Button("Sync from Script", () => _ = SyncFromScriptAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Save All", () => _ = SaveAllAsync()).SecondaryButton().IsEnabled(!isBusy),
            Button("Generate Personas", () => _ = GeneratePersonasAsync()).PrimaryButton().IsEnabled(!isBusy));

        var lintCount = lintByCharacter.Count;

        var addPanel = StudioUI.Panel(VStack(12,
            StudioUI.SectionTitle("Add Character"),
            StudioUI.Columns(12,
                (GridSize.Star(1.4), TextBox(newName, setNewName, placeholderText: "e.g. ELENA", header: "Name").StudioInput()),
                (GridSize.Star(1), TextBox(newVoice, setNewVoice, placeholderText: fallbackVoice, header: "Voice").StudioInput()),
                (GridSize.Star(1), TextBox(newAliasOf, setNewAliasOf, placeholderText: "(none)", header: "Alias of").StudioInput()),
                (GridSize.Auto, Button("Add Character", () => _ = AddCharacterAsync())
                    .PrimaryButton()
                    .VAlign(VerticalAlignment.Bottom)
                    .IsEnabled(!isBusy)))
        ));

        // Voice-pack panel: import a pack file, then apply/export stored packs.
        var storedPacks = packStore.ListPacks(out var packWarnings);
        var packRows = new List<Element>();
        foreach (var p in storedPacks)
        {
            packRows.Add(StudioUI.ListRow(
                StudioUI.Columns(12,
                    (GridSize.Star(1), StudioUI.CardTitle(p.Name).VAlign(VerticalAlignment.Center)),
                    (GridSize.Auto, StudioUI.Badge($"{p.Entries.Count} entries")),
                    (GridSize.Auto, Button("Apply", () => _ = ApplyPackAsync(p)).PrimaryButton().IsEnabled(!isBusy)),
                    (GridSize.Auto, Button("Export", () => _ = ExportPackAsync(p)).SecondaryButton().IsEnabled(!isBusy)))
                .WithKey($"pack-{p.Name}")));
        }

        Element packListSection = storedPacks.Count == 0
            ? StudioUI.MutedText("No voice packs stored yet. Import a pack file to apply a cast across projects.")
            : VStack(8, packRows.ToArray());

        var packPanel = StudioUI.Panel(VStack(12,
            StudioUI.SectionTitle("Voice Packs"),
            StudioUI.Columns(12,
                (GridSize.Star(1), TextBox(importPath, setImportPath, placeholderText: "Path to *.voicepack.json", header: "Pack file").StudioInput()),
                (GridSize.Auto, ReactorHelpers.BrowseFileButton("Browse...", setImportPath, isEnabled: !isBusy).VAlign(VerticalAlignment.Bottom)),
                (GridSize.Auto, Button("Import Pack", () => _ = ImportPackAsync())
                    .PrimaryButton()
                    .VAlign(VerticalAlignment.Bottom)
                    .IsEnabled(!isBusy))),
            packListSection,
            packWarnings.Count > 0 ? StudioUI.MutedText(string.Join("  ", packWarnings)) : Empty()));

        var lintBadge = lintCount > 0
            ? StudioUI.Badge($"{lintCount} voice conflicts", BadgeTone.Warning)
            : StudioUI.Badge("No voice conflicts", BadgeTone.Success);

        Element charactersSection = characters.Count == 0
            ? StudioUI.EmptyState("No characters configured", "Add a character above or click Sync from Script after annotating.")
            : VStack(10,
                ForEach(characters, c =>
                {
                    var resolved = voiceResolver.Resolve(c.Name);
                    var resolvedSummary = string.IsNullOrWhiteSpace(resolved.ReferenceWavPath)
                        ? $"Effective voice: {resolved.Voice}"
                        : $"Effective voice: {resolved.Voice} | Ref: {Path.GetFileName(resolved.ReferenceWavPath)}";

                    // Cast lint (M3): warn when two characters resolve to the same voice.
                    Element lintBadgeEl = lintByCharacter.TryGetValue(c.Name, out var lint)
                        ? StudioUI.Badge($"Shared voice '{lint.Voice}'", BadgeTone.Warning)
                        : Empty();

                    return StudioUI.ListRow(VStack(10,
                        StudioUI.Columns(10,
                            (GridSize.Auto, StudioUI.CardTitle(c.Name).VAlign(VerticalAlignment.Center)),
                            (GridSize.Auto, lintBadgeEl),
                            (GridSize.Star(1), StudioUI.Badge(resolvedSummary, BadgeTone.Accent).HAlign(HorizontalAlignment.Left)),
                            (GridSize.Auto, Button("Auto-cast", () => _ = AutoCastForCharacterAsync(c)).SecondaryButton().IsEnabled(!isBusy)),
                            (GridSize.Auto, Button("Delete", () => _ = DeleteCharacterAsync(c.Id)).DangerButton().IsEnabled(!isBusy))),
                        StudioUI.Divider(),
                        StudioUI.Columns(12,
                            (GridSize.Px(170), TextBox(c.Voice, v => UpdateChar(c.Id, x => x.Voice = v),
                                placeholderText: fallbackVoice, header: "Voice").StudioInput()),
                            (GridSize.Px(170), TextBox(c.AliasOf, a => UpdateChar(c.Id, x => x.AliasOf = a),
                                placeholderText: "(none)", header: "Alias of").StudioInput()),
                            (GridSize.Star(1), TextBox(c.PersonaDescription, d => UpdateChar(c.Id, x => x.PersonaDescription = d),
                                placeholderText: "Voice persona description", header: "Persona Description").StudioInput())),
                        StudioUI.Columns(8,
                            (GridSize.Star(1), TextBox(c.ReferenceWavPath, p => UpdateChar(c.Id, x => x.ReferenceWavPath = p),
                                placeholderText: "(optional reference .wav)", header: "Reference WAV").StudioInput()),
                            (GridSize.Auto, ReactorHelpers.BrowseFileButton("Browse...",
                                p => UpdateChar(c.Id, x => x.ReferenceWavPath = p),
                                isEnabled: !isBusy).VAlign(VerticalAlignment.Bottom)),
                            (GridSize.Auto, Button("Design WAV", () => _ = DesignForCharacterAsync(c))
                                .SecondaryButton()
                                .VAlign(VerticalAlignment.Bottom)
                                .IsEnabled(!isBusy && canDesign && !string.IsNullOrWhiteSpace(c.ReferenceWavPath))))
                    )).WithKey($"char-{c.Id}");
                })
            );

        Element? packModal = null;
        if (packSummary is { } summary)
        {
            var summaryBody = VStack(10,
                HStack(8,
                    StudioUI.Badge($"{summary.AppliedCount} applied", BadgeTone.Success),
                    StudioUI.Badge($"{summary.SkippedCount} skipped", BadgeTone.Neutral),
                    StudioUI.Badge($"{summary.UnmatchedCount} unmatched", summary.UnmatchedCount > 0 ? BadgeTone.Warning : BadgeTone.Neutral)),
                summary.Applied.Count > 0
                    ? StudioUI.MutedText($"Applied: {string.Join(", ", summary.Applied)}")
                    : Empty(),
                summary.Skipped.Count > 0
                    ? StudioUI.MutedText($"Skipped (pack carried no voice): {string.Join(", ", summary.Skipped)}")
                    : Empty(),
                summary.UnmatchedPackNames.Count > 0
                    ? StudioUI.MutedText($"Not in this project: {string.Join(", ", summary.UnmatchedPackNames)}")
                    : Empty());

            packModal = StudioUI.ModalOverlay(
                "Apply Voice Pack — Summary",
                "Characters matched case-insensitively by name or alias. Existing voices are only changed where the pack carries one.",
                summaryBody,
                HStack(8, Button("Close", () => setPackSummary(null)).PrimaryButton())
                    .HAlign(HorizontalAlignment.Right),
                () => setPackSummary(null),
                maxWidth: 460)
                .WithKey("pack-apply-summary");
        }

        // Auto-cast candidate picker modal (M3 F3): advisory only - the user
        // confirms a pick; nothing is persisted until Save All.
        Element? autocastModal = null;
        if (castingChar is { } castTarget && castCandidates is { } candidates)
        {
            var candidateRows = new List<Element>();
            foreach (var candidate in candidates)
            {
                var reasons = candidate.Reasons.Count > 0
                    ? string.Join(" · ", candidate.Reasons)
                    : "no matching signals";
                var meta = string.Join(" | ", new[]
                {
                    candidate.Voice.Gender,
                    candidate.Voice.Age,
                    candidate.Voice.Description,
                }.Where(part => !string.IsNullOrWhiteSpace(part)));

                candidateRows.Add(StudioUI.ListRow(VStack(6,
                    StudioUI.Columns(12,
                        (GridSize.Star(1), StudioUI.CardTitle(
                            string.IsNullOrWhiteSpace(candidate.Voice.Name)
                                ? candidate.Voice.VoiceId
                                : candidate.Voice.Name).VAlign(VerticalAlignment.Center)),
                        (GridSize.Auto, StudioUI.Badge($"{Math.Round(candidate.Score * 100)}% fit",
                            candidate.Score >= 0.5 ? BadgeTone.Success : BadgeTone.Neutral)),
                        (GridSize.Auto, Button("Assign", () => AssignVoice(castTarget, candidate.Voice.VoiceId))
                            .PrimaryButton()
                            .IsEnabled(!isBusy)
                            .VAlign(VerticalAlignment.Center))),
                    StudioUI.MutedText($"{candidate.Voice.VoiceId} · {reasons}"),
                    !string.IsNullOrWhiteSpace(meta) ? StudioUI.MutedText(meta) : Empty()))
                    .WithKey($"candidate-{candidate.Voice.VoiceId}"));
            }

            autocastModal = StudioUI.ModalOverlay(
                $"Auto-cast — {castTarget.Name}",
                "Ranked suggestions from the voice catalog. Auto-cast proposes; you decide. The pick is applied to the row but persists only after Save All.",
                VStack(10, StudioUI.VScroll(VStack(8, candidateRows.ToArray())).MaxHeight(360)),
                HStack(8, Button("Close", () => { setCastingChar(null); setCastCandidates(null); }).SecondaryButton())
                    .HAlign(HorizontalAlignment.Right),
                () => { setCastingChar(null); setCastCandidates(null); },
                maxWidth: 520)
                .WithKey("autocast-candidates");
        }

        var page = StudioUI.ProjectWorkspacePage(
            projectCtx,
            project,
            "Characters & Voices",
            "Assign voices, aliases, and reference WAV clones per character.",
            actions,
            status,
            VStack(16,
                addPanel,
                packPanel,
                Component<PronunciationPanel>().WithKey($"pronunciation-{project.Id}"),
                StudioUI.Columns(8,
                    (GridSize.Star(1), StudioUI.SectionTitle("Cast & Voice Assignments")),
                    (GridSize.Auto, lintBadge),
                    (GridSize.Auto, StudioUI.Badge($"{characters.Count} characters"))),
                charactersSection));

        return StudioUI.WithModal(StudioUI.WithModal(page, packModal), autocastModal);
    }
}
