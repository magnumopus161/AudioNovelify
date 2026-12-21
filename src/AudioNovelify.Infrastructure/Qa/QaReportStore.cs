using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioNovelify.Infrastructure.Qa;

/// <summary>One persisted QA record: a chunk id and its verdict plus measured values.</summary>
public sealed record QaReportEntry(
    int ChunkId,
    QaVerdict Verdict,
    DateTimeOffset RecordedUtc);

/// <summary>
/// Persists per-project QA verdicts as JSON (roadmap M1): one report file per
/// project under the project data dir (<c>&lt;dataDir&gt;\qa\qa-report.json</c>).
/// Each append rewrites the whole report atomically (tmp then move), so a crash
/// mid-write never leaves a truncated report.
/// </summary>
public sealed class QaReportStore(string dataDir)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly string _reportPath =
        Path.Combine(dataDir, "qa", "qa-report.json");

    /// <summary>Path of the report file for this project.</summary>
    public string ReportPath => _reportPath;

    /// <summary>
    /// Records (or replaces, by chunk id) one chunk's verdict and persists the
    /// report. Entries stay ordered by chunk id.
    /// </summary>
    public async Task AppendAsync(
        QaVerdict verdict,
        int chunkId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(verdict);

        Directory.CreateDirectory(Path.GetDirectoryName(_reportPath)!);

        List<QaReportEntry> entries;
        lock (this)
        {
            entries = Load().ToList();
            entries.RemoveAll(e => e.ChunkId == chunkId);
            entries.Add(new QaReportEntry(chunkId, verdict, DateTimeOffset.UtcNow));
            entries.Sort((a, b) => a.ChunkId.CompareTo(b.ChunkId));
        }

        var tmpPath = _reportPath + ".tmp";
        await File.WriteAllTextAsync(
            tmpPath,
            JsonSerializer.Serialize(entries, JsonOptions),
            ct).ConfigureAwait(false);
        File.Move(tmpPath, _reportPath, overwrite: true);
    }

    /// <summary>Loads the current report; empty list when no report exists yet.</summary>
    public IReadOnlyList<QaReportEntry> Load()
    {
        if (!File.Exists(_reportPath))
            return [];

        try
        {
            return JsonSerializer.Deserialize<List<QaReportEntry>>(
                File.ReadAllText(_reportPath), JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            // Corrupt report: start fresh rather than block QA forever.
            return [];
        }
    }
}
