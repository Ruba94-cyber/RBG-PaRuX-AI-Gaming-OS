using System.IO.Compression;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ArchivedOpenDocumentCacheEligibilityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-archive-odf-cache-").FullName;

    [Theory]
    [InlineData(ArchiveExtractor.PriorSafeStoredLegacyName)]
    [InlineData(ArchiveExtractor.PriorSafeDeflatedLegacyName)]
    [InlineData(ArchiveExtractor.PriorSafeExpandedLegacyName)]
    [InlineData(ArchiveExtractor.PriorSafeUtf8LegacyName)]
    [InlineData(ArchiveExtractor.PriorDosLegacyName)]
    [InlineData(ArchiveExtractor.PriorWordRunsName)]
    public async Task Old_typed_member_is_withheld_until_successful_rescan_without_hiding_neighbor_archives(string prior)
    {
        string source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        string database = Path.Combine(_root, "index.db");
        string path = Path.Combine(source, "report.zip");
        string neighbor = Path.Combine(source, "neighbor.zip");

        using var odf = new MemoryStream();
        using (var document = new ZipArchive(odf, ZipArchiveMode.Create, leaveOpen: true))
        using (var body = new StreamWriter(document.CreateEntry("content.xml").Open()))
            body.Write("""
                <office:document-content xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
                  xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0">
                  <office:body><office:text><text:p>Verified orchardmember.</text:p></office:text></office:body>
                </office:document-content>
                """);
        using var nested = new MemoryStream();
        using (var inner = new ZipArchive(nested, ZipArchiveMode.Create, leaveOpen: true))
        using (Stream contents = inner.CreateEntry("notes/Révision.ODT").Open())
        {
            odf.Position = 0;
            odf.CopyTo(contents);
        }
        using (var outer = ZipFile.Open(path, ZipArchiveMode.Create))
        using (Stream contents = outer.CreateEntry("nested.zip").Open())
        {
            nested.Position = 0;
            nested.CopyTo(contents);
        }
        using (var ordinary = ZipFile.Open(neighbor, ZipArchiveMode.Create))
        using (var contents = new StreamWriter(ordinary.CreateEntry("name.odt.txt").Open()))
            contents.Write("Neighbor orchardneutral.");
        byte[] valid = File.ReadAllBytes(path);
        long id;
        using (var seed = new KnowledgeIndex(database))
        {
            Assert.Equal(2, (await seed.IndexFolderAsync("chosen", source)).Indexed);
            id = Assert.Single(seed.FindFiles("report.zip", ["chosen"])).Id;
            var hit = Assert.Single(seed.Search("orchardmember", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
            Assert.Equal(new[] { "nested.zip", "notes/Révision.ODT" }, hit.Position.ArchiveMemberPath.ToArray());
        }
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString()))
        {
            db.Open();
            using var seed = db.CreateCommand();
            seed.CommandText = "UPDATE kn_files SET extractor=$prior";
            seed.Parameters.AddWithValue("$prior", prior);
            Assert.Equal(2, seed.ExecuteNonQuery());
        }

        using (var held = new KnowledgeIndex(database, new KnowledgeIndexOptions
                   { Limits = new ExtractionLimits(MaxStructuredFileBytes: 1) }))
        {
            Assert.True(held.HasWithheldArchiveRows("chosen"));
            Assert.Empty(held.GetPassages(id));
            Assert.Single(held.Search("orchardneutral", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
            Assert.Equal(1, (await held.IndexFolderAsync("chosen", source)).Failed);
            Assert.True(held.HasWithheldArchiveRows("chosen"));
            Assert.Empty(held.Search("orchardmember", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
            Assert.Equal(valid, File.ReadAllBytes(path));
        }

        using var reopened = new KnowledgeIndex(database);
        Assert.Equal(1, (await reopened.IndexFolderAsync("chosen", source)).Indexed);
        Assert.False(reopened.HasWithheldArchiveRows("chosen"));
        var restored = Assert.Single(reopened.Search("orchardmember", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        Assert.Equal(path, restored.FilePath);
        Assert.Equal(new[] { "nested.zip", "notes/Révision.ODT" }, restored.Position.ArchiveMemberPath.ToArray());
        Assert.Single(reopened.Search("orchardneutral", KnowledgeSearchMode.Lexical, sourceIds: ["chosen"]));
        Assert.Equal(valid, File.ReadAllBytes(path));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }
}
