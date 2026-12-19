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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_direct_spine_items_and_manifest_entries_can_publish_chapters(bool qualified)
    {
        string ns = qualified ? """xmlns="http://www.idpf.org/2007/opf" """ : "";
        string package = $"""
            <package {ns} xmlns:extra="urn:fixture:extensions" xmlns:dc="http://purl.org/dc/elements/1.1/">
              <metadata>
                <dc:title>Neutral field notes</dc:title>
                <extra:title>Unrelated title</extra:title>
                <extra:data><item id="external" href="external.xhtml"/><itemref idref="a"/></extra:data>
              </metadata>
              <manifest>
                <item id="a" href="a.xhtml"/>
                <extra:item id="a" href="external.xhtml"/>
                <item id="b" href="b.xhtml"/>
              </manifest>
              <spine>
                <extra:itemref idref="a"/>
                <itemref idref="external"/>
                <itemref idref="a"/>
                <itemref idref="b"/>
              </spine>
            </package>
            """;
        using var stream = Book(package, ("Text/a.xhtml", "<h1>Beacon</h1><p>Blue lens.</p>"),
            ("Text/b.xhtml", GoodChapter), ("Text/external.xhtml", "<p>Not in the reading order.</p>"));
        var doc = Read(stream);
        Assert.Equal(new[] { "metadata", "Chapter 2 > Beacon", "Chapter 3 > Verified heading" },
            doc.Segments.Select(segment => segment.Position.Heading));
        Assert.Contains("title: Neutral field notes", doc.FullText);
        Assert.DoesNotContain("Unrelated title", doc.FullText);
        Assert.DoesNotContain("Not in the reading order.", doc.FullText);
    }

    [Fact]
    public void An_extension_rootfile_cannot_choose_the_wrong_package()
    {
        const string xml = """
            <oc:container xmlns:oc="urn:oasis:names:tc:opendocument:xmlns:container" xmlns:x="urn:fixture">
              <x:rootfile full-path="Decoy/wrong.opf"/>
              <oc:rootfiles><oc:rootfile full-path="Text/book.opf"/></oc:rootfiles>
            </oc:container>
            """;
        using var stream = BookWithContainer(xml, Package("""<item id="a" href="a.xhtml"/>""", "a"),
            ("Decoy/wrong.opf", Package("""<item id="a" href="a.xhtml"/>""", "a")),
            ("Decoy/a.xhtml", "<h1>Wrong publication</h1>"), ("Text/a.xhtml", GoodChapter));
        var doc = Read(stream);
        Assert.DoesNotContain("Wrong publication", doc.FullText);
        Assert.Equal("Chapter 1 > Verified heading", Assert.Single(doc.Segments).Position.Heading);
    }

    [Theory]
    [InlineData("image/svg+xml")]
    [InlineData("application/pdf")]
    [InlineData("application/x-dtbook+xml")]
    [InlineData("")]
    public void Unsupported_declared_spine_media_cannot_be_indexed_as_html(string mediaType)
    {
        string package = Package($"""
            <item id="asset" href="asset.xhtml" media-type="{mediaType}"/>
            <item id="xhtml" href="chapter.xhtml" media-type="application/xhtml+xml"/>
            <item id="html" href="legacy.html" media-type="Text/HTML"/>
            """, "asset", "xhtml", "html");
        using var stream = Book(package, ("Text/asset.xhtml", "<p>Not attributable as chapter text.</p>"),
            ("Text/chapter.xhtml", GoodChapter), ("Text/legacy.html", "<h1>Legacy heading</h1><p>Legacy text.</p>"));

        var doc = Read(stream);

        Assert.DoesNotContain("Not attributable as chapter text.", doc.FullText);
        Assert.Equal(new[] { "Chapter 2 > Verified heading", "Chapter 3 > Legacy heading" },
            doc.Segments.Select(segment => segment.Position.Heading));
    }

    [Fact]
    public void Unsupported_spine_item_indexes_declared_html_fallback_at_original_slot()
    {
        string package = Package("""
            <item id="asset" href="asset.svg" media-type="image/svg+xml" fallback="intermediate"/>
            <item id="intermediate" href="media.bin" media-type="application/octet-stream" fallback="accessible"/>
            <item id="accessible" href="Accessible%20chapter.xhtml#source" media-type="application/xhtml+xml"/>
            <item id="b" href="b.xhtml" media-type="application/xhtml+xml" fallback="unused"/>
            <item id="unused" href="other.xhtml" media-type="application/xhtml+xml"/>
            """, "asset", "b");
        using var stream = Book(package, ("Text/asset.svg", "<p>Not the selected format.</p>"),
            ("Text/Accessible chapter.xhtml", "<h1>Accessible chapter</h1><p>Recoverable passage.</p>"),
            ("Text/b.xhtml", GoodChapter), ("Text/other.xhtml", "<p>Unneeded alternate.</p>"));

        var doc = Read(stream);

        Assert.Contains("Recoverable passage.", doc.FullText);
        Assert.DoesNotContain("Not the selected format", doc.FullText);
        Assert.DoesNotContain("Unneeded alternate", doc.FullText);
        Assert.Equal(new[] { "Chapter 1 > Accessible chapter", "Chapter 2 > Verified heading" },
            doc.Segments.Select(segment => segment.Position.Heading));
    }

    [Theory]
    [InlineData("""<item id="alternate" href="decoy.xhtml" media-type="image/svg+xml" fallback="asset"/>""")]
    [InlineData("""<item id="alternate" href="decoy.xhtml" media-type="image/svg+xml" fallback="alternate"/>""")]
    [InlineData("""<item id="alternate" href="decoy.xhtml"/>""")]
    [InlineData("""<item id="alternate" href="/decoy.xhtml" media-type="application/xhtml+xml"/>""")]
    [InlineData("""<item id="alternate" href="https://invalid.example/decoy.xhtml" media-type="application/xhtml+xml"/>""")]
    [InlineData("""<item id="alternate" href="decoy.xhtml" media-type="application/xhtml+xml"/><item id="alternate" href="other.xhtml"/>""")]
    public void Unusable_fallback_cannot_publish_or_shift_spine_positions(string alternative)
    {
        string package = Package($"""
            <item id="asset" href="asset.svg" media-type="image/svg+xml" fallback="alternate"/>
            {alternative}
            <item id="b" href="b.xhtml"/>
            """, "asset", "b");
        using var stream = Book(package, ("Text/decoy.xhtml", "<p>Unproven alternative.</p>"),
            ("Text/b.xhtml", GoodChapter));

        var doc = Read(stream);

        Assert.DoesNotContain("Unproven alternative", doc.FullText);
        Assert.Equal("Chapter 2 > Verified heading", Assert.Single(doc.Segments).Position.Heading);
    }

    [Fact]
    public void An_oversized_fallback_chain_does_not_consume_the_next_spine_slot()
    {
        string chain = string.Concat(Enumerable.Range(0, 40).Select(i =>
            $"""<item id="link{i}" href="foreign{i}.bin" media-type="application/octet-stream" fallback="link{i + 1}"/>"""));
        string package = Package($"""
            {chain}
            <item id="link40" href="late.xhtml" media-type="application/xhtml+xml"/>
            <item id="b" href="b.xhtml"/>
            """, "link0", "b");
        using var stream = Book(package, ("Text/late.xhtml", "<p>Over budget.</p>"), ("Text/b.xhtml", GoodChapter));

        Assert.Equal("Chapter 2 > Verified heading", Assert.Single(Read(stream).Segments).Position.Heading);
    }

    [Theory]
    [InlineData("<manifest/>")]
    [InlineData("<spine/>")]
    public void Duplicate_package_sections_are_refused_before_any_text_is_published(string duplicate)
    {
        string package = Package("""<item id="a" href="a.xhtml"/>""", "a")
            .Replace("</package>", duplicate + "</package>", StringComparison.Ordinal);
        using var stream = Book(package, ("Text/a.xhtml", GoodChapter));
        var sink = new ExtractionSink(ExtractionLimits.Default, CancellationToken.None);
        Assert.Throws<InvalidDataException>(() => new EpubExtractor().Read(stream, "book.epub", sink));
        Assert.Empty(sink.Build("book.epub", "epub").Segments);
    }

    [Fact]
    public void Bibliographic_metadata_and_chapters_keep_the_incoming_archive_citation()
    {
        string package = Package("""<item id="a" href="a.xhtml"/>""", "a")
            .Replace("<manifest>", "<metadata><title>Neutral field notes</title></metadata><manifest>", StringComparison.Ordinal);
        using var stream = Book(package, ("Text/a.xhtml", GoodChapter));
        var sink = new ExtractionSink(ExtractionLimits.Default, CancellationToken.None)
        {
            Prefix = "archive.zip!Notes/book.epub",
            ArchiveMemberPath = ["Notes/book.epub"]
        };
        var extractor = new EpubExtractor();
        extractor.Read(stream, "book.epub", sink);
        Assert.Equal("archive.zip!Notes/book.epub", sink.Prefix);
        var doc = sink.Build("book.epub", extractor.Name);
        Assert.Equal(new[] { "archive.zip!Notes/book.epub > metadata", "archive.zip!Notes/book.epub > Chapter 1 > Verified heading" },
            doc.Segments.Select(segment => segment.Position.Heading));
        Assert.All(doc.Segments, segment => Assert.Equal("Notes/book.epub", Assert.Single(segment.Position.ArchiveMemberPath)));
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

    private static MemoryStream Book(string manifest, params (string Path, string Content)[] chapters) =>
        BookWithContainer(Container, manifest, chapters);

    private static MemoryStream BookWithContainer(string container, string manifest,
        params (string Path, string Content)[] chapters)
    {
        var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var member in new[] { (Path: ContainerPath, Content: container), (Path: PackagePath, Content: manifest) }.Concat(chapters))
            {
                using var writer = new StreamWriter(zip.CreateEntry(member.Path).Open(), new UTF8Encoding(false));
                writer.Write(member.Content);
            }
        bytes.Position = 0;
        return bytes;
    }
}
