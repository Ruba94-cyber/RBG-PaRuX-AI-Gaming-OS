using System.IO.Compression;
using System.Text;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class EpubCitationFidelityTests
{
    private const string ContainerPath = "META-INF/container.xml";
    private const string PackagePath = "Text/book.opf";
    private const string Container = """<container><rootfiles><rootfile full-path="Text/book.opf"/></rootfiles></container>""";
    private const string GoodChapter = "<h1>Verified heading</h1><p>Verified chapter text.</p>";

    [Theory]
    [InlineData("Text/a.xhtml")]
    [InlineData("TEXT/A.XHTML")]
    public void Ambiguous_chapter_is_omitted_without_shifting_the_next_spine_position(string alias)
    {
        using var stream = Book(Package("""<item id="a" href="a.xhtml"/><item id="b" href="b.xhtml"/>""", "a", "b"),
            ("Text/a.xhtml", "<p>Not attributable one.</p>"), (alias, "<p>Not attributable two.</p>"),
            ("Text/b.xhtml", GoodChapter));
        var doc = Read(stream);

        Assert.DoesNotContain("Not attributable", doc.FullText);
        var retained = Assert.Single(doc.Segments);
        Assert.Equal("Chapter 2 > Verified heading", retained.Position.Heading);
        Assert.Equal("Verified heading\nVerified chapter text.", retained.Text);
    }

    [Theory]
    [InlineData("""<item id="a" href="different.xhtml"/>""")]
    [InlineData("""<item id="a"/>""")]
    public void Duplicate_manifest_id_cannot_keep_its_first_occurrence(string competing)
    {
        string package = Package($"""<item id="a" href="a.xhtml"/>{competing}<item id="b" href="b.xhtml"/>""", "a", "missing", "b");
        using var stream = Book(package, ("Text/a.xhtml", "<p>Not attributable.</p>"), ("Text/b.xhtml", GoodChapter));
        var doc = Read(stream);

        Assert.DoesNotContain("Not attributable", doc.FullText);
        Assert.Equal("Chapter 3 > Verified heading", Assert.Single(doc.Segments).Position.Heading);
    }

    [Theory]
    [InlineData("META-INF/CONTAINER.XML", Container)]
    [InlineData(PackagePath, "<package/>")]
    public void Ambiguous_root_metadata_cannot_publish_chapters(string path, string value)
    {
        using var stream = Book(Package("""<item id="a" href="a.xhtml"/>""", "a"),
            ("Text/a.xhtml", GoodChapter), (path, value));
        Assert.Throws<InvalidDataException>(() => Read(stream));
    }

    [Fact]
    public void A_unique_case_equivalent_path_still_yields_the_exact_spine_citation()
    {
        using var stream = Book(Package("""<item id="a" href="a.xhtml"/>""", "a"), ("TEXT/A.XHTML", GoodChapter));
        var doc = Read(stream);

        Assert.Equal("Chapter 1 > Verified heading", Assert.Single(doc.Segments).Position.Heading);
        Assert.Equal("Verified heading\nVerified chapter text.", doc.FullText);
    }

    private static ExtractedDocument Read(Stream bytes)
    {
        var sink = new ExtractionSink(ExtractionLimits.Default, CancellationToken.None);
        var extractor = new EpubExtractor();
        extractor.Read(bytes, "book.epub", sink);
        return sink.Build("book.epub", extractor.Name);
    }

    private static string Package(string manifest, params string[] spine) =>
        "<package><manifest>" + manifest + "</manifest><spine>" +
        string.Concat(spine.Select(id => $"""<itemref idref="{id}"/>""")) + "</spine></package>";

    private static MemoryStream Book(string manifest, params (string Path, string Content)[] chapters)
    {
        var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var member in new[] { (Path: ContainerPath, Content: Container), (Path: PackagePath, Content: manifest) }.Concat(chapters))
            {
                using var writer = new StreamWriter(zip.CreateEntry(member.Path).Open(), new UTF8Encoding(false));
                writer.Write(member.Content);
            }
        bytes.Position = 0;
        return bytes;
    }
}
