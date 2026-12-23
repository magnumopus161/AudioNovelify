using System.IO.Compression;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace AudioNovelify.BookImport.Tests;

public sealed class BookImporterTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bookimport-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Zip(string name, params (string Entry, string Content)[] entries)
    {
        var path = Path.Combine(_dir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entry, content) in entries)
        {
            using var writer = new StreamWriter(zip.CreateEntry(entry).Open());
            writer.Write(content);
        }
        return path;
    }

    [Fact]
    public async Task Txt_NormalizesLineEnds()
    {
        var path = Path.Combine(_dir, "a.txt");
        await File.WriteAllTextAsync(path, "one\r\ntwo\rthree");

        Assert.Equal("one\ntwo\nthree", await BookImporter.ImportAsync(path));
    }

    [Fact]
    public async Task Epub_ReadsSpineInOrder_AsChapters()
    {
        var path = Zip("a.epub",
            ("META-INF/container.xml",
                "<container xmlns='urn:oasis:names:tc:opendocument:xmlns:container'><rootfiles><rootfile full-path='OEBPS/book.opf'/></rootfiles></container>"),
            ("OEBPS/book.opf",
                "<package xmlns='http://www.idpf.org/2007/opf'><manifest>"
                + "<item id='b' href='text/two.xhtml'/><item id='a' href='text/one%20first.xhtml'/></manifest>"
                + "<spine><itemref idref='a'/><itemref idref='b'/></spine></package>"),
            ("OEBPS/text/two.xhtml", "<html><body><h1>The Night</h1><p>Second &amp; last&nbsp;page.</p></body></html>"),
            ("OEBPS/text/one first.xhtml",
                "<html><head><title>skip me</title><style>p{}</style></head><body><h1>The Morning</h1>\n<p>First\n <i>page</i>.</p></body></html>"));

        var text = await BookImporter.ImportAsync(path);

        Assert.Equal("\fThe Morning\n\nFirst page.\n\n\fThe Night\n\nSecond & last page.", text);
        Assert.Equal(["The Morning", "The Night"], BookChapters.Split(text).Select(c => c.Title));
    }

    [Fact]
    public async Task Docx_ReadsParagraphs_AndHeadingChapters()
    {
        const string w = "xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'";
        static string P(string text, string? style = null) =>
            "<w:p>" + (style is null ? "" : $"<w:pPr><w:pStyle w:val='{style}'/></w:pPr>")
            + $"<w:r><w:t xml:space='preserve'>{text}</w:t></w:r></w:p>";
        var path = Zip("a.docx", ("word/document.xml",
            $"<w:document {w}><w:body>{P("Dawn", "Heading1")}{P("She said, ")}{P("Dusk", "Heading1")}{P("The end.")}</w:body></w:document>"));

        var text = await BookImporter.ImportAsync(path);

        Assert.Equal("\fDawn\nShe said, \n\fDusk\nThe end.", text);
        Assert.Equal(["Dawn", "Dusk"], BookChapters.Split(text).Select(c => c.Title));
    }

    [Fact]
    public async Task Pdf_ReadsEveryPage()
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        foreach (var line in new[] { "First page line.", "Second page line." })
            builder.AddPage(PageSize.A4).AddText(line, 12, new PdfPoint(50, 700), font);
        var path = Path.Combine(_dir, "a.pdf");
        await File.WriteAllBytesAsync(path, builder.Build());

        var text = await BookImporter.ImportAsync(path);

        Assert.Equal("First page line.\n\nSecond page line.", text);
    }

    [Fact]
    public async Task EmptyOrUnsupportedFiles_Throw()
    {
        var empty = Path.Combine(_dir, "empty.txt");
        await File.WriteAllTextAsync(empty, " \n ");

        await Assert.ThrowsAsync<InvalidDataException>(() => BookImporter.ImportAsync(empty));
        await Assert.ThrowsAsync<NotSupportedException>(() => BookImporter.ImportAsync(Path.Combine(_dir, "a.mobi")));
    }
}
