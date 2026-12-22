using System.Security.Cryptography;
using System.Text;
using DocumentFormat.OpenXml.Packaging;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WordRevisionProjectionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-word-revision-fixture-").FullName;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Standalone_word_readers_keep_current_revisions_and_omit_removed_text(bool structured)
    {
        string path = Path.Combine(_root, "sample.docx");
        WriteWord(path);
        string text;
        if (structured)
        {
            var result = StructuredDocumentExtractor.Extract(path);
            Assert.Equal(DocumentTier.Structured, result.Tier);
            Assert.Equal("Current heading", Assert.Single(result.Segments).Position.Heading);
            Assert.Contains("currentcell\tsecondcell", result.FullText);
            text = result.FullText;
        }
        else text = DocumentTextExtractor.Extract(path, default);
        Assert.Contains("currentbody keptinsertion movedhere", text);
        Assert.Contains("currentcell", text);
        Assert.Contains("secondcell", text);
        Assert.DoesNotContain("deletedword", text);
        Assert.DoesNotContain("movedaway", text);
        Assert.DoesNotContain("tabledeleted", text);
        Assert.DoesNotContain("explicitlyhidden", text);
        Assert.DoesNotContain("unknowntoggle", text);
        Assert.DoesNotContain("visibleinpastonly", text);
        Assert.Contains("visiblefalse", text);
        Assert.Contains("visibleafterpropertychange", text);
        Assert.Contains("beforealternateafteralternate", text);
        Assert.Contains("unrelatednamespace", text);
        Assert.DoesNotContain("choiceonly", text);
        Assert.DoesNotContain("fallbackonly", text);
        Assert.DoesNotContain("cellalternate", text);
    }

    [Theory]
    [InlineData("docx")]
    [InlineData("docx-current-revisions-v1")]
    [InlineData("docx-directly-visible-runs-v2")]
    [InlineData("docx-unresolved-alternates-omitted-v3")]
    [InlineData("docx-outline-levels-v4")]
    public async Task Structured_word_cache_withholds_old_revisions_until_explicit_successful_rescan(string earlierExtractor)
    {
        string sourceFolder = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        string path = Path.Combine(sourceFolder, "sample.DOCX");
        WriteWord(path);
        File.WriteAllText(Path.Combine(sourceFolder, "neighbor.txt"), "unrelated orchardneighbor");
        byte[] source = File.ReadAllBytes(path);
        string dbPath = Path.Combine(_root, "documents.db");
        long oldId;
        using (var seed = new KnowledgeIndex(dbPath))
        {
            await seed.IndexFolderAsync("fixture", sourceFolder);
            oldId = Assert.Single(seed.FindFiles("sample.DOCX", ["fixture"])).Id;
        }
        using var db = Open(dbPath);
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                DROP VIEW kn_searchable_files;
                CREATE VIEW kn_searchable_files AS SELECT * FROM kn_files;
                UPDATE kn_files SET extractor=$extractor WHERE id=$id;
                UPDATE kn_chunks SET text='deletedword movedaway explicitlyhidden currentbody choiceonly' WHERE file_id=$id;
                INSERT INTO kn_fts(kn_fts) VALUES('rebuild');
                INSERT INTO kn_tri(kn_tri) VALUES('rebuild');
                """;
            command.Parameters.AddWithValue("$id", oldId);
            command.Parameters.AddWithValue("$extractor", earlierExtractor);
            command.ExecuteNonQuery();
        }

        using var upgraded = new KnowledgeIndex(dbPath);
        Assert.Empty(upgraded.GetPassages(oldId));
        Assert.Empty(upgraded.Search("deletedword", KnowledgeSearchMode.Exact, sourceIds: ["fixture"]));
        Assert.Empty(upgraded.Search("choiceonly", KnowledgeSearchMode.Exact, sourceIds: ["fixture"]));
        Assert.NotEmpty(upgraded.Search("orchardneighbor", KnowledgeSearchMode.Lexical, sourceIds: ["fixture"]));
        Assert.Equal(oldId, Assert.Single(upgraded.FindFiles("sample.DOCX", ["fixture"])).Id);
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                upgraded.IndexFolderAsync("fixture", sourceFolder, ct: cancelled.Token));
        }
        Assert.Equal(earlierExtractor, Select(db, "SELECT extractor FROM kn_files WHERE id=$id;", oldId));
        Assert.Contains("deletedword", Assert.IsType<string>(Select(db, "SELECT text FROM kn_chunks WHERE file_id=$id;", oldId)));

        using (var constrained = new KnowledgeIndex(dbPath, new KnowledgeIndexOptions
               { Limits = new ExtractionLimits(MaxStructuredFileBytes: 1) }))
        {
            Assert.Equal(1, (await constrained.IndexFolderAsync("fixture", sourceFolder)).Failed);
            Assert.Empty(constrained.GetPassages(oldId));
            Assert.Equal(earlierExtractor, Select(db, "SELECT extractor FROM kn_files WHERE id=$id;", oldId));
        }

        Assert.Equal(1, (await upgraded.IndexFolderAsync("fixture", sourceFolder)).Indexed);
        var refreshed = Assert.Single(upgraded.FindFiles("sample.DOCX", ["fixture"]));
        Assert.Equal(path, refreshed.Path);
        Assert.Equal("docx-stored-table-controls-v6", Select(db, "SELECT extractor FROM kn_files WHERE id=$id;", refreshed.Id));
        Assert.Empty(upgraded.Search("deletedword", KnowledgeSearchMode.Exact, sourceIds: ["fixture"]));
        Assert.Empty(upgraded.Search("choiceonly", KnowledgeSearchMode.Exact, sourceIds: ["fixture"]));
        Assert.Empty(upgraded.Search("explicitlyhidden", KnowledgeSearchMode.Exact, sourceIds: ["fixture"]));
        Assert.Contains(upgraded.GetPassages(refreshed.Id),
            p => p.Position.Heading == "Current heading" && p.Text.Contains("movedhere", StringComparison.Ordinal));
        Assert.Equal(source, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("docx-current-revisions-v1:")]
    [InlineData("docx-directly-visible-runs-v2:")]
    public async Task Classic_word_cache_excludes_old_revisions_from_retrieval_and_evaluation_until_rescan(string earlierPrefix)
    {
        string source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        string folder = Path.Combine(_root, "cache");
        string path = Path.Combine(source, "sample.DOCX");
        string neighbor = Path.Combine(source, "neighbor.txt");
        WriteWord(path);
        File.WriteAllText(neighbor, "unrelated orchardneighbor");
        byte[] original = File.ReadAllBytes(path);
        string originalHash = Convert.ToHexString(SHA256.HashData(original));
        RagStore NewStore() => new(new EmbeddingService(Path.Combine(_root, "unused-model")), null, folder);
        var seed = NewStore();
        string sourceId = seed.AddSource(source).Id;
        await seed.IndexSourceAsync(sourceId, source, null, default);
        using var db = Open(Path.Combine(folder, "rag.db"));
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                UPDATE rag_documents SET checksum=$hash WHERE file_path=$path;
                UPDATE rag_chunks SET content='deletedword movedaway explicitlyhidden currentbody choiceonly' WHERE document_id=
                    (SELECT id FROM rag_documents WHERE file_path=$path);
                """;
            command.Parameters.AddWithValue("$hash", earlierPrefix + originalHash);
            command.Parameters.AddWithValue("$path", path);
            command.ExecuteNonQuery();
        }

        var upgraded = NewStore();
        Assert.Empty(upgraded.Retrieve("deletedword"));
        Assert.Empty(upgraded.Retrieve("choiceonly"));
        Assert.DoesNotContain(upgraded.GetEvaluationCorpus().Chunks, chunk => chunk.FilePath == path);
        Assert.DoesNotContain(upgraded.GetEvaluationDocuments(), document => document.FilePath == path);
        Assert.Contains(upgraded.Retrieve("orchardneighbor"), hit => hit.FilePath == neighbor);
        Assert.Equal(earlierPrefix + originalHash, Select(db, "SELECT checksum FROM rag_documents WHERE file_path=$id;", path));
        await upgraded.IndexSourceAsync(sourceId, source, null, default);
        Assert.Equal("docx-unresolved-alternates-omitted-v3:" + originalHash,
            Select(db, "SELECT checksum FROM rag_documents WHERE file_path=$id;", path));
        Assert.Empty(upgraded.Retrieve("deletedword"));
        Assert.Empty(upgraded.Retrieve("choiceonly"));
        Assert.Empty(upgraded.Retrieve("explicitlyhidden"));
        Assert.Contains(upgraded.Retrieve("movedhere"), hit => hit.FilePath == path);
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Classic_rag_indexes_current_macro_enabled_word_content_without_broadening_other_readers()
    {
        string source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        string folder = Path.Combine(_root, "cache");
        string path = Path.Combine(source, "sample.DOCM");
        WriteWord(path, macroEnabled: true);
        byte[] original = File.ReadAllBytes(path);
        string digest = Convert.ToHexString(SHA256.HashData(original));
        Assert.False(DocumentTextExtractor.CanExtract(path));
        Assert.Throws<InvalidDataException>(() => DocumentTextExtractor.Extract(path, default));

        RagStore NewStore() => new(new EmbeddingService(Path.Combine(_root, "unused-model")), null, folder);
        var seed = NewStore();
        string sourceId = seed.AddSource(source).Id;
        await seed.IndexSourceAsync(sourceId, source, null, default);
        Assert.Contains(seed.Retrieve("currentbody"), hit => hit.FilePath == path);
        Assert.Empty(seed.Retrieve("deletedword"));
        Assert.Empty(seed.Retrieve("explicitlyhidden"));
        Assert.Empty(seed.Retrieve("macrofixtureonly"));
        using var db = Open(Path.Combine(folder, "rag.db"));
        Assert.Equal("docx-unresolved-alternates-omitted-v3:" + digest,
            Select(db, "SELECT checksum FROM rag_documents WHERE file_path=$id;", path));
        using (var command = db.CreateCommand())
        {
            command.CommandText = """
                UPDATE rag_documents SET checksum=$hash WHERE file_path=$path;
                UPDATE rag_chunks SET content='stalehidden' WHERE document_id=
                    (SELECT id FROM rag_documents WHERE file_path=$path);
                """;
            command.Parameters.AddWithValue("$hash", digest);
            command.Parameters.AddWithValue("$path", path);
            command.ExecuteNonQuery();
        }

        var upgraded = NewStore();
        Assert.Empty(upgraded.Retrieve("stalehidden"));
        Assert.DoesNotContain(upgraded.GetEvaluationCorpus().Chunks, chunk => chunk.FilePath == path);
        await upgraded.IndexSourceAsync(sourceId, source, null, default);
        Assert.Contains(upgraded.Retrieve("movedhere"), hit => hit.FilePath == path);
        Assert.Empty(upgraded.Retrieve("stalehidden"));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    private static void WriteWord(string path, bool macroEnabled = false)
    {
        using var document = WordprocessingDocument.Create(path, macroEnabled
            ? DocumentFormat.OpenXml.WordprocessingDocumentType.MacroEnabledDocument
            : DocumentFormat.OpenXml.WordprocessingDocumentType.Document);
        var main = document.AddMainDocumentPart();
        if (macroEnabled)
        {
            var vba = main.AddNewPart<VbaProjectPart>();
            using var opaque = new MemoryStream(Encoding.UTF8.GetBytes("macrofixtureonly"));
            vba.FeedData(opaque);
        }
        using var source = new MemoryStream(Encoding.UTF8.GetBytes("""
            <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"
              xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006" xmlns:x="urn:inert-fixture">
              <w:body>
                <w:p><w:pPr><w:pStyle w:val="Heading1"/></w:pPr><w:r><w:t>Current heading</w:t></w:r></w:p>
                <w:p>
                  <w:r><w:t>currentbody</w:t></w:r>
                  <w:del w:id="1" w:author="Fixture"><w:r><w:delText> deletedword </w:delText></w:r></w:del>
                  <w:moveFrom w:id="2" w:author="Fixture"><w:r><w:t> movedaway </w:t></w:r></w:moveFrom>
                  <w:ins w:id="3" w:author="Fixture"><w:r><w:t xml:space="preserve"> keptinsertion</w:t></w:r></w:ins>
                  <w:moveTo w:id="4" w:author="Fixture"><w:r><w:t xml:space="preserve"> movedhere</w:t></w:r></w:moveTo>
                  <w:r><w:rPr><w:vanish/></w:rPr><w:t> explicitlyhidden </w:t></w:r>
                  <w:r><w:rPr><w:vanish w:val="invalid"/></w:rPr><w:t> unknowntoggle </w:t></w:r>
                  <w:r><w:rPr><w:vanish w:val="0"/></w:rPr><w:t xml:space="preserve"> visiblefalse </w:t></w:r>
                  <w:r><w:rPr><w:rPrChange w:id="7" w:author="Fixture"><w:rPr><w:vanish/></w:rPr></w:rPrChange></w:rPr><w:t> visibleafterpropertychange </w:t></w:r>
                  <w:ins w:id="8" w:author="Fixture"><w:r><w:rPr><w:vanish w:val="on"/></w:rPr><w:t> visibleinpastonly </w:t></w:r></w:ins>
                </w:p>
                <w:p><w:r><w:t>beforealternate</w:t></w:r><mc:AlternateContent>
                  <mc:Choice Requires="x"><w:r><w:t>choiceonly</w:t></w:r></mc:Choice>
                  <mc:Fallback><w:r><w:t>fallbackonly</w:t></w:r></mc:Fallback>
                </mc:AlternateContent><w:r><w:t>afteralternate</w:t></w:r>
                <x:AlternateContent><w:r><w:t>unrelatednamespace</w:t></w:r></x:AlternateContent></w:p>
                <w:tbl><w:tr>
                  <w:tc><w:p><w:r><w:t>currentcell</w:t></w:r><mc:AlternateContent>
                    <mc:Choice Requires="x"><w:r><w:t>cellalternate</w:t></w:r></mc:Choice>
                  </mc:AlternateContent><w:del w:id="5" w:author="Fixture"><w:r><w:delText>tabledeleted</w:delText></w:r></w:del></w:p></w:tc>
                  <w:tc><w:p><w:r><w:t>secondcell</w:t></w:r></w:p></w:tc>
                </w:tr></w:tbl>
              </w:body>
            </w:document>
            """));
        main.FeedData(source);
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static object? Select(SqliteConnection db, string sql, object id)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }
}
