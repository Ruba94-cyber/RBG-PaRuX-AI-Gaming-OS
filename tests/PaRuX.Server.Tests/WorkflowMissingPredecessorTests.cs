using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowMissingPredecessorTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("workflow-missing-prereq-fixture-");
    private TaskStore Rows => new(_root.FullName);
    private IReadOnlyList<string> Graph() => Rows.CreateWorkflowTasks([
        new("Inert predecessor", "review", []), new("Inert dependent", "review", [0])
    ]);

    [Fact]
    public void Missing_predecessor_cannot_be_treated_as_complete_after_reopening_partial_recovery()
    {
        var ids = Graph();
        DeleteFixtureRow(ids[0]);
        Assert.Equal(ids[0], Assert.Single(Rows.Get(ids[1])!.DependsOnTaskIds));
        Assert.False(Rows.IsReadyToRun(ids[1]));
        Assert.False(Rows.IsReadyToRun(ids[0]));
    }

    [Fact]
    public void Valid_predecessor_preserves_normal_root_queued_and_completed_readiness()
    {
        var ids = Graph();
        Assert.True(Rows.IsReadyToRun(ids[0]));
        Assert.False(Rows.IsReadyToRun(ids[1]));
        Assert.True(Rows.UpdateStatus(ids[0], new() { Status = AgentTaskStatus.Completed }));
        Assert.True(Rows.IsReadyToRun(ids[1]));
    }

    [Fact]
    public void A_predecessor_lost_after_ready_check_refuses_an_execution_lease_and_reports_blocker()
    {
        var ids = Graph();
        Assert.True(Rows.UpdateStatus(ids[0], new() { Status = AgentTaskStatus.Completed }));
        Assert.True(Rows.IsReadyToRun(ids[1]));
        Assert.True(Rows.UpdateStatus(ids[1], new() { Status = AgentTaskStatus.Running }));
        DeleteFixtureRow(ids[0]);

        var store = Rows;
        Assert.Null(store.TryClaimExecution(ids[1]));
        var resolver = new AgentOrchestrator(store, () => throw new Exception("No scheduler admission in this fixture."));
        Assert.Equal("a recorded predecessor task is missing", resolver.FindUnreachableDependencyReason(store.Get(ids[1])!));
        Assert.Equal(ids[0], Assert.Single(store.Get(ids[1])!.DependsOnTaskIds));
    }

    private void DeleteFixtureRow(string id)
    {
        using var connection = new SqliteConnection("Data Source=" + Path.Combine(_root.FullName, "orchestrator.db"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM agent_tasks WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _root.Delete(recursive: true); }
}
