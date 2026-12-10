using PaRuX.Contracts;
using PaRuX.Server.Orchestration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComputerUseCurrentRunTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-computer-use-attempt-");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Restart_rotates_the_durable_context_and_only_a_current_claim_can_submit(bool repair)
    {
        var store = new TaskStore(_root.FullName);
        AgentTaskDto task = store.Create(new CreateAgentTaskRequest
        {
            Goal = "Run a synthetic fixture",
            Role = "computer-use",
            MaxRepairAttempts = 1
        });
        Guid first = Assert.IsType<Guid>(task.ComputerUseRunId);
        Assert.NotEqual(Guid.Empty, first);
        Assert.Equal(first, new TaskStore(_root.FullName).Get(task.Id)!.ComputerUseRunId);
        var previous = new UpdateAgentTaskStatusRequest
        {
            Status = repair ? AgentTaskStatus.Verifying : AgentTaskStatus.Failed,
            ExpectedComputerUseRunId = first,
            ResultJson = """{"response":"first fixture"}"""
        };
        Assert.True(store.UpdateStatus(task.Id, previous));

        if (repair)
            Assert.True(store.TryBeginRepair(task.Id, "Deterministic repair fixture"));
        else
            Assert.True(new AgentTaskResumeService(store).Resume(task.Id, "fixture").Success);

        AgentTaskDto restarted = store.Get(task.Id)!;
        Guid next = Assert.IsType<Guid>(restarted.ComputerUseRunId);
        Assert.NotEqual(first, next);
        Assert.NotEqual(Guid.Empty, next);
        Assert.False(store.UpdateStatus(task.Id, previous));
        Assert.Null(store.Get(task.Id)!.ResultJson);
        Assert.True(store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Verifying,
            ExpectedComputerUseRunId = next,
            ResultJson = """{"response":"second fixture"}"""
        }));
        Assert.Equal("""{"response":"second fixture"}""", store.Get(task.Id)!.ResultJson);
    }

    [Fact]
    public void Reaffirming_the_same_role_does_not_change_the_context_but_a_new_role_does()
    {
        var store = new TaskStore(_root.FullName);
        AgentTaskDto task = store.Create(new CreateAgentTaskRequest { Goal = "Fixture", Role = "review" });
        Assert.Null(task.ComputerUseRunId);
        Assert.True(store.SetRole(task.Id, "computer-use"));
        Guid first = Assert.IsType<Guid>(store.Get(task.Id)!.ComputerUseRunId);
        Assert.True(store.SetRole(task.Id, "computer-use"));
        Assert.Equal(first, store.Get(task.Id)!.ComputerUseRunId);
        Assert.True(store.SetRole(task.Id, "review"));
        Assert.Null(store.Get(task.Id)!.ComputerUseRunId);
        Assert.True(store.SetRole(task.Id, "computer-use"));
        Assert.NotEqual(first, Assert.IsType<Guid>(store.Get(task.Id)!.ComputerUseRunId));
    }

    [Theory]
    [InlineData(AgentTaskStatus.Failed, true)]
    [InlineData(AgentTaskStatus.Verifying, false)]
    [InlineData(AgentTaskStatus.Cancelled, false)]
    public void A_late_update_cannot_rewrite_the_completed_computer_use_evidence(string status, bool bindRun)
    {
        var store = new TaskStore(_root.FullName);
        AgentTaskDto task = store.Create(new CreateAgentTaskRequest { Goal = "Fixture", Role = "computer-use" });
        Guid run = Assert.IsType<Guid>(task.ComputerUseRunId);
        const string reviewed = """{"response":"reviewed fixture"}""";
        Assert.True(store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Verifying, ExpectedComputerUseRunId = run, ResultJson = reviewed
        }));
        Assert.True(store.UpdateComputerUseReview(store.Get(task.Id)!, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Completed, VerificationStatus = "pass", Stage = "Verified"
        }));
        Assert.False(store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = status, ExpectedComputerUseRunId = bindRun ? run : null,
            ResultJson = """{"response":"unreviewed fixture"}"""
        }));
        AgentTaskDto retained = Assert.IsType<AgentTaskDto>(new TaskStore(_root.FullName).Get(task.Id));
        Assert.Equal(AgentTaskStatus.Completed, retained.Status);
        Assert.Equal("pass", retained.VerificationStatus);
        Assert.Equal("Verified", retained.Stage);
        Assert.Equal(run, retained.ComputerUseRunId);
        Assert.Equal(reviewed, retained.ResultJson);
    }

    [Theory]
    [InlineData("computer-use")]
    [InlineData("coding")]
    public void A_live_task_can_still_be_cancelled_without_worker_run_identity(string role)
    {
        var store = new TaskStore(_root.FullName);
        AgentTaskDto task = store.Create(new CreateAgentTaskRequest { Goal = "Fixture", Role = role });
        Assert.True(store.UpdateStatus(task.Id, new UpdateAgentTaskStatusRequest
        {
            Status = AgentTaskStatus.Cancelled, Stage = "Cancelled"
        }));
        Assert.Equal(AgentTaskStatus.Cancelled, store.Get(task.Id)!.Status);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
