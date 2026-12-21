using System.Globalization;
using System.Xml.Linq;
using AudioNovelify.Distribution;
using Xunit;

namespace AudioNovelify.Distribution.Tests;

public class RssFeedGeneratorTests
{
    private static EpisodeMetadata Ep(
        int n,
        string title = "Episode",
        string enclosure = "https://example.com/feed/ep01.mp3",
        long length = 12345,
        DateTimeOffset? published = null) => new()
    {
        Series = "Cafe Between Worlds",
        EpisodeNumber = n,
        Title = title,
        Description = "A description.",
        PublishedUtc = published ?? new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero),
        EnclosureUrl = enclosure,
        EnclosureLengthBytes = length,
        Duration = TimeSpan.FromMinutes(32) + TimeSpan.FromSeconds(5),
    };

    [Fact]
    public void BuildFeed_ProducesWellFormedXml()
    {
        var xml = RssFeedGenerator.BuildFeed("Cafe Between Worlds", "A cozy series.", "https://example.com/feed", [Ep(1)]);
        var doc = XDocument.Parse(xml); // throws if not well-formed
        Assert.Equal("rss", doc.Root!.Name.LocalName);
        Assert.Equal("2.0", doc.Root.Attribute("version")!.Value);
        Assert.Single(doc.Descendants("item"));
    }

    [Fact]
    public void BuildFeed_EscapesAmpersandsQuotesAndAnglesInTitlesAndDescriptions()
    {
        var ep = Ep(1, title: "Chapter & \"Quote\" <tag> 'apostrophe'");
        var xml = RssFeedGenerator.BuildFeed(
            "Show & Co", "Tom & Jerry's <adventure>", "https://example.com/feed?a=1&b=2", [ep]);

        // Well-formed (a broken escape would fail the parse).
        var doc = XDocument.Parse(xml);
        var title = doc.Descendants("title").First(t =>
            t.Parent!.Name.LocalName == "item").Value;
        Assert.Equal("Chapter & \"Quote\" <tag> 'apostrophe'", title);

        var description = doc.Descendants("description").First(d =>
            d.Parent!.Name.LocalName == "item").Value;
        Assert.Equal("A description.", description);

        // Channel title/description escaped too.
        Assert.Contains("Show &amp; Co", xml, StringComparison.Ordinal);
        Assert.Contains("Tom &amp; Jerry&#39;s &lt;adventure&gt;", xml.Replace("&apos;", "&#39;"), StringComparison.Ordinal)
            ;
        Assert.DoesNotContain("& ", xml.Replace("&amp;", "").Replace("&#39;", ""), StringComparison.Ordinal)
            ; // no raw ampersands outside escapes
    }

    [Fact]
    public void BuildFeed_EscapesGuidAndEnclosureUrl()
    {
        var ep = Ep(1, enclosure: "https://example.com/feed/ep01.mp3?token=a&b=1");
        var xml = RssFeedGenerator.BuildFeed("S", "D", "https://example.com/feed", [ep]);
        var doc = XDocument.Parse(xml);
        var enclosure = doc.Descendants("enclosure").Single();
        Assert.Equal("https://example.com/feed/ep01.mp3?token=a&b=1", enclosure.Attribute("url")!.Value);
    }

    [Fact]
    public void BuildFeed_EnclosureCarriesExactLengthAndAudioType()
    {
        var xml = RssFeedGenerator.BuildFeed("S", "D", "https://example.com/feed", [Ep(1, length: 9_876_543)]);
        var doc = XDocument.Parse(xml);
        var enclosure = doc.Descendants("enclosure").Single();
        Assert.Equal("9876543", enclosure.Attribute("length")!.Value);
        Assert.Equal("audio/mpeg", enclosure.Attribute("type")!.Value);
    }

    [Fact]
    public void BuildFeed_OmitsEnclosureWhenNoUrlOrLength()
    {
        var ep = Ep(1) with { EnclosureUrl = null, EnclosureLengthBytes = 0 };
        var xml = RssFeedGenerator.BuildFeed("S", "D", "https://example.com/feed", [ep]);
        Assert.DoesNotContain("<enclosure", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildFeed_OrdersEpisodesNewestFirstByEpisodeNumber()
    {
        var eps = new[] { Ep(2, "Two"), Ep(1, "One"), Ep(5, "Five"), Ep(3, "Three") };
        var xml = RssFeedGenerator.BuildFeed("S", "D", "https://example.com/feed", eps);
        var doc = XDocument.Parse(xml);
        var titles = doc.Descendants("item")
            .Select(i => i.Element("title")!.Value)
            .ToList();
        Assert.Equal(["Five", "Three", "Two", "One"], titles);
    }

    [Fact]
    public void BuildFeed_EachItemHasGuidAndPubDate()
    {
        var ep1 = Ep(1, published: new DateTimeOffset(2026, 1, 5, 9, 30, 0, TimeSpan.Zero));
        var xml = RssFeedGenerator.BuildFeed("S", "D", "https://example.com/feed", [ep1]);
        var doc = XDocument.Parse(xml);
        var item = doc.Descendants("item").Single();
        var guid = item.Element("guid")!;
        Assert.Equal(ep1.Guid, guid.Value);
        Assert.Equal("false", guid.Attribute("isPermaLink")!.Value);
        Assert.Equal("Mon, 05 Jan 2026 09:30:00 GMT", item.Element("pubDate")!.Value);
    }

    [Fact]
    public void FormatRfc822_IsGmtAndRfcCompliant()
    {
        var offset = new DateTimeOffset(2026, 12, 21, 14, 0, 0, TimeSpan.FromHours(3));
        Assert.Equal("Mon, 21 Dec 2026 11:00:00 GMT", RssFeedGenerator.FormatRfc822(offset));
    }

    [Theory]
    [InlineData(0, "00:00")]
    [InlineData(65, "01:05")]
    [InlineData(3600, "1:00:00")]
    [InlineData(3661, "1:01:01")]
    [InlineData(599, "09:59")]
    public void FormatItunesDuration_MatchesITunesFormat(int totalSeconds, string expected)
    {
        Assert.Equal(expected, RssFeedGenerator.FormatItunesDuration(TimeSpan.FromSeconds(totalSeconds)));
    }

    [Fact]
    public void FormatItunesDuration_RejectsNegative()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => RssFeedGenerator.FormatItunesDuration(TimeSpan.FromSeconds(-1)));
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("a&b", "a&amp;b")]
    [InlineData("<x>", "&lt;x&gt;")]
    [InlineData("\"q\"", "&quot;q&quot;")]
    [InlineData("it's", "it&apos;s")]
    public void Escape_HandlesAllFiveEntities(string? input, string expected)
    {
        Assert.Equal(expected, RssFeedGenerator.Escape(input));
    }

    [Fact]
    public void BuildFeed_EmptyEpisodeList_StillProducesValidChannel()
    {
        var xml = RssFeedGenerator.BuildFeed("S", "D", "https://example.com/feed", []);
        var doc = XDocument.Parse(xml);
        Assert.Empty(doc.Descendants("item"));
        Assert.NotNull(doc.Root!.Element("channel")!.Element("title"));
    }

    [Fact]
    public void BuildFeed_RequiresSeriesTitleAndFeedUrl()
    {
        Assert.ThrowsAny<ArgumentException>(() =>
            RssFeedGenerator.BuildFeed("", "D", "https://x", []));
        Assert.ThrowsAny<ArgumentException>(() =>
            RssFeedGenerator.BuildFeed("S", "D", " ", []));
    }

    [Fact]
    public void BuildFeed_GuidFallsBackToUrnWhenNoEnclosure()
    {
        var ep = Ep(7) with { EnclosureUrl = null };
        var xml = RssFeedGenerator.BuildFeed("S", "D", "https://example.com/feed", [ep]);
        var doc = XDocument.Parse(xml);
        var guid = doc.Descendants("guid").Single();
        Assert.Equal("urn:audionovelify:episode:Cafe Between Worlds:7", guid.Value);
    }

    [Fact]
    public void BuildFeed_UsesGuidOverrideWhenPresent()
    {
        var ep = Ep(7) with { GuidOverride = "urn:uuid:stable-1" };
        var xml = RssFeedGenerator.BuildFeed("S", "D", "https://example.com/feed", [ep]);
        var doc = XDocument.Parse(xml);
        Assert.Equal("urn:uuid:stable-1", doc.Descendants("guid").Single().Value);
    }

    [Fact]
    public void BuildFeed_DurationTagUsesItunesFormat()
    {
        var ep = Ep(1) with { Duration = TimeSpan.FromMinutes(32) + TimeSpan.FromSeconds(5) };
        var xml = RssFeedGenerator.BuildFeed("S", "D", "https://example.com/feed", [ep]);
        var doc = XDocument.Parse(xml);
        Assert.Equal("32:05", doc.Descendants("{http://www.itunes.com/dtds/podcast-1.0.dtd}duration").Single().Value);
    }
}