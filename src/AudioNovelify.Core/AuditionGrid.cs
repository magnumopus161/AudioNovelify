using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioNovelify.Core;

/// <summary>
/// One audition cell: a candidate voice's recorded take of the grid's fixed sample text.
/// Pure data. <see cref="Rating"/> is 0-5 with null meaning "not yet rated" (an unrated
/// cell never wins scoring against a rated one).
/// </summary>
public sealed record AuditionCell
{
    /// <summary>Candidate voice id (TTS voice identifier). Required, unique per grid.</summary>
    public string VoiceId { get; init; } = "";

    /// <summary>
    /// Filesystem path of the recorded take wav for this cell. Empty means "recorded
    /// but no file known yet" (a placeholder cell the UI can still rate).
    /// </summary>
    public string TakePath { get; init; } = "";

    /// <summary>0-5 rating; null = unrated.</summary>
    public int? Rating { get; init; }

    /// <summary>Free-form reviewer notes. Optional.</summary>
    public string Notes { get; init; } = "";

    /// <summary>When this cell was last saved (UTC). Drives tie-breaking; default now.</summary>
    public DateTime SavedAtUtc { get; init; } = DateTime.UtcNow;

    /// <summary>
    /// Creates a cell with a fresh timestamp. Hand-built grids that want deterministic
    /// timestamps (tests, fixtures) pass <paramref name="savedAtUtc"/> explicitly.
    /// </summary>
    public static AuditionCell Create(
        string voiceId,
        string takePath = "",
        int? rating = null,
        string notes = "",
        DateTime? savedAtUtc = null) =>
        new()
        {
            VoiceId = voiceId,
            TakePath = takePath,
            Rating = rating,
            Notes = notes,
            SavedAtUtc = savedAtUtc ?? DateTime.UtcNow,
        };
}

/// <summary>
/// A structured casting audition: one fixed sample phrase heard through several candidate
/// voices, each cell rated 0-5. Extends the A/B take model (two takes of one chunk) to a
/// full grid (N voices x 1 phrase) so casting is a comparison, not a coin flip.
/// Pure data + scoring + validation + JSON; no infrastructure dependencies.
/// </summary>
/// <remarks>
/// Rules owned here:
/// <list type="bullet">
/// <item>Sample text is fixed per grid: 10-20 words, one phrase all voices must read.</item>
/// <item>A grid holds at least 1 voice; voice ids are unique (case-insensitive, trimmed).</item>
/// <item>Best-per-row and winner scoring rank by rating (null = worst), break rating ties
/// by most recent <see cref="AuditionCell.SavedAtUtc"/> (newest wins), then by voice id
/// (ordinal) so results are fully deterministic.</item>
/// <item>JSON round-trips through <see cref="ToJson"/>/<see cref="FromJson"/>; FromJson
/// validates and throws <see cref="AuditionGridException"/> for known-bad shapes.</item>
/// </list>
/// </remarks>
public sealed record AuditionGrid
{
    /// <summary>Inclusive lower bound on sample-text word count.</summary>
    public const int MinSampleWords = 10;

    /// <summary>Inclusive upper bound on sample-text word count.</summary>
    public const int MaxSampleWords = 20;

    /// <summary>Hard character cap on sample text (bounds pathological single-token input).</summary>
    public const int MaxSampleTextLength = 500;

    /// <summary>Maximum rating a cell may carry.</summary>
    public const int MaxRating = 5;

    /// <summary>Minimum rating a cell may carry.</summary>
    public const int MinRating = 0;

    /// <summary>Current grid format version. Bump only with a documented rule change.</summary>
    public const int CurrentVersion = 1;

    public int Version { get; init; } = CurrentVersion;

    /// <summary>Grid display name (e.g. "Narrator - ch1 casting"). Required.</summary>
    public string Name { get; init; } = "";

    /// <summary>Optional character this grid casts for (matched by name against project characters).</summary>
    public string CharacterName { get; init; } = "";

    /// <summary>The fixed phrase every candidate reads. 10-20 words, &lt;= 500 chars.</summary>
    public string SampleText { get; init; } = "";

    /// <summary>Candidate voices with their takes. At least 1; voice ids unique.</summary>
    public List<AuditionCell> Cells { get; init; } = new();

    /// <summary>When the grid was created (UTC). Default now.</summary>
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;

    /// <summary>When the grid was last saved (UTC). Default now.</summary>
    public DateTime UpdatedAtUtc { get; init; } = DateTime.UtcNow;

    private static readonly JsonSerializerOptions WriterOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static readonly JsonSerializerOptions ReaderOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public string ToJson() => JsonSerializer.Serialize(this, WriterOptions);

    /// <summary>
    /// Parses and validates grid JSON. Throws <see cref="AuditionGridException"/> with the
    /// first validation problem found (never a raw deserializer exception for known bad shapes).
    /// </summary>
    public static AuditionGrid FromJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new AuditionGridException("Grid JSON is empty.");

        AuditionGrid? grid;
        try
        {
            grid = JsonSerializer.Deserialize<AuditionGrid>(json, ReaderOptions);
        }
        catch (JsonException ex)
        {
            throw new AuditionGridException($"Grid JSON is malformed: {ex.Message}", ex);
        }

        if (grid is null)
            throw new AuditionGridException("Grid JSON is empty.");

        grid.Validate();
        return grid;
    }

    /// <summary>
    /// Validates the grid. Throws <see cref="AuditionGridException"/> listing the first
    /// problem found. Rules: version in range, name required, sample text within word-count
    /// and length bounds, at least one cell, non-empty unique (case-insensitive, trimmed)
    /// voice ids, ratings within 0-5.
    /// </summary>
    public AuditionGrid Validate()
    {
        if (Version < 1)
            throw new AuditionGridException("Grid version must be >= 1.");

        if (Version > CurrentVersion)
            throw new AuditionGridException(
                $"Grid version {Version} is newer than this app supports (max {CurrentVersion}); upgrade AudioNovelify.");

        if (string.IsNullOrWhiteSpace(Name))
            throw new AuditionGridException("Grid name is required.");

        ValidateSampleText(SampleText);

        if (Cells.Count == 0)
            throw new AuditionGridException("Grid must contain at least one candidate voice.");

        var seenVoices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cellIndex = 0;
        foreach (var cell in Cells)
        {
            cellIndex++;

            // Matching and uniqueness are on trimmed values so hand-built grids behave
            // like deserialized ones.
            var voiceId = (cell.VoiceId ?? "").Trim();
            if (voiceId.Length == 0)
                throw new AuditionGridException($"Cell #{cellIndex} is missing a voice id.");
            if (!seenVoices.Add(voiceId))
                throw new AuditionGridException($"Duplicate voice id '{voiceId}' in grid.");

            if (cell.Rating is < MinRating or > MaxRating)
                throw new AuditionGridException(
                    $"Cell for voice '{voiceId}' has rating {cell.Rating}; ratings must be {MinRating}-{MaxRating} or null.");
        }

        return this;
    }

    /// <summary>
    /// Word-count check shared by validation and cell-level helpers. Returns the trimmed
    /// text's word count.
    /// </summary>
    public static int SampleWordCount(string? sampleText) =>
        CountWords(sampleText ?? "");

    private static void ValidateSampleText(string? sampleText)
    {
        var text = (sampleText ?? "").Trim();
        if (text.Length == 0)
            throw new AuditionGridException("Grid sample text is required.");

        if (text.Length > MaxSampleTextLength)
            throw new AuditionGridException(
                $"Grid sample text is {text.Length} chars; max is {MaxSampleTextLength}.");

        var words = CountWords(text);
        if (words < MinSampleWords || words > MaxSampleWords)
            throw new AuditionGridException(
                $"Grid sample text must be {MinSampleWords}-{MaxSampleWords} words (found {words}).");
    }

    /// <summary>Whitespace-delimited word count (handles internal multiple spaces).</summary>
    internal static int CountWords(string text)
    {
        var count = 0;
        var inWord = false;
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                count++;
            }
        }

        return count;
    }

    /// <summary>Case-insensitive trimmed voice id of a cell, or "" when null.</summary>
    internal static string NormalizedVoiceId(AuditionCell cell) => (cell.VoiceId ?? "").Trim();

    // ---------------------------------------------------------------- scoring

    /// <summary>
    /// Ranking order shared by best-per-row and winner selection:
    /// rating descending (null rated last), then <see cref="AuditionCell.SavedAtUtc"/>
    /// descending (most recent wins ties), then voice id ordinal ascending (deterministic).
    /// </summary>
    private static IComparer<AuditionCell> RankingComparer { get; } =
        new RankingCellComparer();

    /// <summary>
    /// Cells sorted best-first by the shared ranking rule. Does not mutate the grid.
    /// </summary>
    public IReadOnlyList<AuditionCell> RankedCells() =>
        Cells.OrderBy(c => c, RankingComparer).ToList();

    /// <summary>
    /// Best-rated cell of the grid, or null when there are no cells. Ties resolve to the
    /// most recently saved cell; if timestamps match too, the ordinal-smallest voice id wins
    /// so the result is stable across runs.
    /// </summary>
    public AuditionCell? BestCell() =>
        Cells.Count == 0 ? null : RankedCells()[0];

    /// <summary>
    /// Winner voice id (the grid's casting pick), or null when there are no cells.
    /// Same tie-breaking as <see cref="BestCell"/>.
    /// </summary>
    public string? WinnerVoiceId() => BestCell()?.VoiceId;

    /// <summary>
    /// Average rating over rated cells (nulls excluded), or null when nothing is rated.
    /// Rounded to 2 decimals for stable display.
    /// </summary>
    public double? AverageRating()
    {
        var rated = Cells.Where(c => c.Rating.HasValue).Select(c => c.Rating!.Value).ToList();
        if (rated.Count == 0)
            return null;
        return Math.Round(rated.Average(), 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>How many cells carry a rating.</summary>
    public int RatedCellCount() => Cells.Count(c => c.Rating.HasValue);

    private sealed class RankingCellComparer : IComparer<AuditionCell>
    {
        public int Compare(AuditionCell? x, AuditionCell? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return 1;
            if (y is null) return -1;

            // null rating ranks below every rated cell (unrated = not a candidate yet).
            var xHas = x.Rating.HasValue;
            var yHas = y.Rating.HasValue;
            if (xHas != yHas)
                return xHas ? -1 : 1;
            if (xHas && yHas)
            {
                var byRating = y.Rating!.Value.CompareTo(x.Rating!.Value);
                if (byRating != 0)
                    return byRating;
            }

            // Ties (and the all-unrated case): most recently saved wins.
            var byTime = y.SavedAtUtc.CompareTo(x.SavedAtUtc);
            if (byTime != 0)
                return byTime;

            // Fully deterministic fallback: ordinal voice id.
            return string.Compare(
                NormalizedVoiceId(x), NormalizedVoiceId(y), StringComparison.Ordinal);
        }
    }
}

/// <summary>
/// Shareable audition report: everything a reviewer outside the app needs to judge the
/// casting decision - the sample phrase, every voice with its rating and notes, and the
/// winner. Pure JSON export; no paths beyond the take hints included for completeness.
/// </summary>
public sealed record AuditionReport
{
    public const int CurrentVersion = 1;

    public int Version { get; init; } = CurrentVersion;

    /// <summary>Report generation time (UTC).</summary>
    public DateTime GeneratedAtUtc { get; init; } = DateTime.UtcNow;

    public string GridName { get; init; } = "";
    public string CharacterName { get; init; } = "";
    public string SampleText { get; init; } = "";

    /// <summary>All candidate voices with rating/notes (grid order preserved).</summary>
    public List<AuditionReportVoice> Voices { get; init; } = new();

    /// <summary>Winner voice id, or null when the grid had no cells.</summary>
    public string? WinnerVoiceId { get; init; }

    /// <summary>Winner's rating, or null when unrated.</summary>
    public int? WinnerRating { get; init; }

    /// <summary>Average rating over rated voices (2 decimals), or null.</summary>
    public double? AverageRating { get; init; }

    private static readonly JsonSerializerOptions WriterOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public string ToJson() => JsonSerializer.Serialize(this, WriterOptions);

    /// <summary>
    /// Builds the report from a grid. Validates first: an invalid grid can never be shared.
    /// </summary>
    public static AuditionReport FromGrid(AuditionGrid grid, DateTime? generatedAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(grid);
        grid.Validate();

        var winner = grid.BestCell();
        return new AuditionReport
        {
            GeneratedAtUtc = generatedAtUtc ?? DateTime.UtcNow,
            GridName = grid.Name,
            CharacterName = grid.CharacterName,
            SampleText = grid.SampleText,
            Voices = grid.Cells
                .Select(c => new AuditionReportVoice
                {
                    VoiceId = c.VoiceId,
                    TakePath = c.TakePath,
                    Rating = c.Rating,
                    Notes = c.Notes,
                })
                .ToList(),
            WinnerVoiceId = winner?.VoiceId,
            WinnerRating = winner?.Rating,
            AverageRating = grid.AverageRating(),
        };
    }
}

/// <summary>One voice line in an <see cref="AuditionReport"/>.</summary>
public sealed record AuditionReportVoice
{
    public string VoiceId { get; init; } = "";
    public string TakePath { get; init; } = "";
    public int? Rating { get; init; }
    public string Notes { get; init; } = "";
}

/// <summary>Thrown for any invalid grid content (parse or validation failure).</summary>
public sealed class AuditionGridException : Exception
{
    public AuditionGridException(string message) : base(message) { }

    public AuditionGridException(string message, Exception inner) : base(message, inner) { }
}