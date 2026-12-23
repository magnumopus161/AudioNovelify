using AudioNovelify.AnnotationStudio;

namespace AudioNovelify.BookImport;

/// <summary>A chapter as a slice of the source text. Slices are contiguous and lossless.</summary>
public sealed record BookChapter(int Index, string Title, int Start, int Length)
{
    public string Slice(string text) => text.Substring(Start, Length);
}

/// <summary>An editor page: a slice of one chapter small enough to lay out in a TextBox.</summary>
public sealed record BookPage(int ChapterIndex, string Text);

/// <summary>
/// Splits source text into chapters and editor pages. Concatenating the pieces always
/// gives back the input exactly.
/// </summary>
public static class BookChapters
{
    /// <summary>Importers put this before a chapter heading that has no "Chapter N" wording.</summary>
    public const char ChapterBreak = '\f';

    public const string UntitledTitle = "Opening";

    public static IReadOnlyList<BookChapter> Split(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var cuts = new List<(int Start, string Title)>();
        var start = 0;
        var title = "";
        var hasBody = false;
        for (var lineStart = 0; lineStart < text.Length;)
        {
            var newline = text.IndexOf('\n', lineStart);
            var next = newline < 0 ? text.Length : newline + 1;
            var line = text.AsSpan(lineStart, next - lineStart).TrimEnd("\r\n").ToString();
            if ((line.Length > 0 && line[0] == ChapterBreak) || NovelSectionSplitter.IsHeaderLine(line))
            {
                // A header with nothing under it (table of contents, "Part One" above
                // "Chapter 1") merges into the following chapter instead of standing alone.
                if (hasBody)
                {
                    cuts.Add((start, title));
                    start = lineStart;
                    hasBody = false;
                }
                title = line.Trim();
            }
            else if (!string.IsNullOrWhiteSpace(line))
            {
                hasBody = true;
            }
            lineStart = next;
        }
        cuts.Add((start, title));

        var chapters = new List<BookChapter>(cuts.Count);
        for (var i = 0; i < cuts.Count; i++)
        {
            var end = i + 1 < cuts.Count ? cuts[i + 1].Start : text.Length;
            var name = cuts[i].Title.Length == 0 ? UntitledTitle : cuts[i].Title;
            chapters.Add(new BookChapter(i, name, cuts[i].Start, end - cuts[i].Start));
        }
        return chapters;
    }

    public static IReadOnlyList<BookPage> Paginate(string text, int maxPageChars)
    {
        var pages = new List<BookPage>();
        foreach (var chapter in Split(text))
        {
            var position = chapter.Start;
            var end = chapter.Start + chapter.Length;
            do
            {
                var cut = end - position <= maxPageChars ? end : FindCut(text, position, maxPageChars);
                pages.Add(new BookPage(chapter.Index, text[position..cut]));
                position = cut;
            }
            while (position < end);
        }
        return pages;
    }

    /// <summary>Prefers a paragraph, then a line, then a word boundary in the back half of the window.</summary>
    private static int FindCut(string text, int start, int max)
    {
        var window = text.AsSpan(start, max);
        var floor = max / 2;
        var at = window.LastIndexOf("\n\n");
        if (at >= floor)
            return start + at + 2;
        at = window.LastIndexOf('\n');
        if (at >= floor)
            return start + at + 1;
        at = window.LastIndexOf(' ');
        if (at >= floor)
            return start + at + 1;
        // Never split a surrogate pair.
        return char.IsHighSurrogate(text[start + max - 1]) ? start + max - 1 : start + max;
    }
}
