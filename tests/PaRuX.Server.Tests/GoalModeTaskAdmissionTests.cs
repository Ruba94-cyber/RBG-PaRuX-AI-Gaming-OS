using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalModeTaskAdmissionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("goal-bind-fixture-");
    private TaskStore Rows => new(_root.FullName);
    private GoalModeV2Store Goals => new(_root.FullName);

    private GoalSpecificationVersionDto Specification() => Goals.Create(new()
    {
        Goal = "Inert local fixture",
        AcceptanceCriteria = ["An inert fixture description."]
    });

    private static CreateAgentTaskRequest Request(GoalSpecificationVersionDto specification, bool mobile = true) => new()
    {
        Goal = specification.Goal, Role = "review", MaxRepairAttempts = 2,
        DelegatedContext = GoalModeV2Store.BuildAcceptanceContext(specification),
        DelegatedContextRefs = [$"goal-mode-v2:{specification.GoalId}:v{specification.Version}"],
        GrantedCapabilities = mobile ? [] : ["fixture.read"],
    };

    [Fact]
    public void Successful_admission_persists_exact_binding_and_returns_normal_queue_snapshot()
    {
        var specification = Specification();
        Assert.Empty(Rows.List()); // Initialize only the owned orchestrator fixture.
        Sql("orchestrator.db", """
            CREATE TRIGGER require_waiting_on_fixture_insert BEFORE INSERT ON agent_tasks
            WHEN NEW.status <> 'waiting'
            BEGIN SELECT RAISE(ABORT, 'fixture requires waiting before provisioning'); END;
            """);

        var (task, binding) = GoalModeTaskAdmission.Create(Rows, Goals, specification, Request(specification), mobile: true);
        Assert.Equal(AgentTaskStatus.Queued, task.Status);
        Assert.Null(task.Stage);
        Assert.Empty(task.GrantedCapabilities);
        Assert.Equal(task.Id, binding.TaskId);
        Assert.Equal(specification.GoalId, binding.GoalId);
        Assert.Equal(specification.Version, binding.GoalVersion);
        Assert.Equal(specification.ContentSha256, binding.ContentSha256);
        Assert.Equal(specification.ContentSha256, Goals.GetBoundSpecification(task.Id)!.ContentSha256);
        Assert.Equal(task.Id, Assert.Single(Rows.ListByStatus(AgentTaskStatus.Queued)).Id);
    }

    [Fact]
    public void Binding_write_ignored_by_database_cannot_queue_unbound_task()
    {
        var specification = Specification();
        Sql("goal-mode-v2.db", """
            CREATE TRIGGER ignore_fixture_binding BEFORE INSERT ON goal_task_bindings
            BEGIN SELECT RAISE(IGNORE); END;
            """);
        Assert.Throws<InvalidDataException>(() =>
            GoalModeTaskAdmission.Create(Rows, Goals, specification, Request(specification), mobile: true));
        Assert.Empty(Rows.ListByStatus(AgentTaskStatus.Queued, AgentTaskStatus.Running));
        var inactive = Assert.Single(Rows.List());
        Assert.Null(Goals.GetBinding(inactive.Id));
        Assert.Equal(AgentTaskStatus.Cancelled, inactive.Status);
    }

    [Fact]
    public void Queue_failure_preserves_binding_but_never_returns_an_accepted_task()
    {
        var specification = Specification();
        Assert.Empty(Rows.List());
        Sql("orchestrator.db", """
            CREATE TRIGGER refuse_fixture_queue BEFORE UPDATE ON agent_tasks
            WHEN NEW.status = 'queued'
            BEGIN SELECT RAISE(IGNORE); END;
            """);
        Assert.Throws<InvalidDataException>(() =>
            GoalModeTaskAdmission.Create(Rows, Goals, specification, Request(specification), mobile: false));
        var inactive = Assert.Single(Rows.List());
        Assert.Equal(specification.ContentSha256, Goals.GetBinding(inactive.Id)!.ContentSha256);
        Assert.Equal(AgentTaskStatus.Cancelled, inactive.Status);
        Assert.Empty(Rows.ListByStatus(AgentTaskStatus.Queued, AgentTaskStatus.Running));
    }

    [Fact]
    public void An_abandoned_exact_waiting_row_stays_inert_after_reopen_but_remains_cancellable()
    {
        var specification = Specification();
        string id = Rows.CreateDeferred(Request(specification), TaskStore.GoalModeProvisioningStage).Id;
        // A new instance reopens the existing durable row; no idle recovery may
        // promote it, and generic status updates cannot restage it for dispatch.
        var reopened = Rows;
        Assert.False(reopened.UpdateStatus(id, new() { Status = AgentTaskStatus.Waiting, Stage = "review" }));
        Assert.False(reopened.UpdateStatus(id, new() { Status = AgentTaskStatus.Queued }));
        Assert.False(reopened.UpdateStatus(id, new() { Status = AgentTaskStatus.Running }));
        Assert.False(reopened.UpdateStatus(id, new() { Status = AgentTaskStatus.Failed }));
        var pending = reopened.Get(id)!;
        Assert.Equal(TaskStore.GoalModeProvisioningStage, pending.Stage);
        Assert.False(AgentOrchestrator.ConsumesExecutionSlot(pending, reopened.List()));
        Assert.Empty(reopened.ListByStatus(AgentTaskStatus.Queued, AgentTaskStatus.Running));
        Assert.True(reopened.UpdateStatus(id, new() { Status = AgentTaskStatus.Cancelled, Stage = "Cancelled" }));
        Assert.Equal(AgentTaskStatus.Cancelled, reopened.Get(id)!.Status);
    }

    private void Sql(string file, string statement)
    {
        using var connection = new SqliteConnection("Data Source=" + Path.Combine(_root.FullName, file));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = statement;
        command.ExecuteNonQuery();
    }

    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _root.Delete(recursive: true); }
}
