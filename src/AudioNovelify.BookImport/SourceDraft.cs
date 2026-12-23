using System.Collections.Concurrent;

namespace AudioNovelify.BookImport;

public enum SourceSaveOutcome
{
    /// <summary>Nothing was edited since the last load or save; the store was not touched.</summary>
    Unchanged,
    Saved,
    /// <summary>The draft is blank but the store holds text; the stored text was kept.</summary>
    RefusedEmpty,
}

/// <summary>
/// The single source of truth for one project's source text while it is being edited.
/// The editor TextBox shows one page of it; every keystroke goes into the draft, so a
/// re-render can only ever show the current text.
///
/// <see cref="Generation"/> identifies what the editor box is showing. It changes whenever
/// the page content is replaced (load, import, navigation, repagination), and edits from a
/// box built for an older generation are ignored.
///
/// Members other than the async ones must be called from one thread (the UI thread).
/// </summary>
public sealed class SourceDraft
{
    public const int MaxPageChars = 12_000;

    private static readonly ConcurrentDictionary<(string Store, int ProjectId), SourceDraft> Drafts = new();

    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<BookPage> _pages = [new BookPage(0, "")];
    private string? _fullText = "";
    private long _version;
    private long _savedVersion;
    private bool _storedHasText;
    private int _shownGeneration = -1;

    /// <summary>The draft for a project, shared across page remounts so edits survive navigation.</summary>
    public static SourceDraft For(string store, int projectId) =>
        Drafts.GetOrAdd((store, projectId), _ => new SourceDraft());

    public bool IsLoaded { get; private set; }
    public bool IsDirty => _version != _savedVersion;
    public int Generation { get; private set; }
    public int PageIndex { get; private set; }
    public int PageCount => _pages.Count;
    public string PageText => _pages[PageIndex].Text;
    public int ChapterIndex => _pages[PageIndex].ChapterIndex;
    public int ChapterCount => _pages[^1].ChapterIndex + 1;
    public string FullText => _fullText ??= string.Concat(_pages.Select(p => p.Text));
    public int Length => _pages.Sum(p => p.Text.Length);

    /// <summary>TextBox reports "\r" line ends; the draft always holds "\n".</summary>
    public static string Normalize(string? text) => (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n');

    /// <summary>
    /// The editor box now holds the whole page of this generation. Until then its changes are
    /// ignored: a box that is still being set up can report a cut-off copy of the text (a
    /// TextBox keeps only the first line while AcceptsReturn is still false).
    /// </summary>
    public void Shown(int generation) => _shownGeneration = generation;

    /// <summary>Takes a keystroke from the editor box. Returns true when the page view must be rebuilt.</summary>
    public bool Edit(int generation, string boxText)
    {
        if (!IsLoaded || generation != Generation || generation != _shownGeneration)
            return false;
        var text = Normalize(boxText);
        if (text == PageText)
            return false;

        _pages[PageIndex] = _pages[PageIndex] with { Text = text };
        _fullText = null;
        _version++;

        if (text.Length <= MaxPageChars)
            return false;
        SetText(FullText, PageStart(PageIndex));
        return true;
    }

    /// <summary>Replaces the whole text with new content (file import). Marks the draft dirty.</summary>
    public void Replace(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidDataException("The imported text is empty; the current text was kept.");
        SetText(Normalize(text), offset: 0);
        IsLoaded = true;
        _version++;
    }

    public void GoToPage(int index)
    {
        index = Math.Clamp(index, 0, _pages.Count - 1);
        // Edits may have added or removed headings, so re-split and land on the same spot.
        SetText(FullText, PageStart(index));
    }

    public void GoToChapter(int chapterIndex)
    {
        var page = _pages.FindIndex(p => p.ChapterIndex == chapterIndex);
        if (page >= 0)
            GoToPage(page);
    }

    /// <summary>
    /// Loads the stored text unless the draft holds unsaved edits, which always win.
    /// Waits for any save in flight so a stale read cannot replace newer text.
    /// </summary>
    public async Task ReloadAsync(Func<Task<string?>> read)
    {
        await _gate.WaitAsync();
        try
        {
            if (IsDirty)
                return;
            var stored = await read();
            if (IsDirty)
                return;
            var text = Normalize(stored);
            _storedHasText = !string.IsNullOrWhiteSpace(text);
            if (!IsLoaded || text != FullText)
                SetText(text, offset: 0);
            IsLoaded = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Writes the draft only when it was edited, one save at a time, and never replaces
    /// stored text with blank text.
    /// </summary>
    public async Task<SourceSaveOutcome> SaveAsync(Func<string, Task> write)
    {
        await _gate.WaitAsync();
        try
        {
            if (!IsDirty)
                return SourceSaveOutcome.Unchanged;
            var version = _version;
            var text = FullText;
            if (string.IsNullOrWhiteSpace(text) && _storedHasText)
                return SourceSaveOutcome.RefusedEmpty;
            await write(text);
            _savedVersion = version;
            _storedHasText = !string.IsNullOrWhiteSpace(text);
            return SourceSaveOutcome.Saved;
        }
        finally
        {
            _gate.Release();
        }
    }

    private int PageStart(int index) => _pages.Take(index).Sum(p => p.Text.Length);

    private void SetText(string text, int offset)
    {
        _pages = BookChapters.Paginate(text, MaxPageChars).ToList();
        _fullText = text;
        var index = 0;
        var end = _pages[0].Text.Length;
        while (end <= offset && index < _pages.Count - 1)
            end += _pages[++index].Text.Length;
        PageIndex = index;
        Generation++;
    }
}
