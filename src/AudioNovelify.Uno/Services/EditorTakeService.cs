using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.Infrastructure.Qa;
using AudioNovelify.Infrastructure.Takes;
using AudioNovelify.UI;
using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Uno.Services;

/// <summary>
/// Bridges the render pipeline and the take-history store (roadmap M1 take history +
/// A/B audition). The renderer and gateway are owned by other threads and stay
/// untouched: this service subscribes to the existing progress events and, when a
/// chunk finishes with status "done", records the rendered wav as a take keyed by
/// CONTENT hash (never by chunk Id, so re-annotation cannot misattach takes), then
/// runs the chunk QA pass (M1 qa-accessibility) and persists the verdict.
/// </summary>
/// <remarks>
/// Threading: progress events fire on BatchRenderer worker threads, but rendering
/// is sequential per job and each wav file is written before its progress event,
/// so save handlers never race the file. TakeStore writes go through
/// SqliteStorageHelper with retries. Save failures are logged and swallowed:
/// a bookkeeping hiccup must never fail a rendered chunk (the wav is on disk).
/// </remarks>
public sealed class EditorTakeService : IAsyncDisposable
{
    private readonly TakeStore _takes;
    private readonly IDbContextFactory<NovelDbContext> _dbFactory;
    private readonly Func<TtsOptions> _optionsProvider;
    private readonly UiProgress _progress;
    private readonly Func<ChunkQaService>? _qaResolver;
    private readonly Func<QaReportStore>? _qaReportResolver;

    private readonly SemaphoreSlim _subscriptionLock = new(1, 1);
    private bool _subscribed;

    /// <summary>
    /// Raised after a completed render is recorded as a take and QA'd, with the chunk
    /// id and the QA verdict (null when QA is not wired). Lets the editor surface
    /// flagged chunks without polling.
    /// </summary>
    public event Action<int, QaVerdict?>? TakeQaCompleted;

    /// <summary>
    /// Builds the service. Subscribing to the progress bus happens in
    /// <see cref="StartAsync"/>; the editor never constructs this directly.
    /// </summary>
    /// <param name="dbFactory">Project database factory.</param>
    /// <param name="progress">Shared render-progress bus.</param>
    /// <param name="wavRoots">Directories scanned for rendered chunk wavs.</param>
    /// <param name="optionsProvider">
    /// Current render options (config-derived). Read per completion so a config
    /// change mid-session cannot mix stale and fresh take keys.
    /// </param>
    /// <param name="qaResolver">
    /// Optional QA pass seam: when set, each completed chunk's wav is inspected by
    /// <see cref="ChunkQaService"/> and the verdict surfaced through
    /// <see cref="TakeQaCompleted"/> (and persisted via <paramref name="qaReportResolver"/>
    /// when also set). QA failures are traced, never fatal.
    /// </param>
    /// <param name="qaReportResolver">Optional per-project QA report store (null = no persistence).</param>
    public EditorTakeService(
        IDbContextFactory<NovelDbContext> dbFactory,
        UiProgress progress,
        IEnumerable<string> wavRoots,
        Func<TtsOptions> optionsProvider,
        Func<ChunkQaService>? qaResolver = null,
        Func<QaReportStore>? qaReportResolver = null)
    {
        ArgumentNullException.ThrowIfNull(dbFactory);
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentNullException.ThrowIfNull(wavRoots);
        ArgumentNullException.ThrowIfNull(optionsProvider);

        _takes = new TakeStore(dbFactory);
        _dbFactory = dbFactory;
        _progress = progress;
        _optionsProvider = optionsProvider;
        _qaResolver = qaResolver;
        _qaReportResolver = qaReportResolver;
        WavRoots = wavRoots.ToList();
    }

    private List<string> WavRoots { get; }

    /// <summary>Subscribes to the progress bus. Idempotent.</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        await _subscriptionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_subscribed)
                return;
            _progress.Changed += OnProgress;
            _subscribed = true;
        }
        finally
        {
            _subscriptionLock.Release();
        }
    }

    /// <summary>
    /// Derives a script row's take key under the current render options. Public so
    /// the editor computes exactly the same key when showing a row's A/B selector.
    /// </summary>
    public async Task<(ScriptRow? Row, TakeKey? Key)> ResolveKeyAsync(
        int chunkId,
        CancellationToken ct = default)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await db.ScriptRows.AsNoTracking().FirstOrDefaultAsync(r => r.Id == chunkId, ct)
            .ConfigureAwait(false);
        if (row is null)
            return (null, null);

        var options = _optionsProvider();
        var resolved = ResolveVoiceAsync(row.ProjectId, row.Speaker, options, ct).ConfigureAwait(false);
        var profile = await resolved;
        var key = ChunkTakeKeys.ForRow(row, options, profile);
        return (row, key);
    }

    /// <summary>
    /// The active take's wav for a script row's current content-hash family: the wav
    /// the mixer, video export and SRT planning should consume, or null when no
    /// active take exists (callers then fall back to the raw render).
    /// </summary>
    public async Task<string?> ResolveActiveWavPathAsync(int chunkId, CancellationToken ct = default)
    {
        var (_, key) = await ResolveKeyAsync(chunkId, ct).ConfigureAwait(false);
        if (key is null)
            return null;

        var active = await _takes
            .GetActiveTakeAsync(key.ChunkHash, key.VoiceParamsHash, ct)
            .ConfigureAwait(false);
        if (active is null)
            return null;

        return File.Exists(active.WavPath) ? active.WavPath : null;
    }

    /// <summary>Records a finished render as an active take of its content-hash family.</summary>
    public async Task<int?> SaveTakeForChunkAsync(int chunkId, CancellationToken ct = default)
    {
        var wavPath = ResolveWavPath(chunkId);
        if (wavPath is null)
            return null;

        var (_, key) = await ResolveKeyAsync(chunkId, ct).ConfigureAwait(false);
        if (key is null)
            return null;

        return await _takes
            .SaveTakeAsync(key.ChunkHash, key.VoiceParamsHash, wavPath, active: true, ct)
            .ConfigureAwait(false);
    }

    /// <summary>All takes for one content hash, newest first (A/B audition source).</summary>
    public Task<IReadOnlyList<TakeRow>> GetTakesForHashAsync(string chunkHash, CancellationToken ct = default) =>
        _takes.GetTakesForHashAsync(chunkHash, ct);

    /// <summary>Makes one take active (marker-only; no re-render, no file movement).</summary>
    public Task<bool> SetActiveTakeAsync(int takeId, CancellationToken ct = default) =>
        _takes.SetActiveTakeAsync(takeId, ct);

    private async Task<CharacterVoiceProfile?> ResolveVoiceAsync(
        int? projectId,
        string speaker,
        TtsOptions options,
        CancellationToken ct)
    {
        if (projectId is not int pid || string.IsNullOrWhiteSpace(speaker))
            return null;

        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
            var profiles = await db.Characters
                .AsNoTracking()
                .Where(c => c.ProjectId == pid)
                .Select(c => new CharacterVoiceProfile(c.Name, c.Voice, c.AliasOf, c.ReferenceWavPath))
                .ToListAsync(ct)
                .ConfigureAwait(false);
            var resolved = new CharacterVoiceResolverInstance(profiles, options.Voice)
                .Resolve(speaker);
            // Rebuild a profile carrying the RESOLVED voice/clone so the take key
            // matches what the renderer actually used for this speaker.
            return new CharacterVoiceProfile(
                resolved.EffectiveSpeaker, resolved.Voice, string.Empty, resolved.ReferenceWavPath);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning(
                $"EditorTakeService profile lookup failed for speaker '{speaker}': {ex.Message}");
            return null;
        }
    }

    private void OnProgress(int chunkId, string rowStatus, int done, int total)
    {
        if (rowStatus != "done")
            return;

        // Fire-and-forget on the thread pool: the render worker must not be blocked
        // by bookkeeping, and TakeStore's retry wrapper covers SQLite contention.
        _ = Task.Run(async () =>
        {
            QaVerdict? verdict = null;
            try
            {
                await SaveTakeForChunkAsync(chunkId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning(
                    $"EditorTakeService failed to record take for chunk {chunkId}: {ex.Message}");
            }

            try
            {
                verdict = await RunQaAsync(chunkId).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // QA is advisory: an unreadable wav or missing ffmpeg never fails a chunk.
                System.Diagnostics.Trace.TraceWarning(
                    $"EditorTakeService QA pass failed for chunk {chunkId}: {ex.Message}");
            }

            try
            {
                TakeQaCompleted?.Invoke(chunkId, verdict);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.TraceWarning(
                    $"EditorTakeService QA event handler failed for chunk {chunkId}: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Runs the chunk QA pass (M1): inspects the recorded take's wav against the
    /// chunk text and persists the verdict to the per-project report store. Null
    /// when QA is not wired (qaResolver not supplied) or the row/wav is missing.
    /// </summary>
    internal async Task<QaVerdict?> RunQaAsync(int chunkId, CancellationToken ct = default)
    {
        if (_qaResolver is null)
            return null;

        var (row, _) = await ResolveKeyAsync(chunkId, ct).ConfigureAwait(false);
        if (row is null)
            return null;

        var wavPath = ResolveWavPath(chunkId);
        if (wavPath is null)
            return null;

        var verdict = _qaResolver().Inspect(wavPath, row.Text, ct);

        if (_qaReportResolver is not null)
        {
            try
            {
                await _qaReportResolver().AppendAsync(verdict, chunkId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning(
                    $"EditorTakeService QA report write failed for chunk {chunkId}: {ex.Message}");
            }
        }

        return verdict;
    }

    private string? ResolveWavPath(int chunkId)
    {
        var fileName = $"chunk_{chunkId:D4}.wav";
        foreach (var root in WavRoots)
        {
            try
            {
                if (!Directory.Exists(root))
                    continue;

                var direct = Path.Combine(root, fileName);
                if (File.Exists(direct))
                    return direct;

                // Project renders land in <root>\project_N\wav\ (or <root>\<dir>\).
                var nested = Directory.EnumerateDirectories(root)
                    .SelectMany(d => new[] { Path.Combine(d, "wav", fileName), Path.Combine(d, fileName) })
                    .FirstOrDefault(File.Exists);
                if (nested is not null)
                    return nested;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning(
                    $"EditorTakeService wav scan failed in '{root}': {ex.Message}");
            }
        }

        return null;
    }

    public async ValueTask DisposeAsync()
    {
        await _subscriptionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_subscribed)
            {
                _progress.Changed -= OnProgress;
                _subscribed = false;
            }
        }
        finally
        {
            _subscriptionLock.Release();
        }

        _subscriptionLock.Dispose();
    }
}
