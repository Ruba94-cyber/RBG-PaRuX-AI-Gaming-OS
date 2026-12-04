using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

[Collection("Fresh repository receipt")]
public sealed class SemanticRegistrationIntentFenceTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("parux-registration-intent-");
    private string State => Path.Combine(_temp.FullName, "state");
    private string Repository => Path.Combine(_temp.FullName, "repo");
    private const string Alias = "stable-alias";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reserved_publication_blocks_public_rebind_and_both_remove_modes_even_after_graph_restore(bool completed)
    {
        Directory.CreateDirectory(State);
        Directory.CreateDirectory(Repository);
        string other = _temp.CreateSubdirectory("other").FullName;
        var graph = new ContextGraphStore(State);
        var service = Service(graph);
        service.Register(Request(Alias, Repository));
        using var backup = BackupResilienceTests.Build(State,
            _temp.CreateSubdirectory("client").FullName, _temp.CreateSubdirectory("models").FullName, graph);
        graph.CreateEntity(new CreateContextEntityRequest { EntityType = "project", Name = "Unrelated" });
        string beforeGraphPublication = Path.Combine(_temp.FullName, "before.db");
        graph.BackupDatabaseTo(beforeGraphPublication);
        var prepared = Prepare();
        var registration = service.CaptureFreshRegistration(Alias, default)!;
        var intent = Assert.IsType<SemanticIndexV2Service.FreshIntent>(service.ReserveFreshIntent(registration,
            prepared, prepared.Sources.Select(file => new SemanticIndexV2Service.FreshManifestEntry(
                file.RelativePath, file.LengthBytes, 42, file.Sha256)).ToArray(), default));
        Assert.NotNull(service.TryPublishReservedFreshGraph(backup.Backups, intent, prepared, default));
        if (completed)
            Assert.True(service.TryFinalizeReservedFreshManifest(backup.Backups, intent, prepared, default));

        graph.ReplaceDatabaseFile(beforeGraphPublication);
        Assert.False(backup.Backups.VerifyFreshRepoProjection(prepared, intent.PublicationId, default));
        graph.CreateEntity(new CreateContextEntityRequest
        {
            EntityType = "file", Name = "Preserved local row", Source = RepoIndexService.RepoScope(Repository) + "calc.ts"
        });
        using (var db = OpenSemantic())
        using (var commands = db.CreateCommand())
        {
            commands.CommandText = "INSERT INTO semantic_pending(alias,relative_path) VALUES ('stable-alias','pending.ts');";
            commands.ExecuteNonQuery();
        }
        var originalRegistration = Assert.Single(service.ListRepositories());
        Assert.Equal(completed, originalRegistration.LastSyncedUtc.HasValue);
        string beforeSemantic = SemanticSnapshot();
        string beforeGraph = GraphSnapshot(graph);

        string upperAlias = Alias.ToUpperInvariant();
        Assert.Throws<SemanticIndexV2Service.FreshIntentOwnsRegistrationException>(() => service.Register(Request(upperAlias, other)));
        Assert.Throws<SemanticIndexV2Service.FreshIntentOwnsRegistrationException>(() => service.Unregister(upperAlias, removeIndex: false));
        Assert.Throws<SemanticIndexV2Service.FreshIntentOwnsRegistrationException>(() => service.Unregister(upperAlias, removeIndex: true));

        // Prove an exact repeat doesn't issue even a no-op UPDATE.
        using (var db = OpenSemantic())
        using (var trap = db.CreateCommand())
        {
            trap.CommandText = @"CREATE TRIGGER test_no_registration_writes BEFORE UPDATE ON semantic_repositories
BEGIN SELECT RAISE(ABORT,'an exact registration repeat should read only'); END;";
            trap.ExecuteNonQuery();
        }
        var repeated = Service(graph).Register(Request(upperAlias, Repository));
        Assert.Equal(originalRegistration.Alias, repeated.Alias);
        Assert.Equal(originalRegistration.RepositoryRoot, repeated.RepositoryRoot);
        Assert.Equal(originalRegistration.RegisteredUtc, repeated.RegisteredUtc);
        Assert.Equal(originalRegistration.LastSyncedUtc, repeated.LastSyncedUtc);
        Assert.Equal(originalRegistration.IndexedFiles, repeated.IndexedFiles);
        Assert.Equal(beforeSemantic, SemanticSnapshot());
        Assert.Equal(beforeGraph, GraphSnapshot(graph));
    }

    [Fact]
    public void Legacy_registration_without_intent_can_rebind_and_unregister_in_both_modes()
    {
        Directory.CreateDirectory(State);
        Directory.CreateDirectory(Repository);
        string other = _temp.CreateSubdirectory("other").FullName;
        var graph = new ContextGraphStore(State);
        var service = Service(graph);
        service.Register(Request(Alias, Repository));
        Assert.Equal(other, service.Register(Request(Alias.ToUpperInvariant(), other)).RepositoryRoot);
        Assert.True(service.Unregister(Alias, removeIndex: false));
        Assert.Empty(service.ListRepositories());
        service.Register(Request(Alias, Repository));
        Assert.True(service.Unregister(Alias, removeIndex: true));
        Assert.False(service.Unregister(Alias, removeIndex: true));
    }

    private static RegisterSemanticRepositoryRequest Request(string alias, string root) =>
        new() { Alias = alias, RepositoryRoot = root };

    private SemanticIndexV2Service Service(ContextGraphStore graph) => new(State, new RepoIndexService(graph));

    private RepoIndexStageEvidence.PreparedRepoProjection Prepare()
    {
        RepoIndexStageEvidence.InputFile[] sources =
            [new("calc.ts", "export function Calc() { return 7; }"u8.ToArray())];
        string digest = RepoIndexStageEvidence.Build(Repository, sources, default).SnapshotSha256;
        return RepoIndexStageEvidence.PreparedRepoProjection.Prepare(Repository, sources, digest, default);
    }

    private static string GraphSnapshot(ContextGraphStore graph)
    {
        var rows = graph.ExportSnapshot();
        return JsonSerializer.Serialize(new { rows.Entities, rows.Relations });
    }

    private string SemanticSnapshot()
    {
        using var db = OpenSemantic();
        using var read = db.CreateCommand();
        read.CommandText = @"SELECT
(SELECT alias||':'||repository_root||':'||registered_utc||':'||quote(last_synced_utc)
 FROM semantic_repositories WHERE alias='stable-alias') || '|' ||
coalesce((SELECT group_concat(relative_path||':'||length_bytes||':'||last_write_ticks||':'||sha256)
 FROM semantic_files WHERE alias='stable-alias'),'') || '|' ||
coalesce((SELECT group_concat(relative_path) FROM semantic_pending WHERE alias='stable-alias'),'') || '|' ||
(SELECT epoch FROM semantic_fresh_epochs WHERE alias='stable-alias') || '|' ||
(SELECT publication_id||':'||epoch||':'||manifest_sha256 FROM semantic_fresh_intents WHERE alias='stable-alias');";
        return Assert.IsType<string>(read.ExecuteScalar());
    }

    private SqliteConnection OpenSemantic()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(State, "semantic-index-v2.db"), Pooling = false
        }.ToString());
        db.Open();
        return db;
    }

    public void Dispose()
    {
        foreach (string file in new[] { "semantic-index-v2.db", "context-graph.db" })
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, file));
        _temp.Delete(recursive: true);
    }
}
