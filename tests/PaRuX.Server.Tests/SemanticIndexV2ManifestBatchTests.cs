using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SemanticIndexV2ManifestBatchTests
{
    [Fact]
    public void Full_and_incremental_manifest_upserts_are_bounded_and_cancel_atomically()
    {
        const int fileCount = 335, editedCount = 129, removed = 329, stable = 333;
        var fixture = Directory.CreateTempSubdirectory("parux-manifest-batch-");
        string state = Path.Combine(fixture.FullName, "state");
        string repo = Directory.CreateDirectory(Path.Combine(fixture.FullName, "repo")).FullName;
        string sibling = Directory.CreateDirectory(Path.Combine(fixture.FullName, "sibling")).FullName;
        string dbPath = Path.Combine(state, "semantic-index-v2.db");
        try
        {
            for (int i = 0; i < fileCount; i++) Write(repo, i, "Original");
            Write(sibling, stable, "Separate");
            var graph = new ContextGraphStore(state);
            var index = new RepoIndexService(graph)
            {
                GitHistoryEvidenceProviderForTest = _ => new Dictionary<string, (int CommitCount, long LastCommitUnix)>()
            };
            var service = new SemanticIndexV2Service(state, index);
            service.Register(new RegisterSemanticRepositoryRequest { Alias = "sibling", RepositoryRoot = sibling });
            service.Register(new RegisterSemanticRepositoryRequest { Alias = "example", RepositoryRoot = repo });
            Assert.True(Sync("sibling").FullRebuild);
            var batches = new List<int>();
            service.ManifestUpsertRowsForTests = batches.Add;
            Assert.True(Sync("example").FullRebuild);
            int[] initialBatches = batches.ToArray();
            Assert.Equal(fileCount, batches.Sum());

            string[] oldManifest = Manifest("example");
            string[] siblingManifest = Manifest("sibling");
            string oldSync = Assert.Single(Read("SELECT last_synced_utc FROM semantic_repositories WHERE alias=$alias;", "example"));
            Assert.Equal(Expected(repo), oldManifest);
            Assert.Equal(Expected(sibling), siblingManifest);
            string stableScope = RepoIndexService.RepoScope(repo) + Rel(stable);
            string stableFile = graph.GetEntityBySource("file", stableScope)!.Id;
            string[] stableSymbols = graph.ListEntitiesBySource("symbol", stableScope).Select(row => row.Id).ToArray();
            Assert.NotEmpty(stableSymbols);
            string manual = graph.CreateRelation(new CreateContextRelationRequest
            {
                FromEntityId = stableFile, ToEntityId = stableSymbols[0], RelationType = "RELATED_TO", Source = "manual"
            }).Id;

            for (int i = 0; i < editedCount; i++) Write(repo, i, "Changed");
            File.Delete(Path.Combine(repo, Rel(removed)));
            Write(repo, fileCount, "Added");
            using var stop = new CancellationTokenSource();
            batches.Clear();
            int staged = 0;
            service.ManifestUpsertRowsForTests = rows =>
            {
                batches.Add(rows);
                staged += rows;
                if (staged == editedCount + 1) stop.Cancel();
            };
            Assert.ThrowsAny<OperationCanceledException>(() => Sync("example", stop.Token));
            int[] interruptedBatches = batches.ToArray();
            Assert.Equal(editedCount + 1, staged);
            Assert.Equal(oldManifest, Manifest("example"));
            Assert.Equal(siblingManifest, Manifest("sibling"));
            Assert.Equal(oldSync, Assert.Single(Read("SELECT last_synced_utc FROM semantic_repositories WHERE alias=$alias;", "example")));
            Assert.Equal(Enumerable.Range(0, editedCount).Append(removed).Append(fileCount).Select(Rel).Order(StringComparer.Ordinal),
                Read("SELECT relative_path FROM semantic_pending WHERE alias=$alias ORDER BY relative_path;", "example"));

            batches.Clear();
            service.ManifestUpsertRowsForTests = batches.Add;
            SemanticRepositorySyncResult retried = Sync("example");
            Assert.False(retried.FullRebuild);
            Assert.Equal((editedCount, 1, 1, fileCount), (retried.ChangedFiles, retried.AddedFiles, retried.RemovedFiles, retried.IndexedFiles));
            int[] retryBatches = batches.ToArray();
            Assert.Equal(Expected(repo), Manifest("example"));
            Assert.Equal(siblingManifest, Manifest("sibling"));
            Assert.Empty(Read("SELECT relative_path FROM semantic_pending WHERE alias=$alias;", "example"));
            Assert.Equal(stableFile, graph.GetEntityBySource("file", stableScope)!.Id);
            Assert.Equal(stableSymbols, graph.ListEntitiesBySource("symbol", stableScope).Select(row => row.Id));
            Assert.Contains(graph.ExportSnapshot().Relations, relation => relation.Id == manual);
            string changedScope = RepoIndexService.RepoScope(repo) + Rel(0);
            Assert.Contains(graph.ListEntitiesBySource("symbol", changedScope), row => row.Name.Contains("Changed", StringComparison.Ordinal));
            Assert.DoesNotContain(graph.ListEntitiesBySource("symbol", changedScope), row => row.Name.Contains("Original", StringComparison.Ordinal));
            Assert.Null(graph.GetEntityBySource("file", RepoIndexService.RepoScope(repo) + Rel(removed)));
            batches.Clear();
            Assert.False(Sync("example").FullRebuild);
            Assert.Empty(batches);

            Assert.Equal([128, 128, 79], initialBatches);
            Assert.Equal([128, 2], interruptedBatches);
            Assert.Equal([128, 2], retryBatches);

            SemanticRepositorySyncResult Sync(string alias, CancellationToken ct = default) =>
                service.Sync(new SemanticIndexSyncRequest { Aliases = [alias] }, ct).Repositories.Single();

            string[] Manifest(string alias) =>
                Read("SELECT relative_path,length_bytes,last_write_ticks,sha256 FROM semantic_files WHERE alias=$alias ORDER BY relative_path;", alias);
        }
        finally
        {
            SqlitePoolIsolation.ClearDatabasePools(dbPath);
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(state, "context-graph.db"));
            fixture.Delete(recursive: true);
        }

        string[] Read(string sql, string alias)
        {
            using var db = new SqliteConnection("Data Source=" + dbPath);
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("$alias", alias);
            using var reader = command.ExecuteReader();
            var result = new List<string>();
            while (reader.Read()) result.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i))));
            return result.ToArray();
        }
    }

    private static string Rel(int index) => FormattableString.Invariant($"Source{index:D3}.cs");
    private static void Write(string directory, int index, string marker)
    {
        string path = Path.Combine(directory, Rel(index));
        File.WriteAllText(path, FormattableString.Invariant($"namespace Local; public class {marker}Type{index:D3} {{ }}"));
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(index));
    }

    private static string[] Expected(string root) => Directory.EnumerateFiles(root).Order(StringComparer.Ordinal).Select(path =>
    {
        var info = new FileInfo(path);
        string digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        return string.Join("|", Path.GetFileName(path), info.Length, info.LastWriteTimeUtc.Ticks, digest);
    }).ToArray();
}
