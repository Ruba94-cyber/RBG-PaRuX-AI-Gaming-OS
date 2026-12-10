using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowAtomicQueueTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("workflow-atomic-queue-fixture-");
    private TaskStore TaskRows => new(_root.FullName);
    private WorkflowService Service => new(new WorkflowStore(_root.FullName), TaskRows);

    private WorkflowDto CreateFixture() => Service.Create(new()
    {
        Name = "Local fixture only",
        Steps = [
            new() { Goal = "First sentinel {{input}}", Role = "coding" },
            new() { Goal = "Second sentinel", Role = "review", DependsOnStepIndexes = [0] },
            new() { Goal = "Third sentinel", DependsOnStepIndexes = [1, 0] }
        ]
    });

    private void Sql(string statement)
    {
        using var connection = new SqliteConnection("Data Source=" + Path.Combine(_root.FullName, "orchestrator.db"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = statement;
        command.ExecuteNonQuery();
    }

    private long EdgeCount()
    {
        using var connection = new SqliteConnection("Data Source=" + Path.Combine(_root.FullName, "orchestrator.db"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM agent_task_edges;";
        return (long)command.ExecuteScalar()!;
    }

    [Fact]
    public void Successful_workflow_retains_step_order_edges_and_normal_root_defaults()
    {
        var workflow = CreateFixture();
        var reference = TaskRows.Create(new() { Goal = "Existing inert coding root", Role = "coding" });
        var result = Service.Run(workflow.Id, new() { Input = "input value" });
        var rows = TaskRows;
        Assert.Equal(workflow.Id, result.WorkflowId);
        Assert.Equal(3, result.CreatedTaskIds.Distinct(StringComparer.Ordinal).Count());
        var first = rows.Get(result.CreatedTaskIds[0])!;
        var second = rows.Get(result.CreatedTaskIds[1])!;
        var third = rows.Get(result.CreatedTaskIds[2])!;
        Assert.Equal("First sentinel input value", first.Goal);
        Assert.Equal("Second sentinel", second.Goal);
        Assert.Equal("Third sentinel", third.Goal);
        Assert.Equal(reference.GrantedCapabilities, first.GrantedCapabilities);
        Assert.Equal(reference.CodingRunPermissionMode, first.CodingRunPermissionMode);
        Assert.Empty(first.DependsOnTaskIds);
        Assert.Equal(first.Id, Assert.Single(second.DependsOnTaskIds));
        Assert.True(new HashSet<string>(new[] { first.Id, second.Id }, StringComparer.Ordinal)
            .SetEquals(third.DependsOnTaskIds));
        Assert.All(new[] { first, second, third }, item =>
        {
            Assert.Null(item.ParentId);
            Assert.Equal(AgentTaskStatus.Queued, item.Status);
            Assert.Null(item.Stage);
        });
    }

    [Fact]
    public void Later_task_insert_failure_leaves_no_partially_queued_workflow()
    {
        var workflow = CreateFixture();
        var unrelated = TaskRows.Create(new() { Goal = "Unrelated pre-existing local row" });
        Sql("""
            CREATE TRIGGER reject_later_workflow_row BEFORE INSERT ON agent_tasks
            WHEN NEW.goal = 'Second sentinel'
            BEGIN SELECT RAISE(ABORT, 'synthetic local write failure'); END;
            """);

        Assert.Throws<SqliteException>(() => Service.Run(workflow.Id, new()));
        Assert.Equal(unrelated.Id, Assert.Single(TaskRows.List()).Id);
        Assert.Equal(0L, EdgeCount());
    }

    [Fact]
    public void Ignored_edge_write_cannot_commit_a_workflow_with_missing_dependencies()
    {
        var workflow = CreateFixture();
        var unrelated = TaskRows.Create(new() { Goal = "Unrelated pre-existing local row" });
        Sql("""
            CREATE TRIGGER ignore_workflow_edge BEFORE INSERT ON agent_task_edges
            BEGIN SELECT RAISE(IGNORE); END;
            """);

        Assert.Throws<InvalidDataException>(() => Service.Run(workflow.Id, new()));
        Assert.Equal(unrelated.Id, Assert.Single(TaskRows.List()).Id);
        Assert.Equal(0L, EdgeCount());
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _root.Delete(recursive: true);
    }
}
