using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioNovelify.CostStudio;

/// <summary>
/// Cache category the spend is attached to (mirrors <see cref="BlobCacheCategory"/>).
/// Kept as a string in the ledger so the JSONL stays stable if categories are renamed.
/// </summary>
public static class CostCategories
{
    public const string Annotation = "annotation";
    public const string Tts = "tts";
    public const string Image = "image";
}

/// <summary>
/// What the caller measured/billed for one generation: the unit basis (tokens, characters,
/// requests, images...) and how many units were consumed.
/// </summary>
public sealed record CostUsage(string Unit, double Units);

/// <summary>
/// One append-only ledger line: what was generated, by whom, how much, and what it is estimated
/// to have cost. JSONL, one record per line, never mutated after append.
/// </summary>
public sealed record CostEntry
{
    /// <summary>When the spend happened (UTC).</summary>
    public DateTimeOffset Timestamp { get; init; }

    /// <summary>Cost category: see <see cref="CostCategories"/>.</summary>
    public string Category { get; init; } = CostCategories.Tts;

    /// <summary>Provider name (e.g. "openai", "google", "elevenlabs", "local").</summary>
    public string Provider { get; init; } = "unknown";

    /// <summary>Model identifier used for the generation.</summary>
    public string Model { get; init; } = "unknown";

    /// <summary>Unit basis and count (e.g. ("tokens", 1500), ("characters", 420), ("images", 1)).</summary>
    public CostUsage Usage { get; init; } = new("tokens", 0);

    /// <summary>Estimated cost in USD. Estimate — see <see cref="ProviderPriceTable"/> for basis.</summary>
    public double EstimatedCost { get; init; }

    /// <summary>Optional project id this spend belongs to.</summary>
    public string? ProjectId { get; init; }

    /// <summary>Optional content key (from <see cref="ContentKeyHasher"/>) tying the spend to a take.</summary>
    public string? ContentKey { get; init; }
}

/// <summary>
/// Aggregated totals over a set of entries.
/// </summary>
/// <param name="TotalCost">Sum of estimated cost in USD.</param>
/// <param name="EntryCount">Number of ledger lines included.</param>
/// <param name="ByCategory">Per-category cost totals.</param>
/// <param name="ByProvider">Per-provider cost totals.</param>
/// <param name="ByUnit">Per-unit-basis usage totals (units are only summed within the same unit).</param>
public sealed record CostTotals(
    double TotalCost,
    int EntryCount,
    IReadOnlyDictionary<string, double> ByCategory,
    IReadOnlyDictionary<string, double> ByProvider,
    IReadOnlyDictionary<string, double> ByUnit);

/// <summary>
/// The cap-check verdict. The ledger never enforces silently: it computes the decision input and
/// the <b>caller</b> decides. "Warn" means "over the cap, but you may proceed"; "Deny" means
/// "this spend alone would exceed the cap" — still advisory.
/// </summary>
public enum CapDecision
{
    /// <summary>Spend fits within the remaining monthly budget.</summary>
    Allow,
    /// <summary>Spend would exceed the cap (or push month spend over it); caller may warn and proceed.</summary>
    Warn,
    /// <summary>Spend alone exceeds the cap even from zero; caller should deny or get explicit approval.</summary>
    Deny,
}

/// <summary>
/// Result of a spend-cap check, with the numbers that produced it.
/// </summary>
/// <param name="Decision">Suggested verdict (see <see cref="CapDecision"/>).</param>
/// <param name="MonthlyCap">Cap the check ran against (USD).</param>
/// <param name="MonthToDateSpend">Already-recorded spend in the cap month (USD).</param>
/// <param name="Estimated">Estimated cost of the proposed spend (USD).</param>
/// <param name="ProjectedTotal">MonthToDateSpend + Estimated.</param>
public sealed record CapCheckResult(
    CapDecision Decision,
    double MonthlyCap,
    double MonthToDateSpend,
    double Estimated,
    double ProjectedTotal);

/// <summary>
/// One provider/model price used by the estimator. All prices are ESTIMATES in USD per unit;
/// real invoices will differ. Override via <see cref="ProviderPriceTable.WithOverride"/> or
/// supply a custom table.
/// </summary>
/// <param name="Unit">Unit the price is per (e.g. "1k-tokens", "character", "image", "request").</param>
/// <param name="CostPerUnit">Estimated USD cost per unit. Marked as estimate everywhere it surfaces.</param>
public sealed record ProviderPrice(string Unit, double CostPerUnit)
{
    /// <summary>Whether this price came from the built-in table (vs. a user override).</summary>
    [JsonIgnore]
    public bool IsEstimate { get; init; } = true;
}

/// <summary>
/// Static provider price table with an override hook. Built-in numbers are rough public-list
/// estimates as of 2026-12 and exist so the pipeline can produce *a* cost signal before real
/// billing data arrives — they are estimates, not quotes. Callers can override any
/// (provider, model) price via <see cref="WithOverride"/> (instance method returning a new table;
/// the original is unchanged).
/// </summary>
public sealed class ProviderPriceTable
{
    private readonly Dictionary<string, ProviderPrice> _prices;
    private readonly Dictionary<string, bool> _overridden;

    private ProviderPriceTable(Dictionary<string, ProviderPrice> prices, Dictionary<string, bool> overridden)
    {
        _prices = prices;
        _overridden = overridden;
    }

    /// <summary>Built-in estimate table.</summary>
    public static ProviderPriceTable Default { get; } = BuildDefault();

    private static string Key(string provider, string model) =>
        provider.Trim().ToLowerInvariant() + "/" + model.Trim().ToLowerInvariant();

    private static ProviderPriceTable BuildDefault()
    {
        var prices = new Dictionary<string, ProviderPrice>(StringComparer.Ordinal)
        {
            // --- Annotation / LLM completions (USD per 1K tokens; input/output blended crudely) ---
            [Key("openai", "gpt-5-mini")] = new ProviderPrice("1k-tokens", 0.0006),
            [Key("openai", "gpt-5")] = new ProviderPrice("1k-tokens", 0.01),
            [Key("google", "gemini-3-flash")] = new ProviderPrice("1k-tokens", 0.0003),
            [Key("google", "gemini-3-pro")] = new ProviderPrice("1k-tokens", 0.0025),
            [Key("anthropic", "claude-haiku")] = new ProviderPrice("1k-tokens", 0.001),
            [Key("anthropic", "claude-sonnet")] = new ProviderPrice("1k-tokens", 0.005),

            // --- TTS (USD per 1K characters) ---
            [Key("openai", "tts-1")] = new ProviderPrice("1k-characters", 0.015),
            [Key("openai", "tts-1-hd")] = new ProviderPrice("1k-characters", 0.03),
            [Key("elevenlabs", "flash")] = new ProviderPrice("1k-characters", 0.05),
            [Key("elevenlabs", "multilingual")] = new ProviderPrice("1k-characters", 0.2),

            // --- Images (USD per image) ---
            [Key("google", "gemini-3.1-flash-image")] = new ProviderPrice("image", 0.04),
            [Key("openai", "gpt-image-1")] = new ProviderPrice("image", 0.07),

            // --- Local / free ---
            [Key("local", "*")] = new ProviderPrice("request", 0.0),
        };
        return new ProviderPriceTable(prices, new Dictionary<string, bool>(StringComparer.Ordinal));
    }

    /// <summary>Look up the price for a provider/model. Returns null when unknown.</summary>
    public ProviderPrice? Find(string provider, string model)
    {
        if (_prices.TryGetValue(Key(provider, model), out var exact)) return exact;
        if (_prices.TryGetValue(Key(provider, "*"), out var wildcard)) return wildcard;
        return null;
    }

    /// <summary>Whether this exact (provider, model) price was overridden by the caller.</summary>
    public bool IsOverridden(string provider, string model) => _overridden.ContainsKey(Key(provider, model));

    /// <summary>
    /// Return a NEW table with one price overridden (or replaced). Never mutates this table.
    /// </summary>
    public ProviderPriceTable WithOverride(string provider, string model, ProviderPrice price)
    {
        ArgumentNullException.ThrowIfNull(price);
        if (price.CostPerUnit < 0)
            throw new ArgumentOutOfRangeException(nameof(price), "Cost per unit cannot be negative.");
        var newPrices = new Dictionary<string, ProviderPrice>(_prices, StringComparer.Ordinal)
        {
            [Key(provider, model)] = price with { IsEstimate = false },
        };
        var newOverridden = new Dictionary<string, bool>(_overridden, StringComparer.Ordinal)
        {
            [Key(provider, model)] = true,
        };
        return new ProviderPriceTable(newPrices, newOverridden);
    }

    /// <summary>
    /// Estimate the cost of a usage against this table. Returns null when the provider/model is
    /// unknown — the caller decides what to do (typically: record 0 and flag "unpriced").
    /// </summary>
    public double? Estimate(string provider, string model, CostUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        var price = Find(provider, model);
        if (price is null) return null;
        if (usage.Units < 0)
            throw new ArgumentOutOfRangeException(nameof(usage), "Units cannot be negative.");

        return price.Unit switch
        {
            "1k-tokens" => usage.Units / 1000.0 * price.CostPerUnit,
            "1k-characters" => usage.Units / 1000.0 * price.CostPerUnit,
            _ => usage.Units * price.CostPerUnit, // "image", "request", per-unit prices
        };
    }
}

/// <summary>
/// Append-only JSONL spend ledger. Each <see cref="AppendAsync"/> writes exactly one line; the
/// file is never rewritten or reordered. Reads stream the file line by line, so growth is cheap.
/// A malformed line is surfaced via <see cref="LedgerReadResult.MalformedLines"/> rather than
/// failing the whole read — one corrupt line must not blind the cap check.
/// </summary>
public sealed class CostLedger
{
    private readonly string _path;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public CostLedger(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Ledger path is required.", nameof(path));
        _path = Path.GetFullPath(path);
    }

    /// <summary>Absolute path of the JSONL file.</summary>
    public string LedgerPath => _path;

    /// <summary>Append one entry. Creates the file (and parent directories) if needed.</summary>
    public async Task AppendAsync(CostEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
        var line = JsonSerializer.Serialize(entry, JsonOptions);
        await File.AppendAllTextAsync(_path, line + Environment.NewLine, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Append one entry synchronously (convenience for pipeline call sites that are already sync).</summary>
    public void Append(CostEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
        var line = JsonSerializer.Serialize(entry, JsonOptions);
        File.AppendAllText(_path, line + Environment.NewLine);
    }

    /// <summary>Read all entries (streaming; skips and reports malformed lines).</summary>
    public async Task<LedgerReadResult> ReadAllAsync(CancellationToken cancellationToken = default)
    {
        var entries = new List<CostEntry>();
        var malformed = new List<int>(); // 1-based line numbers
        if (!File.Exists(_path))
            return new LedgerReadResult(entries, malformed);

        var lineNumber = 0;
        await foreach (var line in File.ReadLinesAsync(_path, cancellationToken).ConfigureAwait(false))
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var parsed = JsonSerializer.Deserialize<CostEntry>(line, JsonOptions);
                if (parsed is not null) entries.Add(parsed);
                else malformed.Add(lineNumber);
            }
            catch (JsonException)
            {
                malformed.Add(lineNumber);
            }
        }
        return new LedgerReadResult(entries, malformed);
    }

    /// <summary>
    /// Spend-cap check. Compares the proposed estimated cost against a monthly cap and the
    /// spend already recorded in that month. The ledger does NOT block: it returns the numbers
    /// and a suggested <see cref="CapDecision"/>; the caller decides (warn / allow / deny).
    /// </summary>
    /// <param name="monthlyCap">Monthly budget in USD. Values below 0 are rejected.</param>
    /// <param name="estimated">Estimated cost of the proposed spend in USD.</param>
    /// <param name="month">Calendar month (UTC) the cap applies to. Defaults to now.</param>
    public async Task<CapCheckResult> WouldExceedAsync(
        double monthlyCap,
        double estimated,
        DateTimeOffset? month = null,
        CancellationToken cancellationToken = default)
    {
        if (monthlyCap < 0)
            throw new ArgumentOutOfRangeException(nameof(monthlyCap), "Monthly cap cannot be negative.");
        if (estimated < 0)
            throw new ArgumentOutOfRangeException(nameof(estimated), "Estimated cost cannot be negative.");

        var read = await ReadAllAsync(cancellationToken).ConfigureAwait(false);
        var monthStart = (month ?? DateTimeOffset.UtcNow).UtcDateTime.ToString("yyyy-MM") ;
        var monthToDate = read.Entries
            .Where(e => e.Timestamp.ToUniversalTime().ToString("yyyy-MM") == monthStart)
            .Sum(e => e.EstimatedCost);

        var projected = monthToDate + estimated;
        var decision = estimated > monthlyCap
            ? CapDecision.Deny                       // one spend bigger than the whole cap
            : projected > monthlyCap
                ? CapDecision.Warn                   // pushes the month over, but individually fits
                : CapDecision.Allow;

        return new CapCheckResult(decision, monthlyCap, monthToDate, estimated, projected);
    }

    /// <summary>Aggregate entries per UTC run (all entries whose timestamp falls in [fromUtc, toUtc)).</summary>
    public static CostTotals AggregateForRun(IEnumerable<CostEntry> entries, DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var inRun = entries.Where(e => e.Timestamp >= fromUtc && e.Timestamp < toUtc);
        return Aggregate(inRun);
    }

    /// <summary>Aggregate entries for one UTC month.</summary>
    public static CostTotals AggregateForMonth(IEnumerable<CostEntry> entries, DateTimeOffset month)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var key = month.ToUniversalTime().ToString("yyyy-MM");
        var inMonth = entries.Where(e => e.Timestamp.ToUniversalTime().ToString("yyyy-MM") == key);
        return Aggregate(inMonth);
    }

    /// <summary>Aggregate entries for one project (entries with matching ProjectId; null-project entries excluded).</summary>
    public static CostTotals AggregateForProject(IEnumerable<CostEntry> entries, string projectId)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        return Aggregate(entries.Where(e => e.ProjectId == projectId));
    }

    /// <summary>Aggregate an arbitrary set of entries (the raw building block for the typed aggregators).</summary>
    public static CostTotals Aggregate(IEnumerable<CostEntry> entries)
    {
        var list = entries.ToList();
        double total = 0;
        var byCategory = new Dictionary<string, double>(StringComparer.Ordinal);
        var byProvider = new Dictionary<string, double>(StringComparer.Ordinal);
        var byUnit = new Dictionary<string, double>(StringComparer.Ordinal);

        foreach (var e in list)
        {
            total += e.EstimatedCost;
            byCategory[e.Category] = byCategory.GetValueOrDefault(e.Category) + e.EstimatedCost;
            byProvider[e.Provider] = byProvider.GetValueOrDefault(e.Provider) + e.EstimatedCost;
            byUnit[e.Usage.Unit] = byUnit.GetValueOrDefault(e.Usage.Unit) + e.Usage.Units;
        }

        return new CostTotals(total, list.Count, byCategory, byProvider, byUnit);
    }

    public sealed record LedgerReadResult(IReadOnlyList<CostEntry> Entries, IReadOnlyList<int> MalformedLines);
}