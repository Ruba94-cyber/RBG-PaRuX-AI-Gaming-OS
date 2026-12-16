using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SemanticIndexV2FileCancellationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-v2-file-cancel-" + Guid.NewGuid().ToString("N"));
    private string State => Path.Combine(_root, "state");
    private string Primary => Path.Combine(_root, "repo");
    private string Sibling => Path.Combine(_root, "repo-extra");

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Stop_after_dirty_projection_rolls_back_only_that_file_and_keeps_manifest_recoverable(int stopAt)
    {
        Write(Primary, "A.cs", "OriginalA");
        Write(Primary, "B.cs", "OriginalB");
        Write(Sibling, "S.cs", "StableSibling");
        var dirtySources = new List<string>();
        using var gaming = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, gaming.Token);
        bool armed = false;
        var graph = new ContextGraphStore(State)
        {
            BeforeFileProjectionCommitForTests = source =>
            {
                if (!armed) return;
                dirtySources.Add(source);
                if (dirtySources.Count != stopAt) return;
                armed = false;
                if (stopAt == 1) gaming.Cancel();
                else caller.Cancel();
            }
        };
        var index = new RepoIndexService(graph)
        {
            GitHistoryEvidenceProviderForTest = _ => new Dictionary<string, (int CommitCount, long LastCommitUnix)>()
        };
        var service = new SemanticIndexV2Service(State, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "root", RepositoryRoot = Primary });
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "sibling", RepositoryRoot = Sibling });
        Assert.True(Sync(service, "root").FullRebuild);
        Assert.True(Sync(service, "sibling").FullRebuild);

        string[] sources = [RepoIndexService.RepoScope(Primary) + "A.cs", RepoIndexService.RepoScope(Primary) + "B.cs"];
        string sibling = RepoIndexService.RepoScope(Sibling) + "S.cs";
        var before = sources.Append(sibling)
            .ToDictionary(source => source, source => SnapshotSource(graph, source), StringComparer.Ordinal);
        Assert.All(before.Values, value => Assert.NotEmpty(value));
        Assert.Contains(before[sources[0]], row => row.Contains("CONTAINS", StringComparison.Ordinal));
        Assert.Contains(before[sources[0]], row => row.Contains("OriginalA", StringComparison.Ordinal));
        Assert.Contains(before[sources[0]], row => row.StartsWith("topology|", StringComparison.Ordinal));
        Assert.Contains(before[sources[0]], row => row.StartsWith("calls|", StringComparison.Ordinal));
        string[] manifest = ReadRows("semantic-index-v2.db",
            "SELECT relative_path,length_bytes,last_write_ticks,sha256 FROM semantic_files WHERE alias=$value ORDER BY relative_path;", "root");
        string[] priorMarker = ReadRows("semantic-index-v2.db",
            "SELECT last_synced_utc FROM semantic_repositories WHERE alias=$value;", "root");

        Write(Primary, "A.cs", "EditedA");
        Write(Primary, "B.cs", "EditedB");
        armed = true;
        Assert.ThrowsAny<OperationCanceledException>(() => Sync(service, "root", linked.Token));
        Assert.True(linked.IsCancellationRequested);
        Assert.Equal(stopAt, dirtySources.Count);
        Assert.All(dirtySources, source => Assert.Contains(source, sources));
        string rolledBack = dirtySources[^1];
        Assert.Equal(before[rolledBack], SnapshotSource(graph, rolledBack));
        Assert.Equal(before[sibling], SnapshotSource(graph, sibling));
        if (stopAt == 1)
            Assert.All(sources, source => Assert.Equal(before[source], SnapshotSource(graph, source)));
        else
        {
            string committed = dirtySources[0];
            Assert.NotEqual(rolledBack, committed);
            Assert.Contains(SnapshotSource(graph, committed), row => row.Contains("Edited", StringComparison.Ordinal));
        }
        Assert.Equal(manifest, ReadRows("semantic-index-v2.db",
            "SELECT relative_path,length_bytes,last_write_ticks,sha256 FROM semantic_files WHERE alias=$value ORDER BY relative_path;", "root"));
        Assert.Equal(priorMarker, ReadRows("semantic-index-v2.db",
            "SELECT last_synced_utc FROM semantic_repositories WHERE alias=$value;", "root"));
        Assert.Equal(new[] { "A.cs", "B.cs" }, ReadRows("semantic-index-v2.db",
            "SELECT relative_path FROM semantic_pending WHERE alias=$value ORDER BY relative_path;", "root"));

        var retry = Sync(service, "root");
        Assert.False(retry.FullRebuild);
        Assert.Equal(2, retry.ChangedFiles);
        Assert.All(sources, source =>
        {
            var projected = SnapshotSource(graph, source);
            Assert.Contains(projected, row => row.Contains("Edited", StringComparison.Ordinal));
            Assert.DoesNotContain(projected, row => row.Contains("Original", StringComparison.Ordinal));
        });
        Assert.Equal(before[sibling], SnapshotSource(graph, sibling));
        Assert.Empty(ReadRows("semantic-index-v2.db",
            "SELECT relative_path FROM semantic_pending WHERE alias=$value;", "root"));
        Assert.Equal(0, Sync(service, "root").ChangedFiles);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Stop_at_removal_commit_preserves_that_projection_and_pending_until_explicit_retry(int stopAt)
    {
        Write(Primary, "A.cs", "DeletedA");
        Write(Primary, "B.cs", "ExcludedB");
        Write(Primary, "C.cs", "OriginalC");
        Write(Sibling, "S.cs", "StableSibling");
        using var gaming = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(caller.Token, gaming.Token);
        var dirtySources = new List<string>();
        bool armed = false;
        var graph = new ContextGraphStore(State)
        {
            BeforeFileDeletionCommitForTests = source =>
            {
                if (!armed) return;
                dirtySources.Add(source);
                if (dirtySources.Count != stopAt) return;
                armed = false;
                if (stopAt == 1) gaming.Cancel();
                else caller.Cancel();
            }
        };
        var index = new RepoIndexService(graph)
        {
            GitHistoryEvidenceProviderForTest = _ => new Dictionary<string, (int CommitCount, long LastCommitUnix)>()
        };
        var service = new SemanticIndexV2Service(State, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "root", RepositoryRoot = Primary });
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "sibling", RepositoryRoot = Sibling });
        Assert.True(Sync(service, "root").FullRebuild);
        Assert.True(Sync(service, "sibling").FullRebuild);

        string scope = RepoIndexService.RepoScope(Primary);
        string[] removedSources = [scope + "A.cs", scope + "B.cs"];
        string edited = scope + "C.cs";
        string sibling = RepoIndexService.RepoScope(Sibling) + "S.cs";
        var before = removedSources.Append(edited).Append(sibling).ToDictionary(source => source,
            source => SnapshotSource(graph, source), StringComparer.Ordinal);
        Assert.All(before.Values, value => Assert.NotEmpty(value));
        const string manifestSql = "SELECT relative_path,length_bytes,last_write_ticks,sha256 FROM semantic_files WHERE alias=$value ORDER BY relative_path;";
        const string pendingSql = "SELECT relative_path FROM semantic_pending WHERE alias=$value ORDER BY relative_path;";
        const string markerSql = "SELECT last_synced_utc FROM semantic_repositories WHERE alias=$value;";
        string[] manifest = ReadRows("semantic-index-v2.db", manifestSql, "root");
        string[] marker = ReadRows("semantic-index-v2.db", markerSql, "root");

        File.Delete(Path.Combine(Primary, "A.cs"));
        string excluded = Path.Combine(Primary, "B.cs");
        using (FileStream stream = File.OpenWrite(excluded))
            stream.SetLength(RepoIndexService.MaximumIndexedFileBytes + 1);
        Write(Primary, "C.cs", "EditedC");
        armed = true;
        Assert.ThrowsAny<OperationCanceledException>(() => Sync(service, "root", linked.Token));
        Assert.True(linked.IsCancellationRequested);
        Assert.Equal(stopAt, dirtySources.Count);
        Assert.All(dirtySources, source => Assert.Contains(source, removedSources));
        Assert.All(removedSources, source =>
        {
            if (stopAt == 2 && source == dirtySources[0]) Assert.Empty(SnapshotSource(graph, source));
            else Assert.Equal(before[source], SnapshotSource(graph, source));
        });
        string[] committedEdit = SnapshotSource(graph, edited);
        Assert.Contains(committedEdit, row => row.Contains("EditedC", StringComparison.Ordinal));
        Assert.Equal(before[sibling], SnapshotSource(graph, sibling));
        Assert.Equal(manifest, ReadRows("semantic-index-v2.db", manifestSql, "root"));
        Assert.Equal(marker, ReadRows("semantic-index-v2.db", markerSql, "root"));
        Assert.Equal(new[] { "A.cs", "B.cs", "C.cs" }, ReadRows("semantic-index-v2.db", pendingSql, "root"));

        var retry = Sync(service, "root");
        Assert.False(retry.FullRebuild);
        Assert.Equal(2, retry.RemovedFiles);
        Assert.All(removedSources, source => Assert.Empty(SnapshotSource(graph, source)));
        Assert.True(File.Exists(excluded));
        Assert.Equal(committedEdit, SnapshotSource(graph, edited));
        Assert.Equal(before[sibling], SnapshotSource(graph, sibling));
        Assert.Empty(ReadRows("semantic-index-v2.db", pendingSql, "root"));
        Assert.StartsWith("C.cs|", Assert.Single(ReadRows("semantic-index-v2.db", manifestSql, "root")));
    }

    [Theory]
    [InlineData("same-length")]
    [InlineData("missing")]
    [InlineData("oversized")]
    public void File_change_after_fingerprint_preserves_projection_and_pending_until_explicit_retry(string mutation)
    {
        const string file = "A.cs";
        Write(Primary, file, "Original");
        string path = Path.Combine(Primary, file);
        bool armed = false;
        var graph = new ContextGraphStore(State);
        var index = new RepoIndexService(graph)
        {
            GitHistoryEvidenceProviderForTest = _ => new Dictionary<string, (int CommitCount, long LastCommitUnix)>()
        };
        var service = new SemanticIndexV2Service(State, index)
        {
            BeforePublishForTests = () =>
            {
                if (!armed) return;
                armed = false;
                switch (mutation)
                {
                    case "same-length":
                        DateTime stamp = File.GetLastWriteTimeUtc(path);
                        long length = new FileInfo(path).Length;
                        Write(Primary, file, "EditedBB");
                        File.SetLastWriteTimeUtc(path, stamp);
                        Assert.Equal(length, new FileInfo(path).Length);
                        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
                        break;
                    case "missing":
                        File.Delete(path);
                        break;
                    default:
                        using (FileStream fs = File.OpenWrite(path))
                            fs.SetLength(RepoIndexService.MaximumIndexedFileBytes + 1);
                        break;
                }
            }
        };
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "root", RepositoryRoot = Primary });
        Assert.True(Sync(service, "root").FullRebuild);
        string source = RepoIndexService.RepoScope(Primary) + file;
        string[] before = SnapshotSource(graph, source);
        const string manifestSql = "SELECT relative_path,length_bytes,last_write_ticks,sha256 FROM semantic_files WHERE alias=$value;";
        const string pendingSql = "SELECT relative_path FROM semantic_pending WHERE alias=$value;";
        string[] priorManifest = ReadRows("semantic-index-v2.db", manifestSql, "root");
        Assert.Single(priorManifest);
        Assert.Contains(before, row => row.Contains("Original", StringComparison.Ordinal));

        Write(Primary, file, "EditedAA");
        armed = true;
        Assert.Contains("changed during indexing", Assert.Throws<IOException>(() => Sync(service, "root")).Message,
            StringComparison.Ordinal);
        Assert.Equal(before, SnapshotSource(graph, source));
        Assert.Equal(priorManifest, ReadRows("semantic-index-v2.db", manifestSql, "root"));
        Assert.Equal(new[] { file }, ReadRows("semantic-index-v2.db", pendingSql, "root"));

        Write(Primary, file, "EditedBB");
        var retry = Sync(service, "root");
        Assert.False(retry.FullRebuild);
        Assert.Equal(1, retry.ChangedFiles);
        string[] projected = SnapshotSource(graph, source);
        Assert.Contains(projected, row => row.Contains("EditedBB", StringComparison.Ordinal));
        Assert.DoesNotContain(projected, row => row.Contains("EditedAA", StringComparison.Ordinal));
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        Assert.Contains(projected, row => row.Contains(digest, StringComparison.Ordinal));
        Assert.EndsWith("|" + digest.ToLowerInvariant(), Assert.Single(ReadRows("semantic-index-v2.db", manifestSql, "root")));
        Assert.Empty(ReadRows("semantic-index-v2.db", pendingSql, "root"));
    }

    [Theory]
    [InlineData(false, "same-metadata")]
    [InlineData(true, "same-metadata")]
    [InlineData(false, "missing")]
    [InlineData(true, "oversized")]
    public void Full_projection_cannot_publish_a_manifest_for_different_file_bytes(bool rebuild, string mutation)
    {
        const string file = "A.cs";
        Write(Primary, file, "Original");
        string path = Path.Combine(Primary, file);
        bool armed = false;
        var graph = new ContextGraphStore(State);
        var index = new RepoIndexService(graph)
        {
            GitHistoryEvidenceProviderForTest = _ => new Dictionary<string, (int CommitCount, long LastCommitUnix)>()
        };
        var service = new SemanticIndexV2Service(State, index)
        {
            BeforePublishForTests = () =>
            {
                if (!armed) return;
                armed = false;
                DateTime stamp = File.GetLastWriteTimeUtc(path);
                long length = new FileInfo(path).Length;
                switch (mutation)
                {
                    case "same-metadata":
                        Write(Primary, file, "EditedBB");
                        File.SetLastWriteTimeUtc(path, stamp);
                        Assert.Equal(length, new FileInfo(path).Length);
                        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
                        break;
                    case "missing":
                        File.Delete(path);
                        break;
                    default:
                        using (FileStream stream = File.OpenWrite(path))
                            stream.SetLength(RepoIndexService.MaximumIndexedFileBytes + 1);
                        break;
                }
            }
        };
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "root", RepositoryRoot = Primary });
        if (rebuild) Assert.True(Sync(service, "root").FullRebuild);
        const string manifest = "SELECT relative_path,sha256 FROM semantic_files WHERE alias=$value;";
        const string marker = "SELECT last_synced_utc IS NULL FROM semantic_repositories WHERE alias=$value;";
        string[] oldManifest = ReadRows("semantic-index-v2.db", manifest, "root");

        armed = true;
        Assert.Contains("changed during indexing", Assert.Throws<IOException>(() =>
            service.Sync(new SemanticIndexSyncRequest { Aliases = ["root"], ForceFull = rebuild })).Message,
            StringComparison.Ordinal);
        Assert.Equal(oldManifest, ReadRows("semantic-index-v2.db", manifest, "root"));
        Assert.Equal("1", Assert.Single(ReadRows("semantic-index-v2.db", marker, "root")));

        if (mutation != "same-metadata") Write(Primary, file, "EditedBB");
        var retry = Assert.Single(service.Sync(new SemanticIndexSyncRequest { Aliases = ["root"] }).Repositories);
        Assert.True(retry.FullRebuild);
        string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        string[] projected = SnapshotSource(graph, RepoIndexService.RepoScope(Primary) + file);
        Assert.Contains(projected, row => row.Contains("EditedBB", StringComparison.Ordinal));
        Assert.Contains(projected, row => row.Contains(digest, StringComparison.Ordinal));
        Assert.Equal(file + "|" + digest.ToLowerInvariant(), Assert.Single(ReadRows("semantic-index-v2.db", manifest, "root")));
        Assert.Equal("0", Assert.Single(ReadRows("semantic-index-v2.db", marker, "root")));
    }

    [Fact]
    public void Verified_full_rebuild_keeps_empty_binary_and_named_fallback_files_indexed()
    {
        Directory.CreateDirectory(Primary);
        File.WriteAllBytes(Path.Combine(Primary, "Empty.cs"), []);
        File.WriteAllBytes(Path.Combine(Primary, "Binary.json"), [0xff, 0x00, 0xfe, 0x81]);
        File.WriteAllText(Path.Combine(Primary, "Makefile"), "all: nothing");
        File.WriteAllText(Path.Combine(Primary, "View.xaml"), "<Window />");
        var graph = new ContextGraphStore(State);
        var index = new RepoIndexService(graph)
        {
            GitHistoryEvidenceProviderForTest = _ => new Dictionary<string, (int CommitCount, long LastCommitUnix)>()
        };
        var service = new SemanticIndexV2Service(State, index);
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "root", RepositoryRoot = Primary });
        Assert.Equal(4, Sync(service, "root").IndexedFiles);
        Assert.Equal(4, Assert.Single(service.Sync(new SemanticIndexSyncRequest { Aliases = ["root"], ForceFull = true }).Repositories).IndexedFiles);
        string makefile = Path.Combine(Primary, "Makefile");
        DateTime sameStamp = File.GetLastWriteTimeUtc(makefile);
        File.WriteAllText(makefile, "all: example");
        File.SetLastWriteTimeUtc(makefile, sameStamp);
        Assert.True(Assert.Single(service.Sync(new SemanticIndexSyncRequest { Aliases = ["root"], ForceFull = true }).Repositories).FullRebuild);
        const string manifest = "SELECT sha256 FROM semantic_files WHERE alias=$value AND relative_path='Makefile';";
        string makeDigest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(makefile)));
        Assert.Equal(makeDigest.ToLowerInvariant(), Assert.Single(ReadRows("semantic-index-v2.db", manifest, "root")));
        foreach (string file in new[] { "Empty.cs", "Binary.json", "Makefile", "View.xaml" })
        {
            string digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(Primary, file))));
            Assert.Contains(SnapshotSource(graph, RepoIndexService.RepoScope(Primary) + file),
                row => row.Contains(digest, StringComparison.Ordinal));
        }
    }

    private string[] SnapshotSource(ContextGraphStore graph, string source)
    {
        var snapshot = graph.ExportSnapshot();
        return snapshot.Entities.Where(e => e.Source == source).OrderBy(e => e.Id, StringComparer.Ordinal)
            .Select(e => "entity|" + JsonSerializer.Serialize(e))
            .Concat(snapshot.Relations.Where(r => r.Source == source).OrderBy(r => r.Id, StringComparer.Ordinal)
                .Select(r => "relation|" + JsonSerializer.Serialize(r)))
            .Concat(ReadRows("context-graph.db",
                "SELECT entity_id,imports_json,calls_json FROM repo_topology_inputs WHERE source=$value;", source)
                .Select(row => "topology|" + row))
            .Concat(ReadRows("context-graph.db",
                "SELECT entity_id,call_name FROM repo_topology_call_refs WHERE source=$value ORDER BY call_name;", source)
                .Select(row => "calls|" + row))
            .ToArray();
    }

    private string[] ReadRows(string database, string sql, string value)
    {
        using var c = new SqliteConnection(SqlitePoolIsolation.BuildConnectionString(Path.Combine(State, database), SqliteOpenMode.ReadOnly));
        c.Open();
        using var command = c.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$value", value);
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
            rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i).ToString())));
        return rows.ToArray();
    }

    private static SemanticRepositorySyncResult Sync(SemanticIndexV2Service service, string alias, CancellationToken ct = default) =>
        Assert.Single(service.Sync(new SemanticIndexSyncRequest { Aliases = [alias], VerifyAllHashes = true }, ct).Repositories);

    private static void Write(string directory, string file, string symbol)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, file),
            "public sealed class Fixture\n{\n    public void Review() { " + symbol + "(); }\n    public void "
            + symbol + "() {}\n}\n");
    }

    public void Dispose()
    {
        foreach (string db in new[] { "context-graph.db", "semantic-index-v2.db" })
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, db));
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
