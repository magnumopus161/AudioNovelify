using AudioNovelify.CostStudio;

namespace AudioNovelify.Uno.Services;

/// <summary>Which production stages the one-click episode run should execute.</summary>
public sealed record EpisodeStagePlan(
    bool Annotate,
    bool Tts,
    bool Mix,
    bool Images,
    bool Video)
{
    /// <summary>Full episode: every production stage on.</summary>
    public static readonly EpisodeStagePlan All = new(true, true, true, true, true);

    /// <summary>Audio-only episode: no BGM mix, no images, no video.</summary>
    public static readonly EpisodeStagePlan AudioOnly = new(true, true, false, false, false);
}

/// <summary>What the preflight expects to spend (all numbers are ESTIMATES, label ±20-30%).</summary>
/// <param name="TtsCharacters">Characters of text the TTS stage will synthesize.</param>
/// <param name="LlmSections">Annotation sections expected to reach the LLM.</param>
/// <param name="ImageCount">Scene illustrations expected to be generated (cache hits excluded).</param>
public sealed record EpisodeCostEstimate(
    int TtsCharacters,
    int LlmSections,
    int ImageCount,
    double EstimatedCostUsd)
{
    public static readonly EpisodeCostEstimate Zero = new(0, 0, 0, 0);
}

/// <summary>What the cost preflight decided (roadmap: cost preview shown before spend).</summary>
public enum EpisodePreflightVerdict
{
    /// <summary>Estimate fits the monthly cap; proceed.</summary>
    Allow,

    /// <summary>Estimate would push the month over the cap; warn the user, they decide.</summary>
    Warn,

    /// <summary>The estimate alone exceeds the cap; block the run.</summary>
    Deny,
}

public sealed record EpisodePreflightResult(
    EpisodePreflightVerdict Verdict,
    EpisodeCostEstimate Estimate,
    double MonthlyCapUsd,
    double MonthToDateSpendUsd)
{
    /// <summary>The cap verdict permits starting the run (Warn allowed, Deny blocked).</summary>
    public bool CanStart => Verdict != EpisodePreflightVerdict.Deny;
}

/// <summary>The ledger the preflight checks against (real impl: <see cref="CostLedger"/>).</summary>
public interface IEpisodeCostLedger
{
    Task<CapCheckResult> WouldExceedAsync(double monthlyCapUsd, double estimatedUsd, CancellationToken ct = default);
}

/// <summary>Default ledger adapter over the CostStudio JSONL ledger.</summary>
public sealed class CostLedgerAdapter(CostLedger ledger) : IEpisodeCostLedger
{
    public Task<CapCheckResult> WouldExceedAsync(double monthlyCapUsd, double estimatedUsd, CancellationToken ct = default) =>
        ledger.WouldExceedAsync(monthlyCapUsd, estimatedUsd, cancellationToken: ct);
}

/// <summary>
/// Cost preflight for the one-click episode (M2 exit criterion: "cost preview shown
/// before spend"). Estimates TTS characters (pending chunk texts), LLM annotation
/// sections, and image generations from the project + configuration, prices them
/// against <see cref="ProviderPriceTable.Default"/>, and runs the cap check from
/// CostStudio. The preflight itself never spends and never blocks silently: it
/// returns a verdict the caller surfaces in a confirm dialog (Allow/Warn) or uses
/// to refuse the run (Deny).
/// </summary>
public sealed class EpisodeCostPreflight
{
    private readonly IEpisodeCostLedger _ledger;

    public EpisodeCostPreflight(IEpisodeCostLedger ledger)
    {
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
    }

    /// <summary>
    /// Estimates the episode cost. TTS is priced per configured TTS provider/model
    /// (unpriced providers estimate 0 and are flagged by the caller); images are
    /// priced per image when a priced provider is configured; LLM sections carry a
    /// 0-price estimate (the static table has no price for every configured model).
    /// </summary>
    public static EpisodeCostEstimate Estimate(
        EpisodeCostEstimateInputs inputs,
        ProviderPriceTable? prices = null)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var table = prices ?? ProviderPriceTable.Default;

        var ttsCost = table.Estimate(inputs.TtsLedgerProvider, inputs.TtsModel,
            new CostUsage("1k-characters", inputs.TtsCharacters)) ?? 0;
        var imageCost = table.Estimate(inputs.ImageLedgerProvider, inputs.ImageModel,
            new CostUsage("image", inputs.ImageCount)) ?? 0;
        var llmCost = table.Estimate(inputs.LlmLedgerProvider, inputs.LlmModel,
            new CostUsage("1k-tokens", (long)inputs.LlmSections * LlmTokensPerSection)) ?? 0;

        return new EpisodeCostEstimate(
            inputs.TtsCharacters,
            inputs.LlmSections,
            inputs.ImageCount,
            ttsCost + imageCost + llmCost);
    }

    /// <summary>
    /// Runs the monthly cap check for the estimate. A non-positive cap disables the
    /// gate (Allow); otherwise Allow/Warn/Deny come straight from the ledger check.
    /// </summary>
    public async Task<EpisodePreflightResult> CheckAsync(
        EpisodeCostEstimate estimate,
        double monthlyCapUsd,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(estimate);

        if (monthlyCapUsd <= 0)
            return new EpisodePreflightResult(EpisodePreflightVerdict.Allow, estimate, 0, 0);

        var check = await _ledger.WouldExceedAsync(monthlyCapUsd, estimate.EstimatedCostUsd, ct);
        var verdict = check.Decision switch
        {
            CapDecision.Allow => EpisodePreflightVerdict.Allow,
            CapDecision.Warn => EpisodePreflightVerdict.Warn,
            _ => EpisodePreflightVerdict.Deny,
        };
        return new EpisodePreflightResult(verdict, estimate, check.MonthlyCap, check.MonthToDateSpend);
    }

    /// <summary>Rough token footprint assumed for one escalated annotation section.</summary>
    public const long LlmTokensPerSection = 2000;
}

/// <summary>Everything the preflight needs to build an estimate (resolved by the host).</summary>
public sealed record EpisodeCostEstimateInputs
{
    /// <summary>Total characters of the pending TTS work.</summary>
    public int TtsCharacters { get; init; }

    /// <summary>Sections expected to reach the LLM during annotation.</summary>
    public int LlmSections { get; init; }

    /// <summary>Images expected to be generated (after cache).</summary>
    public int ImageCount { get; init; }

    /// <summary>Price-table provider key for TTS ('openai', 'elevenlabs', 'local', ...).</summary>
    public string TtsLedgerProvider { get; init; } = "local";

    /// <summary>Price-table model key for TTS.</summary>
    public string TtsModel { get; init; } = "";

    /// <summary>Price-table provider key for the LLM.</summary>
    public string LlmLedgerProvider { get; init; } = "openai";

    /// <summary>Price-table model key for the LLM.</summary>
    public string LlmModel { get; init; } = "";

    /// <summary>Price-table provider key for images.</summary>
    public string ImageLedgerProvider { get; init; } = "local";

    /// <summary>Price-table model key for images.</summary>
    public string ImageModel { get; init; } = "";
}