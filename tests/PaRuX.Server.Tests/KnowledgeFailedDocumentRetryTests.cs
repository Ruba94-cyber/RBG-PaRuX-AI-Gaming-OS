using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeFailedDocumentRetryTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-knowledge-failed-retry-");

    [Fact]
    public async Task Repaired_docx_with_preserved_size_and_timestamp_is_indexed_on_the_next_scan()
    {
        string docs = _root.CreateSubdirectory("docs").FullName;
        string path = Path.Combine(docs, "work-notes.docx");
        using (var document = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
        {
            var part = document.AddMainDocumentPart();
            part.Document = new Document(new Body(new Paragraph(new Run(new Text(
                "retrieddocumentmarker is searchable once the synthetic file is repaired.")))));
        }
        byte[] repaired = File.ReadAllBytes(path);
        File.WriteAllBytes(path, new byte[repaired.Length]); // ordinary incomplete/sync placeholder, not a package
        DateTime observed = File.GetLastWriteTimeUtc(path);
        using var index = new KnowledgeIndex(Path.Combine(_root.FullName, "index.db"));
        Assert.Equal(1, (await index.IndexFolderAsync("s1", docs)).Failed);
        Assert.Empty(index.Search("retrieddocumentmarker", KnowledgeSearchMode.Lexical));
        Assert.Single(index.Problems("s1"), item => item.Kind == "failed");

        File.WriteAllBytes(path, repaired);
        File.SetLastWriteTimeUtc(path, observed);
        Assert.Equal(observed, File.GetLastWriteTimeUtc(path));
        var retry = await index.IndexFolderAsync("s1", docs);
        Assert.Equal(1, retry.Indexed);
        Assert.Equal(0, retry.Unchanged);
        Assert.Empty(index.Problems("s1"));
        Assert.Contains(index.Search("retrieddocumentmarker", KnowledgeSearchMode.Lexical),
            hit => hit.FilePath == path && hit.Text.Contains("retrieddocumentmarker", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Persistent_decode_failure_stays_visible_on_retry_and_after_a_same_byte_rename()
    {
        string docs = _root.CreateSubdirectory("docs").FullName;
        string path = Path.Combine(docs, "incomplete.docx");
        File.WriteAllText(path, "ordinary non-Office placeholder");
        using var index = new KnowledgeIndex(Path.Combine(_root.FullName, "index.db"));

        Assert.Equal(1, (await index.IndexFolderAsync("s1", docs)).Failed);
        var unchangedBytes = await index.IndexFolderAsync("s1", docs);
        Assert.Equal(1, unchangedBytes.Failed);
        Assert.Equal(0, unchangedBytes.Unchanged);
        Assert.Single(index.Problems("s1"), item => item.Kind == "failed");

        File.Move(path, Path.Combine(docs, "still-incomplete.docx"));
        var moved = await index.IndexFolderAsync("s1", docs);
        Assert.Equal(1, moved.Failed);
        Assert.Equal(0, moved.Renamed);
        var failure = Assert.Single(index.Problems("s1"), item => item.Kind == "failed");
        Assert.Equal("still-incomplete.docx", failure.RelativePath);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _root.Delete(recursive: true);
    }
}
