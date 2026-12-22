using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.Auditions.Tests;

/// <summary>Share report export: content, ordering, winner, validation gate.</summary>
public class AuditionReportTests
{
    private const string GoodSample = "the quick brown fox jumps over the lazy dog near the river bank today";

    private static readonly DateTime Gen = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);

    private static AuditionGrid Grid() => new()
    {
        Name = "narrator casting",
        CharacterName = "narrator",
        SampleText = GoodSample,
        Cells =
        {
            AuditionCell.Create("v-low", "wav/low.wav", 2, "flat"),
            AuditionCell.Create("v-high", "wav/high.wav", 5, "warm, great pacing"),
            AuditionCell.Create("v-unrated", "wav/unrated.wav", null),
        },
    };

    [Fact]
    public void Report_carries_sample_voices_winner_and_average()
    {
        var report = AuditionReport.FromGrid(Grid(), Gen);

        Assert.Equal(AuditionReport.CurrentVersion, report.Version);
        Assert.Equal(Gen, report.GeneratedAtUtc);
        Assert.Equal("narrator casting", report.GridName);
        Assert.Equal("narrator", report.CharacterName);
        Assert.Equal(GoodSample, report.SampleText);
        Assert.Equal(3, report.Voices.Count);
        Assert.Equal("v-high", report.WinnerVoiceId);
        Assert.Equal(5, report.WinnerRating);
        Assert.Equal(3.5, report.AverageRating); // (2+5)/2
    }

    [Fact]
    public void Report_preserves_grid_cell_order_and_notes()
    {
        var report = AuditionReport.FromGrid(Grid(), Gen);

        Assert.Equal(new[] { "v-low", "v-high", "v-unrated" }, report.Voices.Select(v => v.VoiceId));
        Assert.Equal("warm, great pacing", report.Voices[1].Notes);
        Assert.Equal("wav/high.wav", report.Voices[1].TakePath);
        Assert.Null(report.Voices[2].Rating);
    }

    [Fact]
    public void Report_json_is_valid_and_contains_key_fields()
    {
        var json = AuditionReport.FromGrid(Grid(), Gen).ToJson();

        Assert.Contains("\"winnerVoiceId\": \"v-high\"", json);
        Assert.Contains(GoodSample, json);
        Assert.Contains("v-unrated", json);
    }

    [Fact]
    public void Report_rejects_invalid_grid()
    {
        var bad = Grid() with { Cells = new List<AuditionCell>() };
        Assert.Throws<AuditionGridException>(() => AuditionReport.FromGrid(bad, Gen));
    }

    [Fact]
    public void Report_rejects_null_grid()
    {
        Assert.Throws<ArgumentNullException>(() => AuditionReport.FromGrid(null!, Gen));
    }

    [Fact]
    public void All_unrated_grid_report_has_null_winner_rating_and_average()
    {
        var grid = new AuditionGrid
        {
            Name = "g",
            SampleText = GoodSample,
            Cells = { AuditionCell.Create("only", "wav/only.wav", null) },
        };

        var report = AuditionReport.FromGrid(grid, Gen);

        Assert.Equal("only", report.WinnerVoiceId);
        Assert.Null(report.WinnerRating);
        Assert.Null(report.AverageRating);
    }
}