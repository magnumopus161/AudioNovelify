using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.Auditions.Tests;

/// <summary>Grid validation: sample-text bounds, voice requirements, rating bounds, JSON round-trip.</summary>
public class AuditionGridValidationTests
{
    private const string GoodSample = "the quick brown fox jumps over the lazy dog near the river bank today"; // 14 words

    private static AuditionGrid ValidGrid() => new()
    {
        Name = "grid",
        SampleText = GoodSample,
        Cells = { AuditionCell.Create("voice-a", "wav/a.wav", 4) },
    };

    [Fact]
    public void Valid_grid_passes()
    {
        var ex = Record.Exception(() => ValidGrid().Validate());
        Assert.Null(ex);
    }

    [Fact]
    public void Missing_name_fails()
    {
        var grid = ValidGrid() with { Name = "  " };
        var ex = Assert.Throws<AuditionGridException>(() => grid.Validate());
        Assert.Contains("name", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]                       // empty
    [InlineData("too short sample text")]  // 4 words
    [InlineData("one two three four five six seven eight nine ten eleven twelve " +
                 "thirteen fourteen fifteen sixteen seventeen eighteen nineteen twenty " +
                 "twenty-one twenty-two")]  // 22 words
    public void Sample_text_outside_word_bounds_fails(string sample)
    {
        var grid = ValidGrid() with { SampleText = sample };
        var ex = Assert.Throws<AuditionGridException>(() => grid.Validate());
        Assert.Contains("sample", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Sample_text_over_char_cap_fails()
    {
        var longText = new string('x', AuditionGrid.MaxSampleTextLength + 1);
        var grid = ValidGrid() with { SampleText = longText };
        var ex = Assert.Throws<AuditionGridException>(() => grid.Validate());
        Assert.Contains("chars", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Sample_text_at_bounds_passes()
    {
        var ten = string.Join(' ', Enumerable.Range(1, 10).Select(i => $"w{i}"));
        var twenty = string.Join(' ', Enumerable.Range(1, 20).Select(i => $"w{i}"));
        Record.Exception(() => (ValidGrid() with { SampleText = ten }).Validate());
        Record.Exception(() => (ValidGrid() with { SampleText = twenty }).Validate());
    }

    [Fact]
    public void Zero_voices_fails()
    {
        var grid = new AuditionGrid { Name = "g", SampleText = GoodSample };
        var ex = Assert.Throws<AuditionGridException>(() => grid.Validate());
        Assert.Contains("at least one", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Missing_voice_id_fails()
    {
        var grid = ValidGrid() with { Cells = new List<AuditionCell> { AuditionCell.Create("", "", 3) } };
        var ex = Assert.Throws<AuditionGridException>(() => grid.Validate());
        Assert.Contains("voice id", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Duplicate_voice_id_case_insensitive_fails()
    {
        var grid = ValidGrid() with
        {
            Cells = new List<AuditionCell>
            {
                AuditionCell.Create("Voice-A"),
                AuditionCell.Create("voice-a"),
            },
        };
        var ex = Assert.Throws<AuditionGridException>(() => grid.Validate());
        Assert.Contains("Duplicate voice id", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(6)]
    public void Rating_out_of_range_fails(int rating)
    {
        var grid = ValidGrid() with { Cells = new List<AuditionCell> { AuditionCell.Create("v", "", rating) } };
        var ex = Assert.Throws<AuditionGridException>(() => grid.Validate());
        Assert.Contains("rating", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void Rating_at_bounds_passes(int rating)
    {
        var grid = ValidGrid() with { Cells = new List<AuditionCell> { AuditionCell.Create("v", "", rating) } };
        Record.Exception(() => grid.Validate());
    }

    [Fact]
    public void Null_rating_passes()
    {
        var grid = ValidGrid() with { Cells = new List<AuditionCell> { AuditionCell.Create("v", "", null) } };
        Record.Exception(() => grid.Validate());
    }

    [Fact]
    public void Version_zero_fails_and_future_version_fails()
    {
        Assert.Throws<AuditionGridException>(() =>
            (ValidGrid() with { Version = 0 }).Validate());
        Assert.Throws<AuditionGridException>(() =>
            (ValidGrid() with { Version = AuditionGrid.CurrentVersion + 1 }).Validate());
    }

    [Fact]
    public void Json_round_trip_preserves_grid()
    {
        var grid = ValidGrid() with
        {
            CharacterName = "narrator",
            Cells = new List<AuditionCell>
            {
                AuditionCell.Create("v1", "wav/v1.wav", 5, "best fit", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
                AuditionCell.Create("v2", "wav/v2.wav", null, "", new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc)),
            },
        };

        var back = AuditionGrid.FromJson(grid.ToJson());

        Assert.Equal(grid.Version, back.Version);
        Assert.Equal(grid.Name, back.Name);
        Assert.Equal(grid.CharacterName, back.CharacterName);
        Assert.Equal(grid.SampleText, back.SampleText);
        Assert.Equal(2, back.Cells.Count);
        Assert.Equal("v1", back.Cells[0].VoiceId);
        Assert.Equal(5, back.Cells[0].Rating);
        Assert.Equal("best fit", back.Cells[0].Notes);
        Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), back.Cells[0].SavedAtUtc);
        Assert.Null(back.Cells[1].Rating);
    }

    [Fact]
    public void FromJson_rejects_empty_and_malformed_and_invalid()
    {
        Assert.Throws<AuditionGridException>(() => AuditionGrid.FromJson(""));
        Assert.Throws<AuditionGridException>(() => AuditionGrid.FromJson("{ not json"));
        Assert.Throws<AuditionGridException>(() => AuditionGrid.FromJson("{}")); // missing required fields
    }

    [Fact]
    public void FromJson_rejects_unknown_properties()
    {
        // Append a genuinely unknown member after the last known one (a bare
        // "smuggledField" key would parse as a property name, not a value).
        var json = ValidGrid().ToJson();
        var close = json.LastIndexOf('}');
        var smuggled = json[..close].TrimEnd() + ",\r\n  \"smuggledField\": 1\r\n}";
        Assert.Throws<AuditionGridException>(() => AuditionGrid.FromJson(smuggled));
    }
}