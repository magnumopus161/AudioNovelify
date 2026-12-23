using AudioNovelify.Core;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using Microsoft.UI.Xaml;
using static Microsoft.UI.Reactor.Factories;

namespace AudioNovelify.Uno.Components;

/// <summary>Editor for the project (and series) pronunciation dictionary applied to TTS text.</summary>
public sealed class PronunciationPanel : Component
{
    public override Element Render()
    {
        var services = UseContext(AppContexts.Services);
        var projectCtx = UseContext(AppContexts.Project);
        var (surface, setSurface) = UseState("");
        var (phonetic, setPhonetic) = UseState("");
        var (seriesScope, setSeriesScope) = UseState(false);
        var (status, setStatus) = UseState("");
        var (_, setRevision) = UseState(0);
        var revision = UseRef(0);

        if (projectCtx.ActiveProject is not { } project)
            return Empty();

        var store = services.Pronunciations;
        var useSeries = seriesScope && project.SeriesId is not null;

        void Save(IEnumerable<PronunciationEntry> entries, string message)
        {
            try
            {
                var next = new PronunciationDictionary(entries);
                if (useSeries)
                    store.SaveSeries(project.SeriesId!.Value, next);
                else
                    store.SaveProject(project.Id, next);
                setStatus(message);
                setRevision(++revision.Current);
            }
            catch (Exception ex)
            {
                setStatus($"Could not save: {ex.Message}");
            }
        }

        PronunciationDictionary current;
        try
        {
            current = useSeries
                ? store.LoadSeries(project.SeriesId!.Value)
                : store.LoadProject(project.Id);
        }
        catch (Exception ex)
        {
            return StudioUI.Panel(VStack(8,
                StudioUI.SectionTitle("Pronunciation"),
                StudioUI.MutedText($"The dictionary file could not be read, so it was left untouched: {ex.Message}")));
        }

        void AddEntry()
        {
            var word = surface.Trim();
            var spoken = phonetic.Trim();
            if (word.Length == 0 || spoken.Length == 0)
            {
                setStatus("Enter both the written word and how to say it.");
                return;
            }

            // Re-adding a word replaces its entry.
            var entries = current.Entries
                .Where(e => !e.Surface.Equals(word, StringComparison.OrdinalIgnoreCase))
                .Append(new PronunciationEntry(word, spoken));
            Save(entries, $"Saved '{word}'. Re-render finished chunks to hear the change.");
            setSurface("");
            setPhonetic("");
        }

        var rows = current.Entries.Select(entry => (Element)StudioUI.ListRow(StudioUI.Columns(12,
                (GridSize.Star(1), StudioUI.CardTitle(entry.Surface).VAlign(VerticalAlignment.Center)),
                (GridSize.Star(1), StudioUI.BodyText(entry.Phonetic).VAlign(VerticalAlignment.Center)),
                (GridSize.Auto, Button("Remove", () => Save(
                        current.Entries.Where(e => e != entry),
                        $"Removed '{entry.Surface}'."))
                    .DangerButton())))
            .WithKey($"pron-{entry.Language}-{entry.Surface}"))
            .ToArray();

        return StudioUI.Panel(VStack(12,
            StudioUI.SectionTitle("Pronunciation"),
            StudioUI.MutedText("Words are swapped for their spoken spelling only in the text sent to TTS. The script and subtitles keep the original."),
            project.SeriesId is null
                ? Empty()
                : ComboBox(["This project", "Whole series (project entries override)"], useSeries ? 1 : 0,
                    idx => setSeriesScope(idx == 1)).StudioInput(),
            StudioUI.Columns(12,
                (GridSize.Star(1), TextBox(surface, setSurface, placeholderText: "e.g. Siobhan", header: "Written").StudioInput()),
                (GridSize.Star(1), TextBox(phonetic, setPhonetic, placeholderText: "e.g. shiv-AWN", header: "Say it as").StudioInput()),
                (GridSize.Auto, Button("Add word", AddEntry).PrimaryButton().VAlign(VerticalAlignment.Bottom))),
            string.IsNullOrEmpty(status) ? Empty() : StudioUI.MutedText(status),
            rows.Length == 0 ? StudioUI.MutedText("No words yet.") : VStack(8, rows)));
    }
}
