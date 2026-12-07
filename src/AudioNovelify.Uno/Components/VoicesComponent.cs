using AudioNovelify.Gateway;
using AudioNovelify.UI;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

public sealed record SpeakerDraft(string Speaker, string Voice, string AliasOf, string AssignedRefPath);

public sealed class VoicesComponent : Component
{
    private static List<SpeakerDraft> LoadSpeakerDrafts(AudioNovelify.Uno.Services.AppServices services)
    {
        var defaultVoice = string.IsNullOrWhiteSpace(services.Config.Voice) ? "Ryan" : services.Config.Voice;
        return services.Db.ScriptRows
            .Select(r => r.Speaker)
            .Distinct()
            .ToList()
            .Select(s => new SpeakerDraft(
                s,
                defaultVoice,
                services.Config.Aliases.GetValueOrDefault(s, ""),
                services.Config.VoiceAssignments.GetValueOrDefault(s, "")))
            .ToList();
    }

    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var (speakers, setSpeakers) = UseState(new List<SpeakerDraft>());
        var (status, setStatus) = UseState("");
        var (isBusy, setIsBusy) = UseState(false);

        UseEffect(() => setSpeakers(LoadSpeakerDrafts(services)), []);

        void RefreshSpeakers()
        {
            var fresh = LoadSpeakerDrafts(services);
            setSpeakers(fresh);
            setStatus(fresh.Count == 0 ? "No speakers found in script." : $"Loaded {fresh.Count} speakers.");
        }

        Task GeneratePersonasAsync()
        {
            var current = speakers.Count == 0 ? LoadSpeakerDrafts(services) : speakers;
            if (current.Count == 0)
            {
                setStatus("No speakers found in script.");
                return Task.CompletedTask;
            }

            return ReactorHelpers.RunBusyAsync(setIsBusy, setStatus, "Generating personas...", async () =>
            {
                var cfg = services.Config;
                var personaSvc = new PersonaService(services.Http, cfg.LlmBaseUrl, cfg.LlmApiKey, cfg.LlmModel);
                var rows = services.Db.ScriptRows.ToList();
                Directory.CreateDirectory(services.DesignedVoicesDir);

                var updated = new List<SpeakerDraft>(current.Count);
                foreach (var item in current)
                {
                    var samples = rows.Where(r => r.Speaker == item.Speaker).Select(r => r.Text).Take(20).ToList();
                    var persona = await personaSvc.GenerateAsync(item.Speaker, samples);
                    var wav = await services.Tts.VoiceDesignAsync(persona.Description, persona.SampleText);
                    var safeName = StoragePaths.SanitizeFileName(item.Speaker.ToLowerInvariant(), "speaker");
                    var refPath = Path.Combine(services.DesignedVoicesDir, $"{safeName}.wav");
                    await File.WriteAllBytesAsync(refPath, wav);
                    cfg.VoiceAssignments[item.Speaker] = refPath;
                    updated.Add(item with { AssignedRefPath = refPath });
                }

                await cfg.SaveAsync();
                setSpeakers(updated);
                setStatus($"Assigned {updated.Count} clone voices.");
            }, "Persona generation failed");
        }

        async Task SaveAsync()
        {
            try
            {
                var firstVoice = speakers.Select(s => s.Voice).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
                if (!string.IsNullOrWhiteSpace(firstVoice))
                    services.Config.Voice = firstVoice.Trim();

                services.Config.Aliases = speakers
                    .Where(s => !string.IsNullOrWhiteSpace(s.AliasOf))
                    .ToDictionary(s => s.Speaker, s => s.AliasOf.Trim());
                await services.Config.SaveAsync();
                setStatus("Saved.");
            }
            catch (Exception ex)
            {
                setStatus($"Save failed: {ex.Message}");
            }
        }

        return ReactorHelpers.PageScroll("Voices",
            HStack(12,
                Button("Generate Personas", () => _ = GeneratePersonasAsync()).MaterialFilled().IsEnabled(!isBusy),
                Button("Save Voices", () => _ = SaveAsync()).MaterialTonal().IsEnabled(!isBusy),
                Button("Refresh Speakers", RefreshSpeakers).MaterialOutlined().IsEnabled(!isBusy),
                isBusy ? ProgressIndeterminate().Width(120) : Empty()
            ),
            Material3.BodySecondary(status),
            VStack(8,
                ForEach(speakers, item =>
                    Material3.Card(HStack(12,
                        Material3.TitleSmall(item.Speaker).Width(150),
                        TextBox(item.Voice, v =>
                            setSpeakers(speakers.Select(s => s.Speaker == item.Speaker ? s with { Voice = v } : s).ToList()),
                            header: "Voice").Width(180),
                        TextBox(item.AliasOf, a =>
                            setSpeakers(speakers.Select(s => s.Speaker == item.Speaker ? s with { AliasOf = a } : s).ToList()),
                            placeholderText: "(none)", header: "Alias of").Width(180),
                        Material3.Label(item.AssignedRefPath).Flex(1)
                    )).Padding(12).WithKey($"spk-{item.Speaker}")
                )
            )
        );
    }
}
