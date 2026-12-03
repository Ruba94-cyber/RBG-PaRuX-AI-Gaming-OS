using System.Collections;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ClassicPptxRagMigrationTests
{
    [Fact]
    public async Task Withheld_classic_presentation_keeps_physical_rows_until_successful_rescan()
    {
        string root = Directory.CreateTempSubdirectory("parux-classic-ppt-rag-").FullName;
        try
        {
            string library = Directory.CreateDirectory(Path.Combine(root, "library")).FullName;
            string database = Path.Combine(root, "database");
            string deck = Path.Combine(library, "events.PPTX");
            string neighbor = Path.Combine(library, "ordinary.txt");
            ClassicPptxLiveSlideTests.WriteDeck(deck);
            File.WriteAllText(neighbor, "ordinaryneighbor is searchable.");
            byte[] original = File.ReadAllBytes(deck);
            DateTime timestamp = File.GetLastWriteTimeUtc(deck);

            RagStore CreateStore() => new(new EmbeddingService(Path.Combine(root, "empty-embedding")), null, database);
            var prior = CreateStore();
            var source = prior.AddSource(library);
            await prior.IndexSourceAsync(source.Id, library, null, CancellationToken.None);

            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(database, "rag.db"), Pooling = false
            }.ToString());
            db.Open();
            string legacySha = Convert.ToHexString(SHA256.HashData(original));
            Execute(db, "UPDATE rag_documents SET checksum=$value WHERE file_path=$path;", deck, legacySha);
            Execute(db, "UPDATE rag_chunks SET content=$value WHERE document_id=(SELECT id FROM rag_documents WHERE file_path=$path);",
                deck, "privateagenda planning; communitycalendar public schedule");
            string oldId = (string)Scalar(db, "SELECT c.id FROM rag_chunks c JOIN rag_documents d ON c.document_id=d.id WHERE d.file_path=$path;", deck)!;
            string neighborId = (string)Scalar(db, "SELECT c.id FROM rag_chunks c JOIN rag_documents d ON c.document_id=d.id WHERE d.file_path=$path;", neighbor)!;

            var upgraded = CreateStore();
            Assert.Empty(upgraded.Retrieve("privateagenda"));
            Assert.Contains(upgraded.Retrieve("ordinaryneighbor"), item => item.FilePath == neighbor);
            Assert.DoesNotContain(upgraded.GetEvaluationCorpus().Chunks, item => item.FilePath == deck);
            Assert.DoesNotContain(upgraded.GetEvaluationDocuments(), item => item.FilePath == deck);
            Assert.Empty(Hydrate(upgraded, "LoadEnabledRowsByIds", new HashSet<string> { oldId }));
            Assert.Empty(Hydrate(upgraded, "LoadEnabledRowsByIdsForProvider", new HashSet<string> { oldId }, upgraded.EmbeddingIdentity));
            Assert.Equal(legacySha, Scalar(db, "SELECT checksum FROM rag_documents WHERE file_path=$path;", deck));
            Assert.Contains("privateagenda", (string)Scalar(db, "SELECT c.content FROM rag_chunks c JOIN rag_documents d ON c.document_id=d.id WHERE d.file_path=$path;", deck)!);

            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => upgraded.IndexSourceAsync(source.Id, library, null, cancel.Token));
            Assert.Equal(legacySha, Scalar(db, "SELECT checksum FROM rag_documents WHERE file_path=$path;", deck));

            // An ordinary incomplete copy must not overwrite or re-admit the old extracted data.
            File.WriteAllBytes(deck, []);
            await upgraded.IndexSourceAsync(source.Id, library, null, CancellationToken.None);
            Assert.Equal(legacySha, Scalar(db, "SELECT checksum FROM rag_documents WHERE file_path=$path;", deck));
            Assert.Empty(upgraded.Retrieve("privateagenda"));
            File.WriteAllBytes(deck, original);
            File.SetLastWriteTimeUtc(deck, timestamp);

            await upgraded.IndexSourceAsync(source.Id, library, null, CancellationToken.None);
            string refreshedId = (string)Scalar(db, "SELECT c.id FROM rag_chunks c JOIN rag_documents d ON c.document_id=d.id WHERE d.file_path=$path;", deck)!;
            Assert.NotEqual(oldId, refreshedId);
            Assert.Equal("pptx-live-slides-v1:" + legacySha, Scalar(db, "SELECT checksum FROM rag_documents WHERE file_path=$path;", deck));
            Assert.DoesNotContain(upgraded.GetEvaluationCorpus().Chunks, item => item.Content.Contains("privateagenda", StringComparison.Ordinal));
            Assert.Contains(upgraded.Retrieve("communitycalendar"), item => item.FilePath == deck);
            Assert.Equal(neighborId, Scalar(db, "SELECT c.id FROM rag_chunks c JOIN rag_documents d ON c.document_id=d.id WHERE d.file_path=$path;", neighbor));
            Assert.Equal(original, File.ReadAllBytes(deck));
            Assert.Equal(timestamp, File.GetLastWriteTimeUtc(deck));
            await upgraded.IndexSourceAsync(source.Id, library, null, CancellationToken.None);
            Assert.Equal(refreshedId, Scalar(db, "SELECT c.id FROM rag_chunks c JOIN rag_documents d ON c.document_id=d.id WHERE d.file_path=$path;", deck));
            SqliteConnection.ClearAllPools();
        }
        finally { SqliteConnection.ClearAllPools(); Directory.Delete(root, recursive: true); }
    }

    // Hydration is the final ANN read, exercised with a stale candidate ID without any real embedding provider.
    private static IEnumerable Hydrate(RagStore store, string method, params object[] arguments) =>
        (IEnumerable)typeof(RagStore).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(store, arguments)!;

    private static object? Scalar(SqliteConnection db, string sql, string path)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$path", path);
        return cmd.ExecuteScalar();
    }

    private static void Execute(SqliteConnection db, string sql, string path, string value)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$path", path);
        cmd.Parameters.AddWithValue("$value", value);
        Assert.Equal(1, cmd.ExecuteNonQuery());
    }
}
