using System.Reflection;
using System.Text;
using System.Text.Json;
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
            var stage = ContextGraphStore.CreateIsolatedRepoStage(stagePath);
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
