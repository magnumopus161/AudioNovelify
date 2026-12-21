using Microsoft.EntityFrameworkCore;

namespace AudioNovelify.Infrastructure.Takes;

/// <summary>
/// Persistence for take history (roadmap M1, editing-ux S1/A2 + voice-prosody P5).
/// Takes are rows in the existing <see cref="TakeRow"/> table, keyed by content hash
/// (never by chunk Id) so re-annotation cannot misattach old audio to new text.
/// </summary>
/// <remarks>
/// Rules owned here:
/// <list type="bullet">
/// <item>Old takes are never deleted. SaveTake only inserts; superseded takes stay
/// on disk and in the table for A/B audition and recovery.</item>
/// <item>Only one take per (ChunkHash, VoiceParamsHash) family is active at a time.
/// SaveTake and SetActiveTake enforce the flip; SetActiveTake flips the marker only,
/// never re-renders and never touches wav files.</item>
/// <item>Writes go through <see cref="SqliteStorageHelper.ExecuteWriteAsync"/> so
/// transient SQLite lock/readonly errors retry with a fresh context.</item>
/// </list>
/// </remarks>
public sealed class TakeStore(IDbContextFactory<NovelDbContext> dbFactory)
{
    /// <summary>
    /// Records a rendered take. The new take becomes the active take of its
    /// (ChunkHash, VoiceParamsHash) family, deactivating any previous one; all other
    /// takes are kept. Passing the identical wav path of an existing row is a no-op
    /// (re-rendering byte-identical content must not grow duplicate rows).
    /// </summary>
    /// <returns>The take row id (existing row's id when the save was a no-op).</returns>
    public async Task<int> SaveTakeAsync(
        string chunkHash,
        string voiceParamsHash,
        string wavPath,
        bool active = true,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chunkHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(voiceParamsHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(wavPath);

        return await SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var existing = await db.Takes
                .FirstOrDefaultAsync(
                    t => t.ChunkHash == chunkHash
                        && t.VoiceParamsHash == voiceParamsHash
                        && t.WavPath == wavPath,
                    ct);
            if (existing is not null)
                return existing.Id;

            if (active)
                await DeactivateFamilyAsync(db, chunkHash, voiceParamsHash, ct);

            var row = new TakeRow
            {
                ChunkHash = chunkHash,
                VoiceParamsHash = voiceParamsHash,
                WavPath = wavPath,
                CreatedAtUtc = DateTime.UtcNow,
                IsActive = active,
            };
            db.Takes.Add(row);
            await db.SaveChangesAsync(ct);
            return row.Id;
        }, ct);
    }

    /// <summary>
    /// All takes for one content hash, newest first. Never deletes; includes
    /// inactive takes so the A/B selector can audition them.
    /// </summary>
    public async Task<IReadOnlyList<TakeRow>> GetTakesForHashAsync(string chunkHash, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chunkHash);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Takes
            .AsNoTracking()
            .Where(t => t.ChunkHash == chunkHash)
            .OrderByDescending(t => t.Id)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Makes one take the active take of its family (flips IsActive on the target,
    /// clears it on the rest of the family). Pure marker switch: no re-render, no
    /// file movement. Switching between takes of the same content hash is free.
    /// </summary>
    /// <returns>True when a take with <paramref name="takeId"/> was found and made active.</returns>
    public async Task<bool> SetActiveTakeAsync(int takeId, CancellationToken ct = default)
    {
        return await SqliteStorageHelper.ExecuteWriteAsync(dbFactory, async db =>
        {
            var target = await db.Takes.FirstOrDefaultAsync(t => t.Id == takeId, ct);
            if (target is null)
                return false;

            await DeactivateFamilyAsync(db, target.ChunkHash, target.VoiceParamsHash, ct);
            target.IsActive = true;
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);
    }

    /// <summary>
    /// The active take of one family, or null when no take is marked active.
    /// </summary>
    public async Task<TakeRow?> GetActiveTakeAsync(
        string chunkHash,
        string voiceParamsHash,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chunkHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(voiceParamsHash);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Takes
            .AsNoTracking()
            .Where(t => t.ChunkHash == chunkHash && t.VoiceParamsHash == voiceParamsHash && t.IsActive)
            .OrderByDescending(t => t.Id)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// The most recently saved takes across all content hashes (newest first),
    /// for the editor's recent-activity view. Capped by <paramref name="count"/>.
    /// </summary>
    public async Task<IReadOnlyList<TakeRow>> ListRecentAsync(int count = 50, CancellationToken ct = default)
    {
        if (count <= 0)
            return [];

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Takes
            .AsNoTracking()
            .OrderByDescending(t => t.Id)
            .Take(count)
            .ToListAsync(ct);
    }

    /// <summary>Clears IsActive on every other take in the family.</summary>
    private static async Task DeactivateFamilyAsync(
        NovelDbContext db,
        string chunkHash,
        string voiceParamsHash,
        CancellationToken ct)
    {
        await db.Takes
            .Where(t => t.ChunkHash == chunkHash && t.VoiceParamsHash == voiceParamsHash && t.IsActive)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, false), ct);
    }
}