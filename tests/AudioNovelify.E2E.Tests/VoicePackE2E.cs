using AudioNovelify.Core;
using AudioNovelify.Infrastructure;
using AudioNovelify.Infrastructure.VoicePacks;
using Xunit;
using Xunit.Abstractions;

namespace AudioNovelify.E2E.Tests;

/// <summary>
/// Voice pack end-to-end: pack JSON round-trip -> apply to project characters
/// -> cast lint detects a duplicate voice -> lint report exported.
/// Real stores + temp SQLite; no external services.
/// </summary>
public sealed class VoicePackE2E(ITestOutputHelper output)
{
    [Fact]
    public async Task Pack_Apply_Lint_ExportReport()
    {
        var workDir = Path.Combine(Path.GetTempPath(), "AudioNovelifyE2E", "voicepack-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var db = await TempDb.CreateAsync(nameof(VoicePackE2E));
        var projects = new ProjectStore(db.Factory);

        // ---- Pack JSON ----
        var pack = new VoicePack
        {
            Version = VoicePack.CurrentVersion,
            Name = "Harbor Cast",
            Entries =
            [
                new VoicePackEntry
                {
                    Name = "Minh",
                    Voice = "voice-minh-01",
                    EmotionProfilePresets = new Dictionary<string, string>
                    {
                        ["tense"] = "steady, low command voice",
                        ["sad"] = "quiet, restrained",
                    },
                },
                new VoicePackEntry
                {
                    Name = "Lan",
                    Voice = "voice-lan-02",
                    Aliases = ["The Keeper"],
                },
            ],
        };

        var json = pack.ToJson();
        Assert.Contains("Harbor Cast", json);
        var roundTripped = VoicePack.FromJson(json);
        Assert.Equal(pack.Name, roundTripped.Name);
        Assert.Equal(2, roundTripped.Entries.Count);
        roundTripped.Validate();

        // ---- Store + apply to characters ----
        var packStore = new VoicePackStore(workDir);
        packStore.Save(pack, CancellationToken.None);
        var listed = packStore.ListPacks(out var warnings);
        Assert.Empty(warnings);
        Assert.Contains(listed, p => p.Name == "Harbor Cast");

        var project = await projects.CreateProjectAsync("Voice Pack Project");
        await projects.UpsertCharacterAsync(project.Id, "Minh", voice: "placeholder-old", "", "", "", "");
        await projects.UpsertCharacterAsync(project.Id, "Lan", voice: "placeholder-old", "", "", "", "");
        await projects.UpsertCharacterAsync(project.Id, "The Keeper", voice: "", "", "", "", ""); // alias match
        var characters = (await projects.GetCharactersAsync(project.Id)).ToList();

        var imported = packStore.ImportJson(json, CancellationToken.None);
        var result = packStore.Apply(imported, characters, CancellationToken.None);

        // Minh + Lan by name, The Keeper via Lan's pack alias.
        Assert.Equal(3, result.AppliedCount);
        Assert.Empty(result.Skipped);
        Assert.Empty(result.UnmatchedPackNames);
        var minh = characters.Single(c => c.Name == "Minh");
        Assert.Equal("voice-minh-01", minh.Voice);
        var keeper = characters.Single(c => c.Name == "The Keeper");
        Assert.Equal("voice-lan-02", keeper.Voice); // matched via alias
        output.WriteLine($"Applied: {result.Summary}");

        // ---- Lint: duplicate voice detection ----
        // Two distinct characters pointing at the same voice is a cast problem.
        var resolved = new[]
        {
            new ResolvedVoice("Minh", "voice-minh-01", ""),
            new ResolvedVoice("DuplicateOfMinh", "voice-minh-01", ""),
            new ResolvedVoice("Lan", "voice-lan-02", ""),
        };
        var issues = CastLint.DetectSameVoice(resolved);
        var duplicateIssue = Assert.Single(issues);
        Assert.Equal("voice-minh-01", duplicateIssue.Voice);
        Assert.Contains("Minh", duplicateIssue.CharacterNames);
        Assert.Contains("DuplicateOfMinh", duplicateIssue.CharacterNames);

        // ---- Export the lint report ----
        var problems = issues.Select(i => i.Summary).ToList();
        var report = VoicePackVersioning.FormatProblems(problems);
        var reportPath = Path.Combine(workDir, "cast-lint-report.txt");
        await File.WriteAllTextAsync(reportPath, report);
        Assert.True(File.Exists(reportPath));
        var reportText = await File.ReadAllTextAsync(reportPath);
        Assert.Contains("voice-minh-01", reportText);
        Assert.DoesNotContain("No problems found.", reportText);

        // A clean cast formats as no problems.
        var cleanReport = VoicePackVersioning.FormatProblems([]);
        Assert.Contains("No problems found.", cleanReport);

        output.WriteLine("VoicePack E2E complete: pack round-trip, apply, alias match, lint, report.");
    }
}