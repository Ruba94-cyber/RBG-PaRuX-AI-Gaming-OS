using System.IO.Compression;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchiveLegacyPowerPointListingTests
{
    [Theory]
    [InlineData("zip", true)]
    [InlineData("independent-7z", true)]
    [InlineData("solid-7z", false)]
    public void Legacy_member_is_listed_without_opening_and_existing_7z_stop_policy_is_preserved(string container, bool continues)
    {
        var sink = new ExtractionSink(new ExtractionLimits(MaxCharacters: 4096), default);
        int cancellationBeforeDrain = 0;
        Action? cancelDrain = container == "solid-7z" ? () => cancellationBeforeDrain++ : null;
        ArchiveExtractor.ReadMembers("fixture", sink, visit =>
        {
            bool allowNext = visit(new ArchiveExtractor.Item("deck.PPT", 4000, 4000, false, false,
                () => throw new InvalidOperationException("The legacy member must not be opened."),
                cancelDrain, IndependentSevenZipMember: container == "independent-7z"));
            Assert.Equal(continues, allowNext);
        });

        ExtractedDocument document = sink.Build("fixture", ArchiveExtractor.CurrentName);
        Assert.Equal("deck.PPT", document.FullText);
        Assert.All(document.Segments, segment => Assert.True(segment.Position.ArchiveMemberPath.IsDefaultOrEmpty));
        Assert.DoesNotContain("separately verified", document.FullText);
        Assert.Contains("listed by name only", document.Note);
        Assert.Contains("separately verified .pptx copy", document.Note);
        Assert.Equal(0L, sink.ExpandedBytes);
        Assert.Equal(continues ? 0 : 1, cancellationBeforeDrain);
        Assert.Equal(!continues, document.Truncated);
    }

    [Fact]
    public async Task Ordinary_zip_indexes_neighbor_text_and_reports_legacy_limitation_only_through_index_problems()
    {
        string root = Path.Combine(Path.GetTempPath(), "parux-ppt-listing-" + Guid.NewGuid().ToString("N"));
        string documents = Directory.CreateDirectory(Path.Combine(root, "documents")).FullName;
        try
        {
            string package = Path.Combine(documents, "notes.zip");
            using (ZipArchive archive = ZipFile.Open(package, ZipArchiveMode.Create))
            {
                WriteMember(archive, "old-slides.ppt", "Inert opaque legacy member marker, not a PowerPoint binary.");
                WriteMember(archive, "member-notes.txt", "Visible neighborhood picnic notes.");
            }

            using var index = new KnowledgeIndex(Path.Combine(root, "knowledge.db"));
            await index.IndexFolderAsync("fixture source", documents);
            var problem = Assert.Single(index.Problems("fixture source"));
            Assert.Equal("partial", problem.Kind);
            Assert.Equal("notes.zip", problem.RelativePath);
            Assert.Contains("1 member was listed by name only", problem.Reason);
            Assert.Contains("separately verified .pptx copy", problem.Reason);

            var doc = StructuredDocumentExtractor.Extract(package);
            Assert.Contains("old-slides.ppt", doc.FullText);
            Assert.DoesNotContain(doc.Segments, part => part.Position.ArchiveMemberPath.Contains("old-slides.ppt"));
            Assert.Contains(doc.Segments, part => part.Position.ArchiveMemberPath.Contains("member-notes.txt")
                && part.Text.Contains("Visible neighborhood picnic notes.", StringComparison.Ordinal));
            var searchable = index.ScanChunks(["fixture source"], 20);
            Assert.Contains(searchable, hit => hit.Text.Contains("Visible neighborhood picnic notes.", StringComparison.Ordinal));
            Assert.DoesNotContain(searchable, hit => hit.Text.Contains("opaque legacy member marker", StringComparison.Ordinal)
                || hit.Text.Contains("separately verified", StringComparison.Ordinal));
            Assert.Equal(package, Assert.Single(Directory.EnumerateFileSystemEntries(documents)));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void WriteMember(ZipArchive archive, string name, string text)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name, CompressionLevel.NoCompression).Open());
        writer.Write(text);
    }
}
