using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

[Collection("Fresh repository receipt")]
public sealed class FreshRepoFileFenceTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("parux-fresh-file-fence-");
    private string State => Path.Combine(_temp.FullName, "state");

    [Fact]
    public void Witnessed_file_replacement_deletion_and_new_source_refuse_before_dirty_writes()
    {
        Directory.CreateDirectory(State);
        int replaceWrites = 0, deleteWrites = 0;
        var graph = new ContextGraphStore(State)
        {
            BeforeFileProjectionCommitForTests = _ => replaceWrites++,
            BeforeFileDeletionCommitForTests = _ => deleteWrites++
        };
        using var app = OpenBackup(graph);
        string repository = _temp.CreateSubdirectory("work").FullName;
        var prepared = Prepare(repository);
        var publication = Assert.IsType<ContextGraphStore.FreshRepoPublication>(
            app.Backups.TryPublishFreshRepoProjection(prepared, default));
        string source = publication.Scope + "calc.ts";
        string before = Snapshot(graph);

        Assert.Throws<RepoIndexService.ProtectedRepoProjectionException>(() =>
            graph.ReplaceSourceEntitiesWithContainment(source, File("Replacement"), Inputs));
        Assert.Throws<RepoIndexService.ProtectedRepoProjectionException>(() => graph.DeleteSourceEntities(source));
        Assert.Throws<RepoIndexService.ProtectedRepoProjectionException>(() =>
            graph.ReplaceSourceEntitiesWithContainment(publication.Scope + "new.ts", File("New"), Inputs));
        Assert.Equal(0, replaceWrites);
        Assert.Equal(0, deleteWrites);
        Assert.Equal(before, Snapshot(graph));
        Assert.True(app.Backups.VerifyFreshRepoProjection(prepared, publication.PublicationId, default));

        // The ordinary private stage using the same root bytes has a separate graph/lock.
        Assert.Equal(prepared.Evidence, Prepare(repository).Evidence);
        Assert.Equal(before, Snapshot(graph));

        string unrelated = RepoIndexService.RepoScope(_temp.CreateSubdirectory("work-other").FullName) + "calc.ts";
        var first = graph.ReplaceSourceEntitiesWithContainment(unrelated, File("First"), Inputs);
        var last = graph.ReplaceSourceEntitiesWithContainment(unrelated, File("Last"), Inputs);
        Assert.NotEqual(first[0].Id, last[0].Id);
        graph.DeleteSourceEntities(unrelated);
        Assert.Equal(2, replaceWrites);
        Assert.Equal(1, deleteWrites);
        Assert.Equal(before, Snapshot(graph));
        Assert.True(app.Backups.VerifyFreshRepoProjection(prepared, publication.PublicationId, default));
    }

    [Fact]
    public void Preexisting_cancellation_wins_admission_and_unprotected_file_cancellation_still_rolls_back()
    {
        Directory.CreateDirectory(State);
        using var stop = new CancellationTokenSource();
        bool armed = false;
        var graph = new ContextGraphStore(State)
        {
            BeforeFileProjectionCommitForTests = _ => { if (armed) stop.Cancel(); }
        };
        using var app = OpenBackup(graph);
        var prepared = Prepare(_temp.CreateSubdirectory("work").FullName);
        var receipt = app.Backups.TryPublishFreshRepoProjection(prepared, default)!;
        using var pre = new CancellationTokenSource();
        pre.Cancel();
        string locked = receipt.Scope + "calc.ts";
        Assert.ThrowsAny<OperationCanceledException>(() => graph.DeleteSourceEntities(locked, pre.Token));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            graph.ReplaceSourceEntitiesWithContainment(locked, File("Ignored"), Inputs, pre.Token));

        string legacy = RepoIndexService.RepoScope(_temp.CreateSubdirectory("legacy").FullName) + "old.ts";
        graph.ReplaceSourceEntitiesWithContainment(legacy, File("Old"), Inputs);
        string before = Snapshot(graph);
        armed = true;
        Assert.ThrowsAny<OperationCanceledException>(() =>
            graph.ReplaceSourceEntitiesWithContainment(legacy, File("Cancelled"), Inputs, stop.Token));
        Assert.Equal(before, Snapshot(graph));
        Assert.True(app.Backups.VerifyFreshRepoProjection(prepared, receipt.PublicationId, default));
    }

    private static ContextGraphStore.TopologyInputs Inputs => new("[]", "[]");
    private static CreateContextEntityRequest[] File(string name) => [new() { EntityType = "file", Name = name }];

    private static RepoIndexStageEvidence.PreparedRepoProjection Prepare(string repository)
    {
        RepoIndexStageEvidence.InputFile[] files =
            [new("calc.ts", "export function Total() { return 9; }"u8.ToArray())];
        string digest = RepoIndexStageEvidence.Build(repository, files, default).SnapshotSha256;
        return RepoIndexStageEvidence.PreparedRepoProjection.Prepare(repository, files, digest, default);
    }

    private BackupResilienceTests.Instance OpenBackup(ContextGraphStore graph) => BackupResilienceTests.Build(State,
        _temp.CreateSubdirectory("client").FullName, _temp.CreateSubdirectory("models").FullName, graph);

    private static string Snapshot(ContextGraphStore graph)
    {
        var snap = graph.ExportSnapshot();
        return JsonSerializer.Serialize(new { snap.Entities, snap.Relations });
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, "context-graph.db"));
        _temp.Delete(recursive: true);
    }
}
