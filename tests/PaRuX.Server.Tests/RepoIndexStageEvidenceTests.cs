using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RepoIndexStageEvidenceTests
{
    [Fact]
    public void Bounded_supplied_stage_proves_actual_typed_graph_and_leaves_live_graph_alone()
    {
        DirectoryInfo host = Directory.CreateTempSubdirectory("parux-stage-proof-");
        try
        {
            string repo = Path.Combine(host.FullName, "selected");
            var live = SeededLive(Path.Combine(host.FullName, "live"), repo);
            string unchanged = Snapshot(live);
            var baseline = RepoIndexStageEvidence.Build(repo, Files(), default);
            var request = Files();
            var mutable = Encoding.UTF8.GetBytes("export function BuildCatalog() { return 7; }");
            request[0] = new("code/catalog.ts", mutable);
            string? stagePath = null;
            var evidence = RepoIndexStageEvidence.Build(repo, request.Reverse().ToArray(), default,
                (path, count) => { stagePath = path; if (count == 1) Array.Fill(mutable, (byte)' '); });
            Assert.Equal(baseline, evidence);
            Assert.Equal(repo, evidence.RepositoryRoot);
            Assert.Equal(64, evidence.SnapshotSha256.Length);
            Assert.Equal(2, evidence.Files);
            Assert.Equal(2, evidence.Symbols);
            Assert.Equal(2, evidence.Containment);
            Assert.Equal(1, evidence.TestRelations);
            Assert.Equal(1, evidence.DependencyRelations);
            Assert.Equal(1, evidence.CallRelations);
            Assert.Equal(2, evidence.TopologyInputs);
            Assert.NotNull(stagePath);
            Assert.False(Directory.Exists(stagePath));
            Assert.False(Directory.Exists(repo)); // No read or staging writes at the source identity.
            Assert.Equal(unchanged, Snapshot(live));
        }
        finally { CleanLiveFixture(host); }
    }

    [Fact]
    public void Prepared_projection_detaches_verified_rows_without_adopting_same_source_live_rows()
    {
        DirectoryInfo host = Directory.CreateTempSubdirectory("parux-detached-stage-");
        try
        {
            string repo = Path.Combine(host.FullName, "selected");
            var live = SeededLive(Path.Combine(host.FullName, "live"), repo);
            string unchanged = Snapshot(live);
            var files = Files();
            byte[] mutable = files[0].Content.ToArray();
            files[0] = new(files[0].RelativePath, mutable);
            string fileHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(mutable));
            var admitted = RepoIndexStageEvidence.Build(repo, files, default);
            string? stageDirectory = null;
            var prepared = RepoIndexStageEvidence.PreparedRepoProjection.PrepareForTests(repo, files,
                admitted.SnapshotSha256, default, (path, _) =>
                {
                    stageDirectory = path;
                    Array.Fill(mutable, (byte)' ');
                });
            Assert.NotNull(stageDirectory);
            Assert.False(Directory.Exists(stageDirectory));
            Assert.False(Directory.Exists(repo));
            Assert.Equal(unchanged, Snapshot(live));
            Assert.Equal(admitted, prepared.Evidence);
            Assert.Equal(2, prepared.Sources.Count);
            Assert.Equal(fileHash, Assert.Single(prepared.Sources, f => f.RelativePath == "code/catalog.ts").Sha256);
            Assert.Equal(admitted.Files + admitted.Symbols, prepared.Entities.Count);
            Assert.DoesNotContain(prepared.Entities, e => e.Name == "Owned by the user");
            Assert.Contains(prepared.Entities, e => e.Name == "BuildCatalog");
            Assert.Equal(2, prepared.Edges.Count(e => e.Kind == RepoIndexStageEvidence.EdgeKind.Contains));
            Assert.Single(prepared.Edges, e => e.Kind == RepoIndexStageEvidence.EdgeKind.Tests);
            Assert.Single(prepared.Edges, e => e.Kind == RepoIndexStageEvidence.EdgeKind.DependsOn);
            Assert.Single(prepared.Edges, e => e.Kind == RepoIndexStageEvidence.EdgeKind.Calls);
            var entityIds = prepared.Entities.Select(e => e.StageId).ToHashSet(StringComparer.Ordinal);
            Assert.All(prepared.Edges, edge =>
            {
                Assert.Contains(edge.FromStageId, entityIds);
                Assert.Contains(edge.ToStageId, entityIds);
            });
            Assert.Equal(2, prepared.Topology.Count);
            Assert.Contains(prepared.Topology, row => row.CallsJson.Contains("BuildCatalog", StringComparison.Ordinal));
            Assert.All(prepared.Topology, row => Assert.Contains(row.FileStageId, entityIds));
            Assert.Throws<NotSupportedException>(() =>
                ((IList<RepoIndexStageEvidence.PreparedEntity>)prepared.Entities).Clear());
            Assert.Throws<NotSupportedException>(() =>
                ((IList<RepoIndexStageEvidence.PreparedEdge>)prepared.Edges).RemoveAt(0));
            Assert.Throws<NotSupportedException>(() =>
                ((IList<RepoIndexStageEvidence.PreparedTopology>)prepared.Topology).RemoveAt(0));
            Assert.Throws<NotSupportedException>(() =>
                ((IList<RepoIndexStageEvidence.SourceFile>)prepared.Sources).RemoveAt(0));
        }
        finally { CleanLiveFixture(host); }
    }

    [Theory]
    [InlineData("wrong-revision")]
    [InlineData("extra-member")]
    [InlineData("missing-member")]
    [InlineData("file-hash")]
    public void Unproved_stage_rows_never_mint_a_detached_projection(string inconsistency)
    {
        string repo = Path.Combine(Path.GetTempPath(), "parux-stage-mismatch-" + Guid.NewGuid().ToString("N"));
        var files = Files();
        string admitted = RepoIndexStageEvidence.Build(repo, files, default).SnapshotSha256;
        string? stageDirectory = null;
        Assert.Throws<InvalidDataException>(() => RepoIndexStageEvidence.PreparedRepoProjection.PrepareForTests(repo,
            files, admitted, default, (path, count) =>
            {
                if (count != 1) return;
                stageDirectory = path;
                using var c = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(path, "context-graph.db"),
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false
                }.ToString());
                c.Open();
                using var command = c.CreateCommand();
                command.CommandText = inconsistency switch
                {
                    "wrong-revision" => "UPDATE stage_repo_membership SET revision='different' WHERE kind='file';",
                    "extra-member" => "INSERT INTO stage_repo_membership(kind,member_id,source,scope,revision) SELECT kind,'unproved',source,scope,revision FROM stage_repo_membership WHERE kind='file';",
                    "missing-member" => "DELETE FROM stage_repo_membership WHERE kind='CONTAINS';",
                    _ => "UPDATE context_entities SET metadata_json=json_set(metadata_json,'$.contentHash','DIFFERENT') WHERE entity_type='file';"
                };
                Assert.True(command.ExecuteNonQuery() > 0);
            }));
        Assert.NotNull(stageDirectory);
        Assert.False(Directory.Exists(stageDirectory));
        Assert.False(Directory.Exists(repo));
    }

    [Fact]
    public void A_mismatched_admitted_digest_refuses_before_staging_any_file()
    {
        string repo = Path.Combine(Path.GetTempPath(), "parux-stage-digest-" + Guid.NewGuid().ToString("N"));
        var files = Files();
        string admitted = RepoIndexStageEvidence.Build(repo, files, default).SnapshotSha256;
        files[0] = new(files[0].RelativePath, "export function BuildCatalog() { return 8; }"u8.ToArray());
        Assert.Throws<InvalidDataException>(() => RepoIndexStageEvidence.PreparedRepoProjection.PrepareForTests(repo,
            files, admitted, default, (_, _) => throw new InvalidOperationException("No stage should be initialized.")));
    }

    [Fact]
    public void Cancel_after_first_staged_sqlite_commit_cleans_only_the_stage()
    {
        DirectoryInfo host = Directory.CreateTempSubdirectory("parux-stage-cancel-");
        try
        {
            string repo = Path.Combine(host.FullName, "selected");
            var live = SeededLive(Path.Combine(host.FullName, "live"), repo);
            string unchanged = Snapshot(live);
            string? stagePath = null;
            using var cancel = new CancellationTokenSource();
            Assert.ThrowsAny<OperationCanceledException>(() => RepoIndexStageEvidence.Build(repo, Files(), cancel.Token,
                (path, count) =>
                {
                    Assert.Equal(1, count);
                    Assert.True(File.Exists(Path.Combine(path, "context-graph.db")));
                    stagePath = path;
                    cancel.Cancel();
                }));
            Assert.NotNull(stagePath);
            Assert.False(Directory.Exists(stagePath));
            Assert.Equal(unchanged, Snapshot(live));
        }
        finally { CleanLiveFixture(host); }
    }

    [Fact]
    public void Stage_has_an_independent_gate_and_live_store_peers_keep_the_same_gate()
    {
        DirectoryInfo host = Directory.CreateTempSubdirectory("parux-stage-gate-");
        try
        {
            var first = new ContextGraphStore(Path.Combine(host.FullName, "live1"));
            var second = new ContextGraphStore(Path.Combine(host.FullName, "live2"));
            var stagePath = host.CreateSubdirectory("stage");
            Assert.True(LocalFileProtection.RestrictToCurrentUser(stagePath.FullName));
            var stage = ContextGraphStore.CreateIsolatedRepoStage(stagePath, Path.Combine(host.FullName, "repo"));
            var gate = typeof(ContextGraphStore).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.Same(gate.GetValue(first), gate.GetValue(second));
            Assert.NotSame(gate.GetValue(first), gate.GetValue(stage));
            Assert.Throws<InvalidOperationException>(() => RepoIndexService.ProjectSnapshotForStage(
                first, Path.Combine(host.FullName, "repo"), [], CancellationToken.None));
            Assert.False(Directory.Exists(Path.Combine(host.FullName, "live1")));
        }
        finally { host.Delete(recursive: true); }
    }

    [Fact]
    public void Ordinary_case_aliases_and_over_limit_inputs_do_not_create_a_stage()
    {
        string repo = Path.Combine(Path.GetTempPath(), "parux-stage-rejected-" + Guid.NewGuid().ToString("N"));
        Assert.Throws<InvalidDataException>(() => RepoIndexStageEvidence.Build(repo,
            [new("Code/Alpha.cs", "class Alpha {}"u8.ToArray()), new("code/Beta.cs", "class Beta {}"u8.ToArray())], default,
            (_, _) => throw new InvalidOperationException("No stage should project this input.")));
        Assert.Throws<InvalidDataException>(() => RepoIndexStageEvidence.Build(repo,
            [new("source.cs", new byte[RepoIndexStageEvidence.MaxFileBytes + 1])], default));
        Assert.False(Directory.Exists(repo));
    }

    [Fact]
    public void Fresh_projection_commits_exact_stage_membership_and_never_adopts_live_rows()
    {
        DirectoryInfo host = Directory.CreateTempSubdirectory("parux-stage-membership-");
        try
        {
            string repo = Path.Combine(host.FullName, "selected");
            string scope = RepoIndexService.RepoScope(repo);
            var live = SeededLive(Path.Combine(host.FullName, "live"), repo);
            live.CreateEntity(new CreateContextEntityRequest
            {
                EntityType = "file", Name = "Unrelated repository",
                Source = RepoIndexService.RepoScope(Path.Combine(host.FullName, "other")) + "source.ts"
            });
            string unchanged = Snapshot(live);
            string? revision = null;

            RepoIndexStageEvidence.Build(repo, Files(), default, (stagePath, projectedFiles) =>
            {
                using var connection = OpenFixtureDatabase(stagePath);
                using var cmd = connection.CreateCommand();
                cmd.CommandText = @"SELECT m.kind, m.scope, m.revision,
    CASE m.kind
        WHEN 'file' THEN EXISTS (SELECT 1 FROM context_entities e WHERE e.id=m.member_id AND e.source=m.source AND e.entity_type='file')
        WHEN 'symbol' THEN EXISTS (SELECT 1 FROM context_entities e WHERE e.id=m.member_id AND e.source=m.source AND e.entity_type='symbol')
        WHEN 'CONTAINS' THEN EXISTS (SELECT 1 FROM context_relations r WHERE r.id=m.member_id AND r.source=m.source AND r.relation_type='CONTAINS')
        WHEN 'topology' THEN EXISTS (SELECT 1 FROM repo_topology_inputs t WHERE t.entity_id=m.member_id AND t.source=m.source)
    END FROM stage_repo_membership m;";
                using var reader = cmd.ExecuteReader();
                var kinds = new List<string>();
                while (reader.Read())
                {
                    kinds.Add(reader.GetString(0));
                    Assert.Equal(scope, reader.GetString(1));
                    Assert.True(Guid.TryParseExact(reader.GetString(2), "N", out _));
                    revision ??= reader.GetString(2);
                    Assert.Equal(revision, reader.GetString(2));
                    Assert.Equal(1L, reader.GetInt64(3));
                }
                Assert.Equal(projectedFiles * 4, kinds.Count);
                foreach (string kind in new[] { "file", "symbol", "CONTAINS", "topology" })
                    Assert.Equal(projectedFiles, kinds.Count(value => value == kind));
            });

            string? nextRevision = null;
            RepoIndexStageEvidence.Build(repo, Files(), default, (stagePath, _) =>
            {
                using var connection = OpenFixtureDatabase(stagePath);
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT DISTINCT revision FROM stage_repo_membership;";
                nextRevision = Assert.IsType<string>(cmd.ExecuteScalar());
            });
            Assert.NotNull(revision);
            Assert.NotNull(nextRevision);
            Assert.NotEqual(revision, nextRevision);
            Assert.Equal(unchanged, Snapshot(live));
            using var liveConnection = OpenFixtureDatabase(Path.Combine(host.FullName, "live"));
            using var liveCommand = liveConnection.CreateCommand();
            liveCommand.CommandText = "SELECT count(*) FROM sqlite_master WHERE name='stage_repo_membership';";
            Assert.Equal(0L, liveCommand.ExecuteScalar());
        }
        finally { CleanLiveFixture(host); }
    }

    [Fact]
    public void Wrong_scope_and_existing_source_in_private_stage_do_not_write_membership()
    {
        DirectoryInfo host = Directory.CreateTempSubdirectory("parux-stage-membership-refusal-");
        try
        {
            string repo = Path.Combine(host.FullName, "selected");
            string scope = RepoIndexService.RepoScope(repo);
            var directory = host.CreateSubdirectory("stage");
            Assert.True(LocalFileProtection.RestrictToCurrentUser(directory.FullName));
            var stage = ContextGraphStore.CreateIsolatedRepoStage(directory, repo);
            var ordinaryEntity = new CreateContextEntityRequest { EntityType = "file", Name = "Ordinary fixture",
                Source = scope + "source.ts" };
            stage.CreateEntity(ordinaryEntity);
            string unchanged = Snapshot(stage);
            Assert.Throws<InvalidOperationException>(() => RepoIndexService.ProjectSnapshotForStage(stage,
                Path.Combine(host.FullName, "unrelated"), [], default));
            Assert.Throws<InvalidOperationException>(() => stage.ReadStageMembership(scope + "other").ToArray());
            Assert.Throws<InvalidDataException>(() => stage.ReplaceSourceEntitiesWithContainment(ordinaryEntity.Source!,
                [ordinaryEntity], new("[]", "[]")));
            Assert.Empty(stage.ReadStageMembership(scope));
            Assert.Equal(unchanged, Snapshot(stage));
        }
        finally { host.Delete(recursive: true); }
    }

    [Fact]
    public void Cross_file_topology_is_atomically_recorded_with_exact_revision_and_endpoint_ids()
    {
        DirectoryInfo host = Directory.CreateTempSubdirectory("parux-stage-topology-proof-");
        try
        {
            string repo = Path.Combine(host.FullName, "repo");
            string scope = RepoIndexService.RepoScope(repo);
            var stage = CreateStage(host, "private", repo);
            var live = SeededLive(Path.Combine(host.FullName, "live"), repo);
            string liveBefore = Snapshot(live);
            var captured = Files().Select(file => new RepoIndexStageEvidence.CapturedFile(file.RelativePath,
                file.Content.ToArray(), Encoding.UTF8.GetString(file.Content.Span).Split('\n'))).ToArray();
            RepoIndexService.ProjectSnapshotForStage(stage, repo, captured, default);

            var proof = stage.ReadStageMembership(scope).Where(m => m.Kind is "TESTS" or "DEPENDS_ON" or "CALLS").ToArray();
            Assert.Equal(new[] { "CALLS", "DEPENDS_ON", "TESTS" }, proof.Select(m => m.Kind).Order(StringComparer.Ordinal));
            using var connection = OpenFixtureDatabase(Path.Combine(host.FullName, "private"));
            using var command = connection.CreateCommand();
            command.CommandText = @"SELECT m.kind,
    m.from_id = r.from_entity_id AND m.to_id = r.to_entity_id
    AND from_member.revision = m.revision AND to_member.revision = m.revision
    AND from_member.scope = m.scope AND to_member.scope = m.scope
    AND from_member.source <> to_member.source
FROM stage_repo_membership m
JOIN context_relations r ON r.id = m.member_id AND r.relation_type = m.kind AND r.source = m.scope
JOIN stage_repo_membership from_member ON from_member.member_id = m.from_id AND from_member.kind = 'file'
JOIN stage_repo_membership to_member ON to_member.member_id = m.to_id
    AND to_member.kind = CASE WHEN m.kind = 'CALLS' THEN 'symbol' ELSE 'file' END
WHERE m.kind IN ('TESTS', 'DEPENDS_ON', 'CALLS');";
            using var reader = command.ExecuteReader();
            int count = 0;
            while (reader.Read()) { Assert.Equal(1L, reader.GetInt64(1)); count++; }
            Assert.Equal(3, count);
            Assert.Equal(liveBefore, Snapshot(live));
        }
        finally { CleanLiveFixture(host); }
    }

    [Theory]
    [InlineData("earlier-revision")]
    [InlineData("wrong-type")]
    [InlineData("untracked")]
    [InlineData("wrong-scope")]
    [InlineData("same-file")]
    [InlineData("delete")]
    public void Refused_topology_batch_never_leaves_an_edge_or_membership_from_valid_prefix(string refusal)
    {
        DirectoryInfo host = Directory.CreateTempSubdirectory("parux-stage-topology-refusal-");
        try
        {
            string repo = Path.Combine(host.FullName, "repo");
            string scope = RepoIndexService.RepoScope(repo);
            var prior = CreateStage(host, "earlier", repo);
            var stage = CreateStage(host, "current", repo);
            string priorId = AddStageFile(prior, scope, "target.ts").Id;
            string from = AddStageFile(stage, scope, "source.ts").Id;
            string target = AddStageFile(stage, scope, "target.ts").Id;
            string untracked = stage.CreateEntity(new() { EntityType = "file", Name = "Not indexed",
                Source = scope + "untracked.ts" }).Id;
            var valid = new CreateContextRelationRequest
            {
                FromEntityId = from, ToEntityId = target, Source = scope, RelationType = "DEPENDS_ON"
            };
            var rejected = new CreateContextRelationRequest
            {
                FromEntityId = from,
                ToEntityId = refusal == "earlier-revision" ? priorId : refusal == "untracked" ? untracked :
                    refusal == "same-file" ? from : target,
                Source = refusal == "wrong-scope" ? scope + "other" : scope,
                RelationType = refusal == "wrong-type" ? "CALLS" : "TESTS"
            };

            string before = Snapshot(stage);
            var membersBefore = stage.ReadStageMembership(scope).ToArray();
            Assert.Throws<InvalidDataException>(() => stage.ApplyRelationDelta(
                refusal == "delete" ? [Guid.NewGuid().ToString("N")] : [],
                [valid, rejected]));
            Assert.Equal(before, Snapshot(stage));
            Assert.Equal(membersBefore, stage.ReadStageMembership(scope).ToArray());
        }
        finally { CleanLiveFixture(host); }
    }

    private static ContextGraphStore CreateStage(DirectoryInfo host, string name, string repo)
    {
        var path = host.CreateSubdirectory(name);
        Assert.True(LocalFileProtection.RestrictToCurrentUser(path.FullName));
        return ContextGraphStore.CreateIsolatedRepoStage(path, repo);
    }

    private static ContextEntityDto AddStageFile(ContextGraphStore stage, string scope, string name) =>
        Assert.Single(stage.ReplaceSourceEntitiesWithContainment(scope + name,
            [new() { EntityType = "file", Name = name }], new("[]", "[]")));

    private static SqliteConnection OpenFixtureDatabase(string directory)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "context-graph.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static RepoIndexStageEvidence.InputFile[] Files() =>
    [
        new("code/catalog.ts", "export function BuildCatalog() { return 7; }"u8.ToArray()),
        new("code/catalog.test.ts", "import { BuildCatalog } from './catalog';\nexport function TestCatalog() { return BuildCatalog(); }"u8.ToArray())
    ];

    private static ContextGraphStore SeededLive(string directory, string repo)
    {
        var live = new ContextGraphStore(directory);
        var user = live.CreateEntity(new CreateContextEntityRequest
        {
            EntityType = "file", Name = "Owned by the user",
            Source = RepoIndexService.RepoScope(repo) + "code/catalog.ts"
        });
        var neighbor = live.CreateEntity(new CreateContextEntityRequest
        {
            EntityType = "project", Name = "Separate project", Source = "user:independent"
        });
        live.CreateRelation(new CreateContextRelationRequest
        {
            FromEntityId = neighbor.Id, ToEntityId = user.Id, RelationType = "REFERENCES", Source = "user:independent"
        });
        return live;
    }

    private static string Snapshot(ContextGraphStore store)
    {
        var export = store.ExportSnapshot();
        return JsonSerializer.Serialize(new { export.Entities, export.Relations });
    }

    private static void CleanLiveFixture(DirectoryInfo host)
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(host.FullName, "live", "context-graph.db"));
        host.Delete(recursive: true);
    }
}
