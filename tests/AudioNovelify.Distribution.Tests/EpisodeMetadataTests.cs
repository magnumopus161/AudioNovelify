using AudioNovelify.Distribution;
using Xunit;

namespace AudioNovelify.Distribution.Tests;

public class EpisodeMetadataTests
{
    private static EpisodeMetadata Sample(int number = 3) => new()
    {
        Series = "Cafe Between Worlds",
        EpisodeNumber = number,
        Title = "The Door That Wasn't There",
        Description = "Mara finds a door where no door should be.",
        ShowNotes = "In this episode: a door, a cat, and consequences.",
        PublishedUtc = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero),
        EnclosureUrl = "https://example.com/feed/ep03.mp3",
        EnclosureLengthBytes = 4242,
        Duration = TimeSpan.FromMinutes(20),
    };

    [Fact]
    public void Guid_DefaultsToEnclosureUrl()
    {
        Assert.Equal("https://example.com/feed/ep03.mp3", Sample().Guid);
    }

    [Fact]
    public void Guid_FallsBackToUrnWithoutEnclosure()
    {
        var ep = Sample() with { EnclosureUrl = null };
        Assert.Equal("urn:audionovelify:episode:Cafe Between Worlds:3", ep.Guid);
    }

    [Fact]
    public void Guid_PrefersOverride()
    {
        var ep = Sample() with { GuidOverride = "urn:uuid:abc" };
        Assert.Equal("urn:uuid:abc", ep.Guid);
    }

    [Fact]
    public void RenderShowNotes_ContainsHeaderSeriesEpisodeAndNotes()
    {
        var notes = Sample().RenderShowNotes();
        Assert.Contains("# The Door That Wasn't There", notes, StringComparison.Ordinal);
        Assert.Contains("**Cafe Between Worlds** — Episode 3", notes, StringComparison.Ordinal);
        Assert.Contains("In this episode: a door, a cat, and consequences.", notes, StringComparison.Ordinal);
        Assert.Contains("Runtime: 20:00", notes, StringComparison.Ordinal);
        Assert.Contains("AI-generated voice performance", notes, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderShowNotes_FallsBackToDescriptionWhenNoShowNotes()
    {
        var ep = Sample() with { ShowNotes = null };
        var notes = ep.RenderShowNotes();
        Assert.Contains("Mara finds a door where no door should be.", notes, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderShowNotes_OmitsRuntimeWhenDurationUnknown()
    {
        var ep = Sample() with { Duration = null };
        Assert.DoesNotContain("Runtime:", ep.RenderShowNotes(), StringComparison.Ordinal);
    }

    [Fact]
    public void RenderShowNotes_RejectsZeroEpisodeNumber()
    {
        var ep = Sample(0);
        Assert.Throws<ArgumentException>(() => ep.RenderShowNotes());
    }

    [Fact]
    public async Task NullShowNotesGenerator_ReturnsNull()
    {
        var generator = new NullShowNotesGenerator();
        Assert.Null(await generator.GenerateAsync(Sample()));
    }

    [Fact]
    public async Task FakeShowNotesGenerator_CanOverrideTemplate()
    {
        IShowNotesGenerator generator = new FixedShowNotesGenerator("LLM-written notes.");
        var notes = await generator.GenerateAsync(Sample());
        Assert.Equal("LLM-written notes.", notes);
    }

    private sealed class FixedShowNotesGenerator(string notes) : IShowNotesGenerator
    {
        public Task<string?> GenerateAsync(EpisodeMetadata episode, CancellationToken ct = default)
            => Task.FromResult<string?>(notes);
    }
}