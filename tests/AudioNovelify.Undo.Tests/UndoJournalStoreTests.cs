using AudioNovelify.Infrastructure;
using AudioNovelify.Undo;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Xunit;

namespace AudioNovelify.Undo.Tests;

/// <summary>
/// End-to-end coverage of the editor undo layer: journal round-trip through the
/// durable undo_journal table, redo, pruning at 200 entries per project, the
/// EditorEditGuard's one-entry-per-change rule, and corrupt-entry skip.
/// </summary>
public sealed class UndoJournalStoreTests : IDisposable
{
    private readonly string _dir;
    private readonly SimpleDbContextFactory _factory;

    public UndoJournalStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "audionovelify-undo-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        var dbPath = Path.Combine(_dir, "novel.db");
        var options = SqliteStorageHelper.CreateDbOptions(dbPath);
        _factory = new SimpleDbContextFactory(options);
        NovelDbInitializer.EnsureSchemaAsync(_factory).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir))
        {
            foreach (var file in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
            {
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
            }

            Directory.Delete(_dir, true);
        }
    }

    [Fact]
    public async Task Redone_edit_can_be_undone_again()
    {
        var rowId = await SeedRowAsync(1);
        var service = new UndoRedoService(_factory);
        await new EditorEditGuard(service).SetTextAsync(1, rowId, "edited");

        Assert.True(await service.UndoAsync(1));
        Assert.True(await service.RedoAsync(1));
        Assert.Equal("edited", (await ReadRowAsync(rowId)).Text);

        Assert.True(await service.UndoAsync(1));
        Assert.Equal("original", (await ReadRowAsync(rowId)).Text);
    }

    [Fact]
    public async Task Redo_is_scoped_to_the_project_that_undid()
    {
        var rowId = await SeedRowAsync(1);
        var service = new UndoRedoService(_factory);
        await new EditorEditGuard(service).SetTextAsync(1, rowId, "edited");
        await service.UndoAsync(1);

        Assert.False(service.CanRedoFor(2));
        Assert.False(await service.RedoAsync(2));
        Assert.True(service.CanRedoFor(1));
    }

    [Theory]
    [InlineData(true, "pending")]
    [InlineData(false, "done")]
    public async Task Edit_and_undo_invalidate_audio_only_when_speech_changes(bool changeText, string expected)
    {
        var rowId = await SeedRowAsync(1);
        var guard = new EditorEditGuard(new UndoRedoService(_factory));
        var service = new UndoRedoService(_factory);

        async Task<string> MarkDoneThenAsync(Func<Task> act)
        {
            await using (var db = _factory.CreateDbContext())
            {
                (await db.ScriptRows.SingleAsync(r => r.Id == rowId)).Status = "done";
                await db.SaveChangesAsync();
            }

            await act();
            await using var read = _factory.CreateDbContext();
            return (await read.ScriptRows.AsNoTracking().SingleAsync(r => r.Id == rowId)).Status;
        }

        Assert.Equal(expected, await MarkDoneThenAsync(() => changeText
            ? guard.SetTextAsync(1, rowId, "edited")
            : guard.SetPauseAfterMsAsync(1, rowId, 500)));
        Assert.Equal(expected, await MarkDoneThenAsync(() => service.UndoAsync(1)));
    }

    private async Task<int> SeedRowAsync(int projectId, string text = "original", string emotion = "neutral",
        string speaker = "narrator", int? pauseAfterMs = null)
    {
        return await SqliteStorageHelper.ExecuteWriteAsync(_factory, async db =>
        {
            // ScriptRow.ProjectId is a required FK: the project must exist.
            if (!await db.Projects.AnyAsync(p => p.Id == projectId))
            {
                db.Projects.Add(new ProjectRow { Id = projectId, Name = "p" + projectId });
                await db.SaveChangesAsync();
            }

            var row = new ScriptRow
            {
                ProjectId = projectId,
                Text = text,
                Emotion = emotion,
                Speaker = speaker,
                PauseAfterMs = pauseAfterMs,
                Status = "pending",
            };
            db.ScriptRows.Add(row);
            await db.SaveChangesAsync();
            return row.Id;
        });
    }

    private async Task<(string Text, string Emotion, string Speaker, int? Pause)> ReadRowAsync(int rowId)
    {
        await using var db = _factory.CreateDbContext();
        var row = await db.ScriptRows.AsNoTracking().SingleAsync(r => r.Id == rowId);
        return (row.Text, row.Emotion, row.Speaker, row.PauseAfterMs);
    }

    private async Task ApplyEditAsync(int rowId, string text, string emotion, string speaker, int? pause)
    {
        await SqliteStorageHelper.ExecuteWriteAsync(_factory, async db =>
        {
            var row = await db.ScriptRows.SingleAsync(r => r.Id == rowId);
            row.Text = text;
            row.Emotion = emotion;
            row.Speaker = speaker;
            row.PauseAfterMs = pause;
            await db.SaveChangesAsync();
        });
    }

    private async Task<int> CountJournalAsync(int? projectId)
    {
        await using var db = _factory.CreateDbContext();
        return await db.UndoJournal.CountAsync(j => j.ProjectId == projectId);
    }

    [Fact]
    public async Task JournalRoundTrip_edit_then_undo_restores_exact_old_values()
    {
        var store = new UndoJournalStore(_factory);
        var rowId = await SeedRowAsync(7);
        var before = await ReadRowAsync(rowId);

        var entryId = await store.JournalBeforeEditAsync(rowId, 7);
        Assert.NotNull(entryId);

        await ApplyEditAsync(rowId, "changed text", "angry", "hero", 500);
        Assert.Equal(("changed text", "angry", "hero", 500), await ReadRowAsync(rowId));

        var undone = await store.UndoLastEditAsync(7);
        Assert.True(undone);

        // Exact round-trip on all four fields.
        Assert.Equal(before, await ReadRowAsync(rowId));

        // Entry is marked restored and undo is now unavailable.
        await using (var db = _factory.CreateDbContext())
        {
            var entry = await db.UndoJournal.SingleAsync(j => j.Id == entryId);
            Assert.True(entry.IsRestored);
            Assert.Equal(UndoJournalStore.OpKindScriptRowEdit, entry.OpKind);
        }

        Assert.False(await store.CanUndoAsync(7));
        Assert.False(await store.UndoLastEditAsync(7));
    }

    [Fact]
    public async Task JournalBeforeEdit_captures_payload_with_old_values()
    {
        var store = new UndoJournalStore(_factory);
        var rowId = await SeedRowAsync(7, text: "hello", emotion: "sad", speaker: "narrator", pauseAfterMs: 250);

        await store.JournalBeforeEditAsync(rowId, 7);

        await using var db = _factory.CreateDbContext();
        var entry = await db.UndoJournal.SingleAsync();
        Assert.Contains("\"rowId\":", entry.PayloadJson);
        Assert.Contains("hello", entry.PayloadJson);
        Assert.Contains("sad", entry.PayloadJson);
        Assert.False(entry.IsRestored);
    }

    [Fact]
    public async Task JournalBeforeEdit_missing_row_returns_null_and_writes_nothing()
    {
        var store = new UndoJournalStore(_factory);
        var id = await store.JournalBeforeEditAsync(999, 7);
        Assert.Null(id);
        Assert.Equal(0, await CountJournalAsync(7));
    }

    [Fact]
    public async Task Undo_then_new_edit_forks_history_deleting_stale_entries()
    {
        var store = new UndoJournalStore(_factory);
        var rowId = await SeedRowAsync(7);

        await store.JournalBeforeEditAsync(rowId, 7); // entry A (captures "original")
        await ApplyEditAsync(rowId, "v2", "neutral", "narrator", null);

        // Undo pops entry A: row is restored to "original" and the entry is
        // consumed (marked restored), so pending drops to zero.
        Assert.True(await store.UndoLastEditAsync(7));
        Assert.Equal(("original", "neutral", "narrator", null), await ReadRowAsync(rowId));
        Assert.Equal(0, await CountJournalPendingAsync(7));
        Assert.Equal(1, await CountJournalAsync(7)); // A remains as a restored record

        // A new edit after full undo appends a fresh entry (linear history).
        await store.JournalBeforeEditAsync(rowId, 7); // entry C (captures "original")
        await ApplyEditAsync(rowId, "v3", "neutral", "narrator", null);
        Assert.Equal(1, await CountJournalPendingAsync(7));

        // Undoing the fresh edit restores "original", not the stale "v2" branch.
        Assert.True(await store.UndoLastEditAsync(7));
        Assert.Equal(("original", "neutral", "narrator", null), await ReadRowAsync(rowId));
    }

    private async Task<int> CountJournalPendingAsync(int? projectId)
    {
        await using var db = _factory.CreateDbContext();
        return await db.UndoJournal.CountAsync(j => j.ProjectId == projectId && !j.IsRestored);
    }

    [Fact]
    public async Task Pruning_keeps_last_200_entries_per_project()
    {
        var store = new UndoJournalStore(_factory);
        var rowId = await SeedRowAsync(7);

        // 205 journal writes: only the newest 200 survive.
        for (var i = 0; i < 205; i++)
            await store.JournalSnapshotAsync(rowId, 7, new RowEditSnapshot("t", "neutral", "narrator", null));

        var remaining = await CountJournalAsync(7);
        Assert.Equal(200, remaining);

        // The surviving entries are the newest ones: undo applies the last write.
        Assert.True(await store.UndoLastEditAsync(7));
        Assert.Equal(("t", "neutral", "narrator", null), await ReadRowAsync(rowId));
    }

    [Fact]
    public async Task Pruning_is_scoped_per_project()
    {
        var store = new UndoJournalStore(_factory);
        var rowA = await SeedRowAsync(7);
        var rowB = await SeedRowAsync(8);

        for (var i = 0; i < 210; i++)
            await store.JournalSnapshotAsync(rowA, 7, new RowEditSnapshot("a", "neutral", "narrator", null));
        await store.JournalSnapshotAsync(rowB, 8, new RowEditSnapshot("b", "neutral", "narrator", null));

        await using var db = _factory.CreateDbContext();
        var countA = await db.UndoJournal.CountAsync(j => j.ProjectId == 7);
        var countB = await db.UndoJournal.CountAsync(j => j.ProjectId == 8);
        Assert.Equal(200, countA);
        Assert.Equal(1, countB);
    }

    [Fact]
    public async Task Corrupt_entry_is_skipped_with_warning_and_previous_entry_applies()
    {
        var store = new UndoJournalStore(_factory);
        var warnings = new List<string>();
        store.WarnSink = warnings.Add;

        var rowId = await SeedRowAsync(7, text: "good-old", emotion: "calm", speaker: "s", pauseAfterMs: 100);
        await store.JournalBeforeEditAsync(rowId, 7); // valid entry
        await ApplyEditAsync(rowId, "edited", "calm", "s", 100);

        // Hand-inject a corrupt entry newer than the valid one.
        await SqliteStorageHelper.ExecuteWriteAsync(_factory, async db =>
        {
            db.UndoJournal.Add(new UndoJournalRow
            {
                ProjectId = 7,
                OpKind = UndoJournalStore.OpKindScriptRowEdit,
                PayloadJson = "{not json at all",
                IsRestored = false,
            });
            await db.SaveChangesAsync();
        });

        var undone = await store.UndoLastEditAsync(7);
        Assert.True(undone); // corrupt skipped, valid entry applied
        Assert.Equal(("good-old", "calm", "s", 100), await ReadRowAsync(rowId));
        Assert.Contains(warnings, w => w.Contains("unreadable payload"));

        // The corrupt entry is gone; it can never wedge a later undo.
        await using (var db = _factory.CreateDbContext())
        {
            Assert.DoesNotContain("{not json at all",
                (await db.UndoJournal.Select(j => j.PayloadJson).ToListAsync()).ToArray());
        }
    }

    [Fact]
    public async Task UndoRedoService_edit_undo_redo_round_trip()
    {
        var service = new UndoRedoService(_factory);
        var rowId = await SeedRowAsync(7);

        var applied = await service.EditAsync(7, rowId, _ => ApplyEditAsync(rowId, "new", "joy", "hero", 300));
        Assert.True(applied);
        Assert.True(await service.CanUndoAsync(7));
        Assert.False(service.CanRedo);

        Assert.True(await service.UndoAsync(7));
        Assert.Equal(("original", "neutral", "narrator", null), await ReadRowAsync(rowId));
        Assert.True(service.CanRedo);

        Assert.True(await service.RedoAsync(7));
        Assert.Equal(("new", "joy", "hero", 300), await ReadRowAsync(rowId));
        Assert.False(service.CanRedo);

        // Redo with an empty stack is a no-op.
        Assert.False(await service.RedoAsync(7));
    }

    [Fact]
    public async Task UndoRedoService_new_edit_after_undo_clears_redo_stack()
    {
        var service = new UndoRedoService(_factory);
        var rowId = await SeedRowAsync(7);

        await service.EditAsync(7, rowId, _ => ApplyEditAsync(rowId, "v2", "neutral", "narrator", null));
        Assert.True(await service.UndoAsync(7));
        Assert.True(service.CanRedo);

        await service.EditAsync(7, rowId, _ => ApplyEditAsync(rowId, "v3", "neutral", "narrator", null));
        Assert.False(service.CanRedo); // fresh edit forks history

        Assert.True(await service.UndoAsync(7));
        Assert.Equal(("original", "neutral", "narrator", null), await ReadRowAsync(rowId));
    }

    [Fact]
    public async Task UndoRedoService_edit_missing_row_is_refused()
    {
        var service = new UndoRedoService(_factory);
        var ran = false;
        var ok = await service.EditAsync(7, 12345, _ => { ran = true; return Task.CompletedTask; });
        Assert.False(ok);
        Assert.False(ran);
    }

    [Fact]
    public async Task Guard_each_field_change_journals_exactly_once()
    {
        var service = new UndoRedoService(_factory);
        var guard = new EditorEditGuard(service);
        var rowId = await SeedRowAsync(7);

        Assert.True(await guard.SetTextAsync(7, rowId, "t1"));
        Assert.True(await guard.SetEmotionAsync(7, rowId, "angry"));
        Assert.True(await guard.SetSpeakerAsync(7, rowId, "hero"));
        Assert.True(await guard.SetPauseAfterMsAsync(7, rowId, 400));

        // Four single-field edits = exactly four journal entries (never per field twice).
        Assert.Equal(4, await CountJournalAsync(7));

        Assert.Equal(("t1", "angry", "hero", 400), await ReadRowAsync(rowId));

        // One undo step restores exactly the last change (pause), not the whole session.
        Assert.True(await service.UndoAsync(7));
        Assert.Equal(("t1", "angry", "hero", null), await ReadRowAsync(rowId));
    }

    [Fact]
    public async Task Guard_multi_field_apply_is_one_journal_entry()
    {
        var service = new UndoRedoService(_factory);
        var guard = new EditorEditGuard(service);
        var rowId = await SeedRowAsync(7);

        var ok = await guard.ApplyAsync(7, rowId, s => s with
        {
            Text = "combined",
            Emotion = "fear",
            Speaker = "villain",
            PauseAfterMs = 900,
        });
        Assert.True(ok);
        Assert.Equal(1, await CountJournalAsync(7));
        Assert.Equal(("combined", "fear", "villain", 900), await ReadRowAsync(rowId));

        Assert.True(await service.UndoAsync(7));
        Assert.Equal(("original", "neutral", "narrator", null), await ReadRowAsync(rowId));
    }

    [Fact]
    public async Task Guard_pure_test_seam_works_without_database()
    {
        // The guard is unit-testable with in-memory accessors and writers.
        var state = new RowEditSnapshot("a", "b", "c", 1);
        var journalCount = 0;
        var guard = new EditorEditGuard(
            readSnapshot: (_, _) => Task.FromResult<RowEditSnapshot?>(state),
            writeSnapshot: (_, s, _) => { state = s; return Task.FromResult(true); },
            editAsync: (_, _, apply, _) =>
            {
                journalCount++;
                apply(CancellationToken.None);
                return Task.FromResult(true);
            });

        Assert.True(await guard.SetEmotionAsync(9, 1, "sad"));
        Assert.Equal(1, journalCount);
        Assert.Equal("sad", state.Emotion);
        Assert.Equal("a", state.Text); // untouched fields survive
    }

    [Fact]
    public async Task Guard_missing_row_refuses_edit_and_writes_no_journal_entry()
    {
        var service = new UndoRedoService(_factory);
        var guard = new EditorEditGuard(service);

        var ok = await guard.SetTextAsync(7, 4242, "ghost");
        Assert.False(ok);
        Assert.Equal(0, await CountJournalAsync(7));
    }
}