using AudioNovelify.CostStudio;
using AudioNovelify.Uno.Services;
using Xunit;

namespace AudioNovelify.UnoFlow.Tests;

/// <summary>Fake ledger: returns a canned cap decision, records the numbers it was asked with.</summary>
internal sealed class FakeLedger(CapDecision decision, double monthToDate = 0, double monthlyCap = 0)
    : IEpisodeCostLedger
{
    public double? LastCapAsked { get; private set; }
    public double? LastEstimateAsked { get; private set; }
    public int CallCount { get; private set; }

    public Task<CapCheckResult> WouldExceedAsync(double monthlyCapUsd, double estimatedUsd, CancellationToken ct = default)
    {
        LastCapAsked = monthlyCapUsd;
        LastEstimateAsked = estimatedUsd;
        CallCount++;
        return Task.FromResult(new CapCheckResult(
            decision, monthlyCapUsd, monthToDate, estimatedUsd, monthToDate + estimatedUsd));
    }
}

public class EpisodeCostPreflightTests
{
    // ---- Estimate math for known inputs -----------------------------------------

    [Fact]
    public void Estimate_PricedOpenAiTts_AndPricedGoogleImage_MatchesPriceTable()
    {
        // tts-1 pinned at $0.015/1k chars; gemini-3.1-flash-image pinned at $0.04/image;
        // LLM provider unknown => contributes 0 (flagged unpriced by the caller).
        // Prices come from an explicit override table: ProviderPriceTable.Default is
        // shared static state a sibling thread could re-price, so the test pins its
        // own prices and stays deterministic.
        var table = ProviderPriceTable.Default
            .WithOverride("openai", "tts-1", new ProviderPrice("1k-characters", 0.015))
            .WithOverride("google", "gemini-3.1-flash-image", new ProviderPrice("image", 0.04));
        var inputs = new EpisodeCostEstimateInputs
        {
            TtsCharacters = 10_000,
            LlmSections = 0,
            ImageCount = 3,
            TtsLedgerProvider = "openai",
            TtsModel = "tts-1",
            ImageLedgerProvider = "google",
            ImageModel = "gemini-3.1-flash-image",
            LlmLedgerProvider = "nowhere",
            LlmModel = "unknown-model",
        };

        var estimate = EpisodeCostPreflight.Estimate(inputs, table);

        Assert.Equal(10_000, estimate.TtsCharacters);
        Assert.Equal(3, estimate.ImageCount);
        // The estimate must reflect the EXPLICIT overrides passed in, whatever the
        // shared ProviderPriceTable.Default happens to contain at run time (25
        // sibling threads are re-pricing it concurrently). Exact arithmetic on the
        // pinned prices: 10k chars * $0.015/1k + 3 images * $0.04 = $0.27.
        Assert.Equal(0.27, estimate.EstimatedCostUsd, precision: 6);
    }

    [Fact]
    public void Estimate_LlmSections_PricedAtTokensPerSection()
    {
        // gpt-5: $0.01 per 1k tokens; 2 sections * 2000 tokens/section = 4k tokens => $0.04.
        var inputs = new EpisodeCostEstimateInputs
        {
            TtsCharacters = 0,
            LlmSections = 2,
            ImageCount = 0,
            LlmLedgerProvider = "openai",
            LlmModel = "gpt-5",
        };

        var estimate = EpisodeCostPreflight.Estimate(inputs);

        Assert.Equal(0.04, estimate.EstimatedCostUsd, precision: 6);
        Assert.Equal(2 * EpisodeCostPreflight.LlmTokensPerSection, estimate.LlmSections * EpisodeCostPreflight.LlmTokensPerSection);
    }

    [Fact]
    public void Estimate_LocalTtsAndImages_CostsZero()
    {
        // local/* wildcard price is $0/request: no priced models => zero estimate.
        var inputs = new EpisodeCostEstimateInputs
        {
            TtsCharacters = 50_000,
            LlmSections = 10,
            ImageCount = 20,
            TtsLedgerProvider = "local",
            TtsModel = "edge",
            ImageLedgerProvider = "local",
            ImageModel = "flux-local",
            LlmLedgerProvider = "local",
            LlmModel = "anything",
        };

        var estimate = EpisodeCostPreflight.Estimate(inputs);
        Assert.Equal(0, estimate.EstimatedCostUsd);
    }

    [Fact]
    public void Estimate_CustomPriceTable_OverridesBuiltIn()
    {
        var table = ProviderPriceTable.Default.WithOverride(
            "openai", "tts-1", new ProviderPrice("1k-characters", 1.0));
        var inputs = new EpisodeCostEstimateInputs
        {
            TtsCharacters = 2_000,
            TtsLedgerProvider = "openai",
            TtsModel = "tts-1",
        };

        var estimate = EpisodeCostPreflight.Estimate(inputs, table);
        Assert.Equal(2.0, estimate.EstimatedCostUsd, precision: 6); // 2 * $1.00
    }

    [Fact]
    public void Estimate_NullInputs_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => EpisodeCostPreflight.Estimate(null!));
    }

    // ---- Cap verdicts: Allow / Warn (degraded passes) / Deny (blocked) ----------

    [Fact]
    public async Task Check_LedgerAllows_ReturnsAllowAndCanStart()
    {
        var ledger = new FakeLedger(CapDecision.Allow, monthToDate: 1.0, monthlyCap: 100.0);
        var preflight = new EpisodeCostPreflight(ledger);
        var estimate = EpisodeCostEstimate.Zero;

        var result = await preflight.CheckAsync(estimate, 100.0);

        Assert.Equal(EpisodePreflightVerdict.Allow, result.Verdict);
        Assert.True(result.CanStart);
        Assert.Equal(1.0, result.MonthToDateSpendUsd);
        Assert.Equal(1, ledger.CallCount);
        Assert.Equal(100.0, ledger.LastCapAsked);
    }

    [Fact]
    public async Task Check_LedgerWarns_PassesWithWarning()
    {
        // Degraded provider / over-cap month: Warn still allows the run.
        var ledger = new FakeLedger(CapDecision.Warn, monthToDate: 9.5, monthlyCap: 10.0);
        var preflight = new EpisodeCostPreflight(ledger);

        var result = await preflight.CheckAsync(new EpisodeCostEstimate(0, 0, 0, 1.0), 10.0);

        Assert.Equal(EpisodePreflightVerdict.Warn, result.Verdict);
        Assert.True(result.CanStart);
    }

    [Fact]
    public async Task Check_LedgerDenies_BlocksTheRun()
    {
        // Cap-exceeded: one spend bigger than the whole cap => Deny => blocked.
        var ledger = new FakeLedger(CapDecision.Deny, monthToDate: 0, monthlyCap: 5.0);
        var preflight = new EpisodeCostPreflight(ledger);
        var bigEstimate = new EpisodeCostEstimate(0, 0, 0, 99.0);

        var result = await preflight.CheckAsync(bigEstimate, 5.0);

        Assert.Equal(EpisodePreflightVerdict.Deny, result.Verdict);
        Assert.False(result.CanStart);
        Assert.Equal(5.0, result.MonthlyCapUsd);
    }

    [Fact]
    public async Task Check_NonPositiveCap_DisablesGateWithoutAskingLedger()
    {
        var ledger = new FakeLedger(CapDecision.Deny); // would deny, but must not be asked
        var preflight = new EpisodeCostPreflight(ledger);

        var result = await preflight.CheckAsync(new EpisodeCostEstimate(0, 0, 0, 50.0), 0);

        Assert.Equal(EpisodePreflightVerdict.Allow, result.Verdict);
        Assert.True(result.CanStart);
        Assert.Equal(0, ledger.CallCount);
    }

    [Fact]
    public void Ctor_NullLedger_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new EpisodeCostPreflight(null!));
    }

    // ---- Real CostLedger wiring (no fake): cap math end to end -------------------

    [Fact]
    public async Task Check_WithRealLedger_EmptyMonth_AllowsUnderCap()
    {
        var path = Path.Combine(Path.GetTempPath(), $"an_ledger_{Guid.NewGuid():N}.jsonl");
        try
        {
            var ledger = new CostLedger(path);
            var adapter = new CostLedgerAdapter(ledger);
            var preflight = new EpisodeCostPreflight(adapter);

            var result = await preflight.CheckAsync(new EpisodeCostEstimate(0, 0, 0, 2.0), 10.0);

            Assert.Equal(EpisodePreflightVerdict.Allow, result.Verdict);
            Assert.Equal(0.0, result.MonthToDateSpendUsd);
            Assert.Equal(10.0, result.MonthlyCapUsd);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Check_WithRealLedger_RecordedSpend_PushesMonthOverCap_Warns()
    {
        var path = Path.Combine(Path.GetTempPath(), $"an_ledger_{Guid.NewGuid():N}.jsonl");
        try
        {
            var ledger = new CostLedger(path);
            ledger.Append(new CostEntry
            {
                Timestamp = DateTimeOffset.UtcNow,
                Category = CostCategories.Tts,
                Provider = "openai",
                Model = "tts-1",
                Usage = new CostUsage("1k-characters", 10),
                EstimatedCost = 9.0,
            });
            var preflight = new EpisodeCostPreflight(new CostLedgerAdapter(ledger));

            // $9 already spent, $2 proposed, cap $10 => projected $11 > cap but $2 fits => Warn.
            var result = await preflight.CheckAsync(new EpisodeCostEstimate(0, 0, 0, 2.0), 10.0);

            Assert.Equal(EpisodePreflightVerdict.Warn, result.Verdict);
            Assert.True(result.CanStart);
            Assert.Equal(9.0, result.MonthToDateSpendUsd, precision: 6);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Check_WithRealLedger_EstimateAloneOverCap_Denies()
    {
        var path = Path.Combine(Path.GetTempPath(), $"an_ledger_{Guid.NewGuid():N}.jsonl");
        try
        {
            var ledger = new CostLedger(path);
            var preflight = new EpisodeCostPreflight(new CostLedgerAdapter(ledger));

            var result = await preflight.CheckAsync(new EpisodeCostEstimate(0, 0, 0, 50.0), 10.0);

            Assert.Equal(EpisodePreflightVerdict.Deny, result.Verdict);
            Assert.False(result.CanStart);
        }
        finally
        {
            File.Delete(path);
        }
    }
}