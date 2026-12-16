using System.IO.Compression;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeSearchableVectorReadinessTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-vector-readiness-").FullName;
    private string Database => Path.Combine(_root, "index.db");

    [Theory]
    [InlineData("archive")]
    [InlineData("archive-visible-workbook-v2")]
    [InlineData("archive-typed-members-v3")]
    [InlineData("archive-visible-presentation-v4")]
    public async Task Withheld_vectors_do_not_advertise_semantic_readiness_but_visible_matching_vectors_do(string priorVersion)
    {
        string archiveSource = Directory.CreateDirectory(Path.Combine(_root, "archived")).FullName;
        string archive = Path.Combine(archiveSource, "lesson.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("note.txt").Open()))
            writer.Write("Ordinary archived gardening lesson.");

        var embedder = new FixedEmbedder("same");
        using var index = new KnowledgeIndex(Database, embedder: embedder);
        Assert.Equal(1, (await index.IndexFolderAsync("archived", archiveSource)).Indexed);
        Assert.True(index.HasCurrentVectors());

        using (var db = OpenDatabase())
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE kn_files SET extractor=$version WHERE source_id='archived'";
            cmd.Parameters.AddWithValue("$version", priorVersion);
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }

        long stored = RawVectorCountForArchive();
        Assert.True(stored > 0); // Not a test of an empty database.
        long beforeProbe = IndexRevision();
        Assert.False(index.HasCurrentVectors());
        Assert.Equal(0, index.EmbeddingState().Current);
        Assert.Equal(stored, RawVectorCountForArchive());
        Assert.Equal(beforeProbe, IndexRevision());

        string visibleSource = Directory.CreateDirectory(Path.Combine(_root, "visible")).FullName;
        File.WriteAllText(Path.Combine(visibleSource, "ordinary.txt"), "Current visible gardening notes.");
        Assert.Equal(1, (await index.IndexFolderAsync("visible", visibleSource)).Indexed);
        Assert.True(index.HasCurrentVectors());
        Assert.Equal(stored, RawVectorCountForArchive());

        using var wrongRevision = new KnowledgeIndex(Database, embedder: new FixedEmbedder("different"));
        Assert.False(wrongRevision.HasCurrentVectors());
        embedder.Available = false;
        Assert.False(index.HasCurrentVectors());
    }

    [Fact]
    public async Task Reembed_prices_real_file_name_headings_without_embedding_the_synthetic_filename()
    {
        string directory = Directory.CreateDirectory(Path.Combine(_root, "headings")).FullName;
        File.WriteAllText(Path.Combine(directory, "fixture.txt"), "A real heading's body: issue 77 contains a useful procedure.");
        var embedder = new FixedEmbedder("body");
        using var index = new KnowledgeIndex(Database, new KnowledgeIndexOptions { EmbedChunks = false }, embedder: embedder);
        Assert.Equal(1, (await index.IndexFolderAsync("fixture", directory)).Indexed);
        using (var db = OpenDatabase())
        {
            using var heading = db.CreateCommand();
            heading.CommandText = "UPDATE kn_chunks SET heading='file name' WHERE ord>0;";
            Assert.Equal(1, heading.ExecuteNonQuery());
        }

        Assert.False(index.HasCurrentVectors());
        Assert.Equal(1, index.CountMissingVectors());
        var result = await index.ReembedAsync(maxChunks: 8);
        Assert.Equal(1, result.Updated);
        Assert.True(index.HasCurrentVectors());
        Assert.Equal(1, index.EmbeddingState().Current);
        Assert.Equal(0, index.CountMissingVectors());

        using var exact = OpenDatabase();
        using var vectors = exact.CreateCommand();
        vectors.CommandText = "SELECT ord, embedding IS NOT NULL FROM kn_chunks ORDER BY ord;";
        using var reader = vectors.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(0, reader.GetInt64(0));
        Assert.False(reader.GetBoolean(1));
        Assert.True(reader.Read());
        Assert.Equal(1, reader.GetInt64(0));
        Assert.True(reader.GetBoolean(1));
        Assert.False(reader.Read());
    }

    private SqliteConnection OpenDatabase()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private long RawVectorCountForArchive()
    {
        using var db = OpenDatabase();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*) FROM kn_chunks k JOIN kn_files f ON f.id=k.file_id
            WHERE f.source_id='archived' AND k.embedding IS NOT NULL
            """;
        return (long)cmd.ExecuteScalar()!;
    }

    private long IndexRevision()
    {
        using var db = OpenDatabase();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT revision FROM kn_vector_revision WHERE id=1;";
        return (long)cmd.ExecuteScalar()!;
    }

    private sealed class FixedEmbedder(string revision) : IRetrievalEmbeddingProvider
    {
        public RetrievalEmbeddingIdentity Identity { get; } = new("fixture", "fixed", revision, 2);
        public bool Available { get; set; } = true;
        public bool IsAvailable => Available;
        public float RelevanceThreshold => 0.1f;
        public float[]? TryEmbed(string text) => [1f, 0f];
        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts) => texts.Select(TryEmbed).ToArray();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
