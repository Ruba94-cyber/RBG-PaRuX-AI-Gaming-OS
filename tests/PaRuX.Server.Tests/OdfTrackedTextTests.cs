using System.IO.Compression;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OdfTrackedTextTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("odf-tracked-text-").FullName;

    [Theory]
    [InlineData(".odt", false, 80)]
    [InlineData(".ott", false, 80)]
    [InlineData(".ODT", true, 80)]
    [InlineData(".ott", true, 80)]
    [InlineData(".odt", false, 1000)]
    [InlineData(".ott", true, 1000)]
    public void Retrieval_has_the_current_amount_under_the_live_heading_not_the_deleted_revision(string extension, bool archived, int characterBudget)
    {
        string filename = "inventory" + extension;
        string path = Save(filename, """
            <revision:tracked-changes>
              <revision:changed-region xml:id="removed">
                <revision:deletion>
                  <office:change-info>
                    <dc:creator>Audit author</dc:creator><dc:date>2025-01-02T03:04:05</dc:date>
                    <text:p>Obsolete audit detail</text:p>
                  </office:change-info>
                  <text:h text:outline-level="1">Old inventory policy</text:h>
                  <text:p>Reorder point is 18 lamps.</text:p>
                </revision:deletion>
              </revision:changed-region>
              <revision:changed-region xml:id="added">
                <revision:insertion><office:change-info><dc:creator>Audit author</dc:creator></office:change-info></revision:insertion>
              </revision:changed-region>
            </revision:tracked-changes>
            <text:h text:outline-level="2">Current inventory policy</text:h>
            <text:p><text:change text:change-id="removed"/>Reorder point is <text:change-start text:change-id="added"/>24 lamps<text:change-end text:change-id="added"/>.</text:p>
            <text:p>Review monthly.</text:p>
            """);
        var extractor = new OpenDocumentExtractor();
        Assert.True(extractor.CanHandle(path));
        var limits = new ExtractionLimits(MaxCharacters: characterBudget);
        ExtractedDocument doc;
        if (archived)
        {
            // Exercise the same owned member-reader and citation inputs used by the archive walker.
            string outerPath = Path.Combine(_root, "snapshot.zip");
            using (var zip = ZipFile.Open(outerPath, ZipArchiveMode.Create))
                zip.CreateEntryFromFile(path, filename);
            using var outer = ZipFile.OpenRead(outerPath);
            using var bytes = new MemoryStream();
            using (var entry = outer.GetEntry(filename)!.Open()) entry.CopyTo(bytes);
            bytes.Position = 0;
            var sink = new ExtractionSink(limits, default)
            {
                Prefix = "snapshot.zip!" + filename,
                ArchiveMemberPath = [filename]
            };
            using var member = new ArchiveSourceLifetime(bytes);
            extractor.ReadOwned(member, filename, sink);
            doc = sink.Build(outerPath, extractor.Name);
        }
        else doc = extractor.Extract(path, limits, default);

        Assert.False(doc.Truncated);
        Assert.DoesNotContain("18 lamps", doc.FullText);
        Assert.DoesNotContain("Old inventory", doc.FullText);
        Assert.DoesNotContain("Obsolete audit", doc.FullText);
        Assert.DoesNotContain("Audit author", doc.FullText);
        var current = Assert.Single(doc.Segments);
        Assert.Contains("Reorder point is 24 lamps.", current.Text);
        Assert.Contains("Review monthly.", current.Text);
        Assert.Equal(archived ? "snapshot.zip!" + filename + " > Current inventory policy" : "Current inventory policy",
            current.Position.Heading);
        if (archived)
            Assert.Equal(filename, Assert.Single(current.Position.ArchiveMemberPath));
        else
            Assert.Empty(current.Position.ArchiveMemberPath);
    }

    [Fact]
    public void Empty_revision_log_does_not_skip_the_next_node_and_foreign_names_are_not_revision_logs()
    {
        string path = Save("inventory.odt", """
            <text:tracked-changes/>
            <text:p>Keep the next visible sentence.</text:p>
            <foreign:tracked-changes><text:p>Keep this visible sentence too.</text:p></foreign:tracked-changes>
            """);
        var doc = new OpenDocumentExtractor().Extract(path, ExtractionLimits.Default, default);
        Assert.Contains("Keep the next visible sentence.", doc.FullText);
        Assert.Contains("Keep this visible sentence too.", doc.FullText);
    }

    private string Save(string filename, string content)
    {
        string path = Path.Combine(_root, filename);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry("content.xml").Open());
        writer.Write($$"""
            <office:document-content xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
                xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0"
                xmlns:revision="urn:oasis:names:tc:opendocument:xmlns:text:1.0"
                xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:foreign="urn:fixture" office:version="1.3">
              <office:body><office:text>{{content}}</office:text></office:body>
            </office:document-content>
            """);
        return path;
    }

    public void Dispose() => Directory.Delete(_root, true);
}
