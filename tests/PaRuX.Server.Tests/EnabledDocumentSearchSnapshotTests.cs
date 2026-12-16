using Microsoft.Data.Sqlite;
using PaRuX.Server;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class EnabledDocumentSearchSnapshotTests
{
    [Theory]
    [InlineData("disable")]
    [InlineData("disable-and-enable")]
    [InlineData("external-rebind")]
    [InlineData("add")]
    [InlineData("unrelated-write")]
    [InlineData("unchanged")]
    public async Task All_enabled_search_never_publishes_hits_from_a_retired_scope(string change)
    {
        var root = Directory.CreateTempSubdirectory("parux-enabled-document-search-");
        string ragDirectory = Path.Combine(root.FullName, "classic");
        string ragDatabase = Path.Combine(ragDirectory, "rag.db");
        string knowledgeDatabase = Path.Combine(root.FullName, "knowledge.db");
        try
        {
            var rag = new RagStore(new EmbeddingService(Path.Combine(root.FullName, "unused-model")), ragDirectory);
            string firstFolder = Directory.CreateDirectory(Path.Combine(root.FullName, "first")).FullName;
            string secondFolder = Directory.CreateDirectory(Path.Combine(root.FullName, "second")).FullName;
            string excludedFolder = Directory.CreateDirectory(Path.Combine(root.FullName, "excluded")).FullName;
            var first = rag.AddSource(firstFolder);
            var second = rag.AddSource(secondFolder);
            var excluded = rag.AddSource(excludedFolder);
            rag.SetSourceEnabled(excluded.Id, false);
            await File.WriteAllTextAsync(Path.Combine(firstFolder, "one.txt"), "Calibrate the synthetic spectrometer with a ceramic plate.");
            await File.WriteAllTextAsync(Path.Combine(secondFolder, "two.txt"), "The synthetic spectrometer uses a copper reference.");
            await File.WriteAllTextAsync(Path.Combine(excludedFolder, "excluded.txt"), "The excluded synthetic spectrometer uses glass.");

            int scoreCalls = 0, finishedWrites = 0;
            var reranker = new FixtureReranker(() =>
            {
                if (Interlocked.Increment(ref scoreCalls) != 1) return;
                // Write on a second task: this must not wait behind a registry lock held during inference.
                Task.Run(() =>
                {
                    if (change is "disable" or "disable-and-enable")
                    {
                        rag.SetSourceEnabled(first.Id, false);
                        if (change == "disable-and-enable") rag.SetSourceEnabled(first.Id, true);
                    }
                    else if (change == "external-rebind")
                    {
                        using var db = Open(ragDatabase);
                        using var command = db.CreateCommand();
                        command.CommandText = "UPDATE rag_sources SET folder_path=$path WHERE id=$id;";
                        command.Parameters.AddWithValue("$path", Path.Combine(root.FullName, "other"));
                        command.Parameters.AddWithValue("$id", first.Id);
                        command.ExecuteNonQuery();
                    }
                    else if (change == "add") rag.AddSource(Path.Combine(root.FullName, "new"));
                    else if (change == "unrelated-write")
                    {
                        using var db = Open(ragDatabase);
                        using var command = db.CreateCommand();
                        command.CommandText = "CREATE TABLE synthetic_unrelated (value INTEGER);";
                        command.ExecuteNonQuery();
                        rag.SetSourceEnabled(first.Id, true); // no-op must not retire the running search
                    }
                }).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                Interlocked.Increment(ref finishedWrites);
            });
            var index = new KnowledgeIndex(knowledgeDatabase, reranker: reranker) { GamingActive = () => false };
            using var service = new KnowledgeJobService(rag,
                new KnowledgeSettingsStore(Path.Combine(root.FullName, "settings.json")), index: index,
                ocr: new UnavailableOcrEngine("fixture"));
            await index.IndexFolderAsync(first.Id, firstFolder);
            await index.IndexFolderAsync(second.Id, secondFolder);
            await index.IndexFolderAsync(excluded.Id, excludedFolder);
            var hits = service.SearchEnabledSources("spectrometer", KnowledgeSearchMode.Auto, 10, default);
            Assert.Equal(1, scoreCalls);
            Assert.Equal(1, finishedWrites);
            if (change is "unchanged" or "unrelated-write")
            {
                Assert.NotNull(hits);
                Assert.Equal(new[] { "one.txt", "two.txt" }, hits.Select(hit => hit.FileName).OrderBy(name => name).ToArray());
            }
            else Assert.Null(hits);

            if (change == "disable")
            {
                var retried = service.SearchEnabledSources("spectrometer", KnowledgeSearchMode.Auto, 10, default);
                Assert.Equal("two.txt", Assert.Single(retried!).FileName);
            }
        }
        finally
        {
            SqlitePoolIsolation.ClearDatabasePools(ragDatabase);
            SqlitePoolIsolation.ClearDatabasePools(knowledgeDatabase);
            Directory.Delete(root.FullName, recursive: true);
        }
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private sealed class FixtureReranker(Action run) : IRetrievalRerankerProvider
    {
        public RetrievalRerankerIdentity Identity => new("synthetic", "offline-fixture", "1");
        public bool IsAvailable => true;
        public IReadOnlyList<float?> TryScoreBatch(string query, IReadOnlyList<string> documents)
        {
            run();
            return documents.Select(_ => (float?)1f).ToArray();
        }
    }
}
