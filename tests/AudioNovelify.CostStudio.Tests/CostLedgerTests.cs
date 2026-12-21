using AudioNovelify.CostStudio;
using Xunit;

namespace AudioNovelify.CostStudio.Tests;

public sealed class CostLedgerTests : IDisposable
{
    private readonly string _dir;
    private readonly string _ledgerPath;

    public CostLedgerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "coststudio-ledger-tests", Guid.NewGuid().ToString("N"));
        _ledgerPath = Path.Combine(_dir, "ledger.jsonl");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* best effort */ }
    }

    private static CostEntry Entry(
        DateTimeOffset ts,
        string category = CostCategories.Tts,
        string provider = "openai",
        string model = "tts-1",
        double cost = 1.0,
        string? projectId = null,
        CostUsage? usage = null) => new()
        {
            Timestamp = ts,
            Category = category,
            Provider = provider,
            Model = model,
            Usage = usage ?? new CostUsage("1k-characters", 10),
            EstimatedCost = cost,
            ProjectId = projectId,
        };

    [Fact]
    public async Task AppendThenRead_RoundTripsAllFields()
    {
        var ledger = new CostLedger(_ledgerPath);
        var ts = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        await ledger.AppendAsync(Entry(ts, cost: 2.5, projectId: "proj-1",
            usage: new CostUsage("characters", 4200)));

        var read = await ledger.ReadAllAsync();
        var e = Assert.Single(read.Entries);
        Assert.Empty(read.MalformedLines);
        Assert.Equal(ts, e.Timestamp);
        Assert.Equal(CostCategories.Tts, e.Category);
        Assert.Equal("openai", e.Provider);
        Assert.Equal("tts-1", e.Model);
        Assert.Equal("characters", e.Usage.Unit);
        Assert.Equal(4200, e.Usage.Units);
        Assert.Equal(2.5, e.EstimatedCost);
        Assert.Equal("proj-1", e.ProjectId);
    }

    [Fact]
    public async Task Append_IsAppendOnly_OneLinePerEntry()
    {
        var ledger = new CostLedger(_ledgerPath);
        await ledger.AppendAsync(Entry(DateTimeOffset.UtcNow, cost: 1));
        await ledger.AppendAsync(Entry(DateTimeOffset.UtcNow, cost: 2));
        await ledger.AppendAsync(Entry(DateTimeOffset.UtcNow, cost: 3));

        var lines = await File.ReadAllLinesAsync(_ledgerPath);
        Assert.Equal(3, lines.Count(l => !string.IsNullOrWhiteSpace(l)));
        var read = await ledger.ReadAllAsync();
        Assert.Equal(3, read.Entries.Count);
        Assert.Equal(new double[] { 1, 2, 3 }, read.Entries.Select(e => e.EstimatedCost)); // order preserved
    }

    [Fact]
    public async Task ReadAll_MissingFile_ReturnsEmpty()
    {
        var ledger = new CostLedger(Path.Combine(_dir, "does", "not", "exist", "l.jsonl"));
        var read = await ledger.ReadAllAsync();
        Assert.Empty(read.Entries);
        Assert.Empty(read.MalformedLines);
    }

    [Fact]
    public async Task ReadAll_MalformedLine_IsReportedNotFatal()
    {
        Directory.CreateDirectory(_dir);
        await File.AppendAllTextAsync(_ledgerPath, Entry(DateTimeOffset.UtcNow).EstimatedCost.ToString() + "\n");
        await new CostLedger(_ledgerPath).AppendAsync(Entry(DateTimeOffset.UtcNow, cost: 5));

        var read = await new CostLedger(_ledgerPath).ReadAllAsync();
        Assert.Single(read.Entries);
        Assert.Single(read.MalformedLines);
        Assert.Equal(1, read.MalformedLines[0]);
    }

    [Fact]
    public void AggregateForRun_SumsWithinWindow()
    {
        var runStart = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var runEnd = runStart.AddDays(1);
        var entries = new[]
        {
            Entry(runStart.AddHours(1), cost: 1.5),
            Entry(runStart.AddHours(2), cost: 2.0),
            Entry(runEnd.AddHours(1), cost: 100), // outside the run
            Entry(runStart.AddHours(-1), cost: 100), // before the run
        };

        var totals = CostLedger.AggregateForRun(entries, runStart, runEnd);
        Assert.Equal(2, totals.EntryCount);
        Assert.Equal(3.5, totals.TotalCost, 6);
    }

    [Fact]
    public void AggregateForMonth_OnlyCurrentMonth()
    {
        var december = new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
        var entries = new[]
        {
            Entry(december, cost: 3),
            Entry(new DateTimeOffset(2026, 11, 30, 23, 59, 59, TimeSpan.Zero), cost: 7),
            Entry(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), cost: 11),
        };

        var totals = CostLedger.AggregateForMonth(entries, december);
        Assert.Equal(1, totals.EntryCount);
        Assert.Equal(3, totals.TotalCost, 6);
    }

    [Fact]
    public void Aggregate_BreaksDownByCategoryProviderAndUnit()
    {
        var entries = new[]
        {
            Entry(DateTimeOffset.UtcNow, category: CostCategories.Tts, provider: "openai",
                cost: 1, usage: new CostUsage("characters", 1000)),
            Entry(DateTimeOffset.UtcNow, category: CostCategories.Tts, provider: "elevenlabs",
                cost: 2, usage: new CostUsage("characters", 500)),
            Entry(DateTimeOffset.UtcNow, category: CostCategories.Image, provider: "google",
                cost: 4, usage: new CostUsage("images", 2)),
        };

        var totals = CostLedger.Aggregate(entries);
        Assert.Equal(3, totals.EntryCount);
        Assert.Equal(7, totals.TotalCost, 6);
        Assert.Equal(3, totals.ByCategory[CostCategories.Tts], 6);
        Assert.Equal(4, totals.ByCategory[CostCategories.Image], 6);
        Assert.Equal(2, totals.ByProvider["elevenlabs"], 6);
        Assert.Equal(1500, totals.ByUnit["characters"], 6);
        Assert.Equal(2, totals.ByUnit["images"], 6);
    }

    [Fact]
    public void AggregateForProject_FiltersByProjectId()
    {
        var entries = new[]
        {
            Entry(DateTimeOffset.UtcNow, cost: 1, projectId: "a"),
            Entry(DateTimeOffset.UtcNow, cost: 2, projectId: "b"),
            Entry(DateTimeOffset.UtcNow, cost: 4, projectId: null),
        };

        var totals = CostLedger.AggregateForProject(entries, "a");
        Assert.Equal(1, totals.EntryCount);
        Assert.Equal(1, totals.TotalCost, 6);
    }

    // ---- Spend cap boundary cases ----

    [Fact]
    public async Task WouldExceed_FitsWithinCap_Allow()
    {
        var ledger = new CostLedger(_ledgerPath);
        await ledger.AppendAsync(Entry(DateTimeOffset.UtcNow, cost: 40));

        var result = await ledger.WouldExceedAsync(100, 50);
        Assert.Equal(CapDecision.Allow, result.Decision);
        Assert.Equal(40, result.MonthToDateSpend, 6);
        Assert.Equal(90, result.ProjectedTotal, 6);
    }

    [Fact]
    public async Task WouldExceed_ExactlyAtCap_Allow()
    {
        var ledger = new CostLedger(_ledgerPath);
        await ledger.AppendAsync(Entry(DateTimeOffset.UtcNow, cost: 50));

        var result = await ledger.WouldExceedAsync(100, 50); // 50 + 50 == cap exactly
        Assert.Equal(CapDecision.Allow, result.Decision);
        Assert.Equal(100, result.ProjectedTotal, 6);
    }

    [Fact]
    public async Task WouldExceed_OneCentOverCap_Warn()
    {
        var ledger = new CostLedger(_ledgerPath);
        await ledger.AppendAsync(Entry(DateTimeOffset.UtcNow, cost: 50));

        var result = await ledger.WouldExceedAsync(100, 50.01);
        Assert.Equal(CapDecision.Warn, result.Decision);
        Assert.True(result.ProjectedTotal > result.MonthlyCap);
    }

    [Fact]
    public async Task WouldExceed_SpendAloneBiggerThanCap_Deny()
    {
        var ledger = new CostLedger(_ledgerPath);
        await ledger.AppendAsync(Entry(DateTimeOffset.UtcNow, cost: 10));

        var result = await ledger.WouldExceedAsync(100, 150);
        Assert.Equal(CapDecision.Deny, result.Decision);
    }

    [Fact]
    public async Task WouldExceed_EmptyMonthFromZero_Allow()
    {
        var ledger = new CostLedger(_ledgerPath);
        var result = await ledger.WouldExceedAsync(25, 25);
        Assert.Equal(CapDecision.Allow, result.Decision);
        Assert.Equal(0, result.MonthToDateSpend, 6);
    }

    [Fact]
    public async Task WouldExceed_OnlyCountsCapMonth()
    {
        var ledger = new CostLedger(_ledgerPath);
        // Spend from last month must not count toward this month's cap.
        await ledger.AppendAsync(Entry(new DateTimeOffset(2026, 11, 15, 0, 0, 0, TimeSpan.Zero), cost: 90));
        await ledger.AppendAsync(Entry(new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero), cost: 20));

        var result = await ledger.WouldExceedAsync(100, 30,
            month: new DateTimeOffset(2026, 12, 21, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(20, result.MonthToDateSpend, 6); // only December
        Assert.Equal(CapDecision.Allow, result.Decision); // 20 + 30 = 50 <= 100
    }

    [Fact]
    public async Task WouldExceed_ZeroCapAnySpend_Deny()
    {
        var ledger = new CostLedger(_ledgerPath);
        var result = await ledger.WouldExceedAsync(0, 0.01);
        Assert.Equal(CapDecision.Deny, result.Decision);
    }

    [Fact]
    public async Task WouldExceed_NegativeInputs_Throw()
    {
        var ledger = new CostLedger(_ledgerPath);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ledger.WouldExceedAsync(-1, 5));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => ledger.WouldExceedAsync(100, -5));
    }

    [Fact]
    public void Constructor_RejectsEmptyPath()
    {
        Assert.Throws<ArgumentException>(() => new CostLedger(""));
    }
}

public class ProviderPriceTableTests
{
    [Fact]
    public void DefaultTable_EstimatesKnownModels()
    {
        var table = ProviderPriceTable.Default;
        // Units are raw characters (or tokens): the "1k-" prefix on the price unit means the
        // table divides by 1000 internally.
        var cost = table.Estimate("openai", "tts-1", new CostUsage("1k-characters", 10));
        Assert.NotNull(cost);
        Assert.Equal(0.00015, cost.Value, 6); // 10 / 1000 * 0.015
    }

    [Fact]
    public void Estimate_UnknownModel_ReturnsNull()
    {
        Assert.Null(ProviderPriceTable.Default.Estimate("nope", "nothing", new CostUsage("tokens", 100)));
    }

    [Fact]
    public void Estimate_PerImageAndPerRequestUnits()
    {
        var imageCost = ProviderPriceTable.Default.Estimate("google", "gemini-3.1-flash-image", new CostUsage("image", 3));
        Assert.Equal(0.12, imageCost!.Value, 6);

        var local = ProviderPriceTable.Default.Estimate("local", "kokoro", new CostUsage("request", 5));
        Assert.Equal(0.0, local!.Value, 6); // wildcard local price
    }

    [Fact]
    public void Estimate_NegativeUnits_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ProviderPriceTable.Default.Estimate("openai", "tts-1", new CostUsage("1k-characters", -1)));
    }

    [Fact]
    public void Lookup_IsCaseInsensitive()
    {
        Assert.NotNull(ProviderPriceTable.Default.Find("OpenAI", "TTS-1"));
        Assert.NotNull(ProviderPriceTable.Default.Find("openai", "tts-1"));
    }

    [Fact]
    public void WithOverride_ReturnsNewTable_LeavesOriginalAlone()
    {
        var original = ProviderPriceTable.Default;
        var overridden = original.WithOverride("openai", "tts-1", new ProviderPrice("1k-characters", 0.5));

        Assert.NotNull(overridden.Find("openai", "tts-1"));
        Assert.Equal(0.5 * 10 / 1000, overridden.Estimate("openai", "tts-1", new CostUsage("1k-characters", 10))!.Value, 6);

        // Original untouched.
        Assert.Equal(0.015, original.Find("openai", "tts-1")!.CostPerUnit, 6);
        Assert.False(original.IsOverridden("openai", "tts-1"));
        Assert.True(overridden.IsOverridden("openai", "tts-1"));
    }

    [Fact]
    public void WithOverride_NegativePrice_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ProviderPriceTable.Default.WithOverride("openai", "tts-1", new ProviderPrice("1k-characters", -1)));
    }

    [Fact]
    public void AllBuiltInPrices_AreMarkedEstimates()
    {
        // The table exists so the pipeline has *a* signal, not because these are quotes.
        var table = ProviderPriceTable.Default;
        foreach (var (provider, model) in new[]
                 {
                     ("openai", "gpt-5-mini"), ("openai", "gpt-5"), ("google", "gemini-3-flash"),
                     ("openai", "tts-1"), ("elevenlabs", "flash"), ("google", "gemini-3.1-flash-image"),
                 })
        {
            var price = table.Find(provider, model);
            Assert.NotNull(price);
            Assert.True(price!.IsEstimate);
        }
    }
}