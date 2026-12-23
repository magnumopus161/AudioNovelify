using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.Uno.Services;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AudioNovelify.BookImport.Tests;

public sealed class ScriptAnnotationTests
{
    private const string Book = "Chapter 1\n\nThe rain fell all night.\n\nChapter 2\n\nThe sun came up.";

    private static readonly AnnotationSettings Settings = new(null, "system", "user", UseFullLlm: true);

    private sealed class FakeLlm(Action? onCall = null) : ILlmCompletionClient
    {
        public List<string> Prompts { get; } = [];

        public Task<string> CompleteAsync(string systemPrompt, string userPrompt, double temperature = 0.7, CancellationToken ct = default)
        {
            Prompts.Add(userPrompt);
            onCall?.Invoke();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult("""{"chunks":[{"speaker":"NARRATOR","text":"line","emotion":"neutral","intensity":0.5}]}""");
        }
    }

    private static ScriptRow Row(int id, int? chapter, string text) =>
        new() { Id = id, ChapterIndex = chapter, Speaker = "NARRATOR", Text = text, Emotion = "neutral", Instruct = "", Status = "done" };

    [Fact]
    public async Task Annotate_TagsChunksWithTheirChapter()
    {
        var llm = new FakeLlm();

        var result = await ScriptAnnotationService.AnnotateAsync(
            llm, Book, BookChapters.Split(Book), Settings, null, null, CancellationToken.None);

        Assert.Equal(2, llm.Prompts.Count);
        Assert.Equal([0, 1], result.ChapterIndexes.Select(i => i!.Value).Distinct());
        Assert.All(result.Chunks, c => Assert.Equal(0, c.Id));
    }

    [Fact]
    public async Task Annotate_Cancelled_StopsBeforeTheNextChapter()
    {
        using var cts = new CancellationTokenSource();
        var llm = new FakeLlm(cts.Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ScriptAnnotationService.AnnotateAsync(
            llm, Book, BookChapters.Split(Book), Settings, null, null, cts.Token));

        Assert.Single(llm.Prompts);
    }

    [Fact]
    public async Task Review_PassesCancellation()
    {
        using var cts = new CancellationTokenSource();
        var llm = new FakeLlm(cts.Cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ScriptAnnotationService.ReviewAsync(
            llm, [Row(1, 0, "a"), Row(2, 1, "b")], null, null, cts.Token));

        Assert.Single(llm.Prompts);
    }

    [Fact]
    public void Jobs_AreOnePerProject_AndCancellable()
    {
        var cts = ScriptAnnotationService.TryStart("jobs.db", 1)!;

        Assert.Null(ScriptAnnotationService.TryStart("jobs.db", 1));
        ScriptAnnotationService.Cancel("jobs.db", 1);
        Assert.True(cts.IsCancellationRequested);
        ScriptAnnotationService.Finish("jobs.db", 1);
        Assert.False(ScriptAnnotationService.IsRunning("jobs.db", 1));
    }

    [Fact]
    public void MergeChapter_RefusesAScriptWithoutChapters()
    {
        Assert.Throws<InvalidOperationException>(() =>
            ScriptAnnotationService.MergeChapter([Row(1, null, "a")], 0, []));
    }

    [Fact]
    public async Task ReannotatingOneChapter_KeepsBookOrder_AndOtherRows()
    {
        var dir = Directory.CreateTempSubdirectory("chaptermerge-").FullName;
        try
        {
            var factory = new SimpleDbContextFactory(
                SqliteStorageHelper.CreateDbOptions(Path.Combine(dir, "novel.db"), pooling: false));
            await NovelDbInitializer.EnsureSchemaAsync(factory);
            var store = new ProjectStore(factory);
            var project = await store.CreateProjectAsync("p");
            await store.SaveSourceTextAsync(project.Id, Book);
            static ScriptChunk Chunk(string text) => new(0, "NARRATOR", text, "neutral", 0.5, "", "pending");
            var first = await store.ReplaceScriptAsync(
                project.Id, [Chunk("one"), Chunk("same"), Chunk("same")], chapterIndexes: [0, 0, 1]);

            var (chunks, indexes) = ScriptAnnotationService.MergeChapter(first, 0, [Chunk("rewritten"), Chunk("same")]);
            var after = await store.ReplaceScriptAsync(project.Id, chunks, chapterIndexes: indexes);

            Assert.Equal(["rewritten", "same", "same"], after.Select(r => r.Text));
            Assert.Equal([0, 0, 1], after.Select(r => r.ChapterIndex!.Value));
            Assert.Equal(first[2].Id, after[2].Id);
            Assert.Equal(Book, (await store.GetProjectAsync(project.Id))!.SourceText);

            var chapters = await ScriptChapterCatalog.BuildAsync(
                after.Select(r => (r.ChapterIndex, r.Text)).ToList(), BookChapters.Split(Book));
            Assert.Equal([new ScriptChapter(0, "Chapter 1"), new ScriptChapter(1, "Chapter 2")], chapters);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }
}
