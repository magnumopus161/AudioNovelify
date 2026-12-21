using AudioNovelify.Core;
using AudioNovelify.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AudioNovelify.Infrastructure.Tests;

public sealed class ChapterCheckpointTests
{
    private static (string Dir, SimpleDbContextFactory Factory) CreateTempDbFactory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audionovelify-chapter-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var dbPath = Path.Combine(dir, "novel.db");
        var options = new DbContextOptionsBuilder<NovelDbContext>()
            .UseSqlite($"Data Source={dbPath}")
            .Options;
        return (dir, new SimpleDbContextFactory(options));
    }

    private static void CleanupDir(string dir)
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(dir))
            Directory.Delete(dir, true);
    }

    private static IReadOnlyList<ScriptChunk> Chunk(string text, string speaker = "NARRATOR") =>
        [new ScriptChunk(0, speaker, text, "neutral", 0.3, "Calm.", "pending")];

    [Fact]
    public async Task InsertChapterScriptAsync_stamps_chapter_index_and_persists_rows()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);
            var project = await store.CreateProjectAsync("Book", "");

            var saved = await store.InsertChapterScriptAsync(project.Id, 2, Chunk("Chapter two line."));

            Assert.Single(saved);
            Assert.Equal(2, saved[0].ChapterIndex);
            Assert.Equal(project.Id, saved[0].ProjectId);
            Assert.Equal("pending", saved[0].Status);

            // Rows are re-read from the database.
            var rows = await store.GetScriptRowsAsync(project.Id);
            Assert.Single(rows);
            Assert.Equal(2, rows[0].ChapterIndex);
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task GetNextChapterToAnnotateAsync_returns_first_missing_chapter_and_null_when_complete()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);
            var project = await store.CreateProjectAsync("Book", "");

            // Nothing written yet: chapter 0 is next.
            Assert.Equal(0, await store.GetNextChapterToAnnotateAsync(project.Id, 3));

            await store.InsertChapterScriptAsync(project.Id, 0, Chunk("Ch0"));
            Assert.Equal(1, await store.GetNextChapterToAnnotateAsync(project.Id, 3));

            // Gap: chapter 1 skipped, chapter 2 written -> next is 1.
            await store.InsertChapterScriptAsync(project.Id, 2, Chunk("Ch2"));
            Assert.Equal(1, await store.GetNextChapterToAnnotateAsync(project.Id, 3));

            await store.InsertChapterScriptAsync(project.Id, 1, Chunk("Ch1"));

            // All three chapters present -> null.
            Assert.Null(await store.GetNextChapterToAnnotateAsync(project.Id, 3));

            // Expected range grows -> new missing chapter surfaces.
            Assert.Equal(3, await store.GetNextChapterToAnnotateAsync(project.Id, 4));

            // Degenerate expectations.
            Assert.Null(await store.GetNextChapterToAnnotateAsync(project.Id, 0));
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task ReplaceChapterScriptAsync_replaces_only_that_chapter_preserving_other_status()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);
            var project = await store.CreateProjectAsync("Book", "");

            await store.InsertChapterScriptAsync(project.Id, 0, Chunk("Old ch0"));
            var ch1 = await store.InsertChapterScriptAsync(project.Id, 1, Chunk("Ch1 line"));

            // Mark chapter 1 rendered so we can prove its status survives chapter 0 rework.
            await using (var db = factory.CreateDbContext())
            {
                await db.ScriptRows
                    .Where(r => r.Id == ch1[0].Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, "done"));
            }

            var replaced = await store.ReplaceChapterScriptAsync(project.Id, 0, Chunk("New ch0", "SPEAKER"));

            Assert.Single(replaced);
            Assert.Equal("New ch0", replaced[0].Text);
            Assert.Equal("SPEAKER", replaced[0].Speaker);
            Assert.Equal(0, replaced[0].ChapterIndex);

            var rows = await store.GetScriptRowsAsync(project.Id);
            Assert.Equal(2, rows.Count);

            var ch0 = rows.Single(r => r.ChapterIndex == 0);
            Assert.Single(rows, r => r.ChapterIndex == 0); // old row gone
            Assert.Equal("New ch0", ch0.Text);

            var ch1Row = rows.Single(r => r.ChapterIndex == 1);
            Assert.Equal("done", ch1Row.Status); // untouched
            Assert.Equal("Ch1 line", ch1Row.Text);

            // Speakers from the replaced chapter became characters (add-only). NARRATOR is
            // not added: the chapter-0 insert used the existing ReplaceScript-style default
            // but this test wrote chapter 1 with NARRATOR first, so only the new speaker
            // (SPEAKER) is expected here; NARRATOR may or may not exist depending on prior
            // writes, so assert only on SPEAKER.
            var chars = await store.GetCharactersAsync(project.Id);
            Assert.Contains(chars, c => c.Name == "SPEAKER");
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task GetIncompleteChapterAsync_detects_partial_chapter_writes()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);
            var project = await store.CreateProjectAsync("Book", "");

            // Chapter 0: 3 of 4 rows written (crash mid-chapter).
            await store.InsertChapterScriptAsync(project.Id, 0, Chunk("a"));
            await store.InsertChapterScriptAsync(project.Id, 0, Chunk("b"));
            await store.InsertChapterScriptAsync(project.Id, 0, Chunk("c"));
            await store.InsertChapterScriptAsync(project.Id, 1, Chunk("x"));
            await store.InsertChapterScriptAsync(project.Id, 1, Chunk("y"));

            var expected = new Dictionary<int, int> { [0] = 4, [1] = 2 };

            Assert.Equal(0, await store.GetIncompleteChapterAsync(project.Id, expected));

            // Complete chapter 0 -> next incomplete is none in this map.
            await store.InsertChapterScriptAsync(project.Id, 0, Chunk("d"));
            Assert.Null(await store.GetIncompleteChapterAsync(project.Id, expected));

            // Extra rows in a chapter also count as incomplete (drift detection).
            var expectedStrict = new Dictionary<int, int> { [0] = 3, [1] = 2 };
            Assert.Equal(0, await store.GetIncompleteChapterAsync(project.Id, expectedStrict));
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task Chapter_apis_reject_negative_chapter_index()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);
            var project = await store.CreateProjectAsync("Book", "");

            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => store.InsertChapterScriptAsync(project.Id, -1, Chunk("x")));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
                () => store.ReplaceChapterScriptAsync(project.Id, -1, Chunk("x")));
        }
        finally
        {
            CleanupDir(dir);
        }
    }

    [Fact]
    public async Task JobStore_chapter_helpers_delegate_to_store_apis()
    {
        var (dir, factory) = CreateTempDbFactory();
        try
        {
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);
            var jobs = new JobStore(factory);
            var project = await store.CreateProjectAsync("Book", "");

            Assert.Equal(0, await jobs.GetNextChapterToAnnotateAsync(project.Id, 2));

            await jobs.InsertChapterScriptAsync(project.Id, 0, Chunk("ch0"));
            Assert.Equal(1, await jobs.GetNextChapterToAnnotateAsync(project.Id, 2));

            var replaced = await jobs.ReplaceChapterScriptAsync(project.Id, 0, Chunk("ch0 v2"));
            Assert.Single(replaced);
            Assert.Equal("ch0 v2", replaced[0].Text);
            Assert.Null(await jobs.GetNextChapterToAnnotateAsync(project.Id, 1));
        }
        finally
        {
            CleanupDir(dir);
        }
    }
}