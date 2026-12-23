using Xunit;

namespace AudioNovelify.BookImport.Tests;

public sealed class SourceDraftTests
{
    private static async Task<SourceDraft> Loaded(string stored)
    {
        var draft = SourceDraft.For(Guid.NewGuid().ToString(), 1);
        await draft.ReloadAsync(() => Task.FromResult<string?>(stored));
        return draft;
    }

    /// <summary>A keystroke in a box that is showing the current page.</summary>
    private static bool Type(SourceDraft draft, string boxText)
    {
        draft.Shown(draft.Generation);
        return draft.Edit(draft.Generation, boxText);
    }

    private static string Novel(int chapters, int paragraphs = 100) => string.Concat(
        Enumerable.Range(1, chapters).Select(c =>
            $"Chapter {c}\n\n" + string.Concat(Enumerable.Range(1, paragraphs)
                .Select(p => $"Paragraph {p} of chapter {c}, with enough words to fill some space on the page.\n\n"))));

    // The reported bug: typed text lived only in a ref while the box re-rendered from stale state.
    [Fact]
    public async Task TypedText_IsWhatTheBoxShows_AndWhatIsSaved()
    {
        var draft = await Loaded("");

        Type(draft, "Hello");
        Type(draft, "Hello world");

        Assert.Equal("Hello world", draft.PageText);
        Assert.Equal("Hello world", draft.FullText);
        string? written = null;
        Assert.Equal(SourceSaveOutcome.Saved, await draft.SaveAsync(t => { written = t; return Task.CompletedTask; }));
        Assert.Equal("Hello world", written);
    }

    // A TextBox cuts its text to line one until AcceptsReturn is set, and reports that.
    [Fact]
    public async Task ChangesFromABoxStillBeingSetUp_DoNotCutTheTextToOneLine()
    {
        var draft = await Loaded("line one\nline two");

        draft.Edit(draft.Generation, "line one");

        Assert.Equal("line one\nline two", draft.FullText);
        Assert.False(draft.IsDirty);
        Type(draft, "line one\rline two\rline three");
        Assert.Equal("line one\nline two\nline three", draft.FullText);
    }

    [Fact]
    public async Task Save_WithoutEdits_DoesNotTouchTheStore()
    {
        var draft = await Loaded("stored");

        var outcome = await draft.SaveAsync(_ => throw new InvalidOperationException("must not write"));

        Assert.Equal(SourceSaveOutcome.Unchanged, outcome);
    }

    [Fact]
    public async Task Save_NeverReplacesStoredTextWithBlank()
    {
        var draft = await Loaded("stored");
        Type(draft, "  \r");

        var outcome = await draft.SaveAsync(_ => throw new InvalidOperationException("must not write"));

        Assert.Equal(SourceSaveOutcome.RefusedEmpty, outcome);
    }

    [Fact]
    public void BeforeLoad_EditsAreIgnored()
    {
        var draft = SourceDraft.For(Guid.NewGuid().ToString(), 1);

        Type(draft, "typed too early");

        Assert.Equal("", draft.FullText);
        Assert.False(draft.IsDirty);
    }

    [Fact]
    public async Task Reload_KeepsUnsavedEdits()
    {
        var draft = await Loaded("old");
        Type(draft, "new");

        await draft.ReloadAsync(() => Task.FromResult<string?>("old"));

        Assert.Equal("new", draft.FullText);
    }

    [Fact]
    public async Task FailedSave_StaysDirty()
    {
        var draft = await Loaded("old");
        Type(draft, "new");

        await Assert.ThrowsAsync<IOException>(() => draft.SaveAsync(_ => throw new IOException()));

        Assert.True(draft.IsDirty);
        Assert.Equal("new", draft.FullText);
    }

    [Fact]
    public async Task EditDuringSave_IsNotMarkedSaved()
    {
        var draft = await Loaded("");
        Type(draft, "one");
        var release = new TaskCompletionSource();
        var save = draft.SaveAsync(_ => release.Task);

        Type(draft, "one two");
        release.SetResult();
        await save;

        Assert.True(draft.IsDirty);
    }

    [Fact]
    public async Task EditFromABoxShowingAnotherPage_IsIgnored()
    {
        var text = Novel(3);
        var draft = await Loaded(text);
        var stale = draft.Generation;
        draft.GoToPage(1);

        draft.Edit(stale, "text of the page that is gone");

        Assert.Equal(text, draft.FullText);
        Assert.False(draft.IsDirty);
    }

    [Fact]
    public async Task LargeNovel_IsPagedLosslessly_AndEveryPageIsEditable()
    {
        var text = Novel(20);
        Assert.True(text.Length > 100_000);
        var draft = await Loaded(text);

        var pages = new List<string>();
        for (var i = 0; i < draft.PageCount; i++)
        {
            draft.GoToPage(i);
            Assert.True(draft.PageText.Length <= SourceDraft.MaxPageChars);
            pages.Add(draft.PageText);
        }
        Assert.Equal(text, string.Concat(pages));
        Assert.Equal(20, draft.ChapterCount);

        draft.GoToChapter(7);
        Assert.StartsWith("Chapter 8", draft.PageText);
        var before = draft.PageText;
        Type(draft, before.Replace("\n", "\r") + "Added.");
        Assert.Equal(text.Replace(before, before + "Added."), draft.FullText);
    }

    [Fact]
    public async Task PasteBeyondThePageLimit_Repaginates_WithoutLosingText()
    {
        var draft = await Loaded("");
        var pasted = Novel(5);

        Assert.True(Type(draft, pasted));

        Assert.Equal(pasted, draft.FullText);
        Assert.True(draft.PageCount > 1);
        Assert.True(draft.PageText.Length <= SourceDraft.MaxPageChars);
    }

    [Fact]
    public async Task Replace_RejectsEmptyImport()
    {
        var draft = await Loaded("stored");

        Assert.Throws<InvalidDataException>(() => draft.Replace("  "));
        Assert.Equal("stored", draft.FullText);
    }

    [Fact]
    public void For_ReturnsTheSameDraft_PerStoreAndProject()
    {
        Assert.Same(SourceDraft.For("a.db", 1), SourceDraft.For("a.db", 1));
        Assert.NotSame(SourceDraft.For("a.db", 1), SourceDraft.For("b.db", 1));
    }

    [Theory]
    [InlineData("")]
    [InlineData("no headings at all")]
    [InlineData("Contents\nChapter 1\nChapter 2\n\nChapter 1\nText.\nChapter 2\nMore.")]
    [InlineData("Preface\nx\n\fA Quiet Morning\ny\n")]
    public void Chapters_AreLossless(string text)
    {
        var chapters = BookChapters.Split(text);

        Assert.Equal(text, string.Concat(chapters.Select(c => c.Slice(text))));
    }

    [Fact]
    public void Chapters_DoNotTreatATableOfContentsAsChapters()
    {
        var chapters = BookChapters.Split("Chapter 1\nChapter 2\n\nChapter 1\nText.\nChapter 2\nMore.\n\fA Quiet Morning\nz");

        Assert.Equal(["Chapter 1", "Chapter 2", "A Quiet Morning"], chapters.Select(c => c.Title));
    }
}
