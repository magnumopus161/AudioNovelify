using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace AudioNovelify.BookImport;

/// <summary>Reads the plain text of a .txt, .epub, .docx or .pdf book.</summary>
public static partial class BookImporter
{
    public static Task<string> ImportAsync(string path, CancellationToken ct = default) =>
        Task.Run(() => Import(path, ct), ct);

    private static string Import(string path, CancellationToken ct)
    {
        var text = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".txt" or ".text" or ".md" => File.ReadAllText(path),
            ".epub" => ReadEpub(path, ct),
            ".docx" => ReadDocx(path, ct),
            ".pdf" => ReadPdf(path, ct),
            var other => throw new NotSupportedException(
                $"Unsupported file type '{other}'. Use .txt, .epub, .docx or .pdf."),
        };
        return string.IsNullOrWhiteSpace(text)
            ? throw new InvalidDataException($"No text could be read from {Path.GetFileName(path)}.")
            : SourceDraft.Normalize(text);
    }

    private static string ReadPdf(string path, CancellationToken ct)
    {
        using var document = PdfDocument.Open(path);
        var book = new StringBuilder();
        foreach (var page in document.GetPages())
        {
            ct.ThrowIfCancellationRequested();
            var text = ContentOrderTextExtractor.GetText(page).Trim();
            if (text.Length > 0)
                book.Append(text).Append("\n\n");
        }
        return book.ToString().TrimEnd();
    }

    private static string ReadDocx(string path, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(path);
        var document = LoadXml(zip, "word/document.xml");
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        XNamespace mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";

        var book = new StringBuilder();
        foreach (var paragraph in document.Descendants(w + "p"))
        {
            ct.ThrowIfCancellationRequested();
            if (paragraph.Ancestors(mc + "Fallback").Any())
                continue;

            var line = new StringBuilder();
            foreach (var node in paragraph.Descendants())
            {
                // Text boxes nest paragraphs; each is read on its own turn.
                if (node.Ancestors(w + "p").First() != paragraph)
                    continue;
                if (node.Name == w + "t")
                    line.Append(node.Value);
                else if (node.Name == w + "tab" && node.Parent?.Name == w + "r")
                    line.Append('\t');
                else if (node.Name == w + "br" || node.Name == w + "cr")
                    line.Append('\n');
            }

            var style = (string?)paragraph.Element(w + "pPr")?.Element(w + "pStyle")?.Attribute(w + "val");
            if (style is "Heading1" or "Title" && line.Length > 0)
                book.Append(BookChapters.ChapterBreak);
            book.Append(line).Append('\n');
        }
        return book.ToString().TrimEnd();
    }

    private static string ReadEpub(string path, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(path);
        var container = LoadXml(zip, "META-INF/container.xml");
        var opfPath = (string?)container.Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "rootfile")?.Attribute("full-path")
            ?? throw new InvalidDataException("EPUB container names no package document.");
        var opf = LoadXml(zip, opfPath);
        var root = opfPath[..(opfPath.LastIndexOf('/') + 1)];

        var manifest = opf.Descendants()
            .Where(e => e.Name.LocalName == "item" && e.Attribute("id") is not null)
            .ToDictionary(e => (string)e.Attribute("id")!);

        var book = new StringBuilder();
        foreach (var itemRef in opf.Descendants().Where(e => e.Name.LocalName == "itemref"))
        {
            ct.ThrowIfCancellationRequested();
            if (!manifest.TryGetValue((string?)itemRef.Attribute("idref") ?? "", out var item)
                || ((string?)item.Attribute("properties"))?.Contains("nav") == true)
                continue;

            var href = (string?)item.Attribute("href") ?? "";
            // Resolve "../" and URL escapes against the package folder.
            var resolved = new Uri(new Uri("http://book/" + root), href).AbsolutePath.TrimStart('/');
            var entry = zip.GetEntry(Uri.UnescapeDataString(resolved));
            if (entry is null)
                continue;

            using var reader = new StreamReader(entry.Open());
            var html = reader.ReadToEnd();
            var text = HtmlToText(html);
            if (text.Length == 0)
                continue;
            if (book.Length > 0)
                book.Append("\n\n");
            if (HeadingTag().IsMatch(html))
                book.Append(BookChapters.ChapterBreak);
            book.Append(text);
        }
        return book.ToString();
    }

    private static string HtmlToText(string html)
    {
        var text = HiddenElements().Replace(html, "");
        text = SourceWhitespace().Replace(text, " ");
        text = BlockTags().Replace(text, "\n");
        text = AnyTag().Replace(text, "");
        text = WebUtility.HtmlDecode(text).Replace('\u00A0', ' ');
        text = SpacesAroundNewline().Replace(text, "\n");
        return BlankRuns().Replace(text, "\n\n").Trim();
    }

    private static XDocument LoadXml(ZipArchive zip, string entryName)
    {
        var entry = zip.GetEntry(entryName)
            ?? throw new InvalidDataException($"Not a valid book file: '{entryName}' is missing.");
        using var stream = entry.Open();
        return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
    }

    [GeneratedRegex(@"<(head|script|style)\b[^>]*?(?<!/)>.*?</\1\s*>|<!--.*?-->", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HiddenElements();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SourceWhitespace();

    [GeneratedRegex(@"</?(p|div|h[1-6]|li|tr|br|hr|blockquote|section|article|table|ul|ol)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockTags();

    [GeneratedRegex(@"<h[12]\b", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingTag();

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex AnyTag();

    [GeneratedRegex(@"[ \t]*\n[ \t]*")]
    private static partial Regex SpacesAroundNewline();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankRuns();
}
