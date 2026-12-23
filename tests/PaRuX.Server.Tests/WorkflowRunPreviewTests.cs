using PaRuX.Contracts;
using PaRuX.Server.Orchestration;
using PaRuX.Server.Workflow;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowRunPreviewTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("workflow-run-preview-fixture-");
    private TaskStore Rows => new(_root.FullName);
    private WorkflowService Service => new(new WorkflowStore(_root.FullName), Rows);

    [Theory]
    [InlineData("")]
    [InlineData("  {{input}} & literal { different }  ")]
    public void One_local_preview_matches_the_exact_queued_goal_without_queuing_itself(string input)
    {
        var workflow = Service.Create(new() { Name = "Private local fixture", Steps =
        [
            new() { Name = "First", Goal = " An inert first task. ", Role = "planner" },
            new() { Name = "Second", Goal = "  Exercise {{input}} before {{other}}.  ", DependsOnStepIndexes = [0] }
        ] });
        var preview = Assert.IsType<WorkflowStepEditor.ExpandedStepReview>(WorkflowStepEditor.PreviewRunStep(workflow, 1, input));
        Assert.False(File.Exists(Path.Combine(_root.FullName, "orchestrator.db")));
        Assert.Equal("Second", preview.Name);
        Assert.Equal(0, Assert.Single(preview.Dependencies));
        Assert.Null(preview.RequestedRole);
        Assert.Equal("Exercise " + (input.Length == 0 ? "{{input}}" : input) + " before {{other}}.", preview.Goal);
        var run = Service.Run(workflow.Id, new() { Input = input });
        Assert.Equal(preview.Goal, Rows.Get(run.CreatedTaskIds[1])!.Goal);
        Assert.Equal(workflow.Steps[1].Goal, Service.Get(workflow.Id)!.Steps[1].Goal);
    }

    [Fact]
    public void Invalid_input_bounds_or_scope_do_not_produce_a_misleading_review_or_queue()
    {
        var workflow = Service.Create(new() { Name = "Fixture", Steps = [new() { Goal = "{{input}} and again {{input}}" }] });
        Assert.Null(WorkflowStepEditor.PreviewRunStep(workflow, -1, "input"));
        Assert.Null(WorkflowStepEditor.PreviewRunStep(workflow, 1, "input"));
        foreach (var input in new[] { new string('x', 64_001), new string('x', 64_000) })
        {
            Assert.Null(WorkflowStepEditor.PreviewRunStep(workflow, 0, input));
            Assert.Throws<InvalidDataException>(() => Service.Run(workflow.Id, new() { Input = input }));
        }
        Assert.False(File.Exists(Path.Combine(_root.FullName, "orchestrator.db")));
        workflow.Steps[0].DependsOnStepIndexes.Add(0);
        Assert.Null(WorkflowStepEditor.PreviewRunStep(workflow, 0, string.Empty));
    }

    [Fact]
    public void Whitespace_only_result_is_refused_and_twinned_placeholders_are_not_recursively_consumed()
    {
        var workflow = Service.Create(new() { Name = "Fixture", Steps = [new() { Goal = "  {{input}}  " }] });
        Assert.Null(WorkflowStepEditor.PreviewRunStep(workflow, 0, "   "));
        Assert.Throws<InvalidDataException>(() => Service.Run(workflow.Id, new() { Input = "   " }));
        var preview = WorkflowStepEditor.PreviewRunStep(workflow, 0, "{{input}}")!;
        Assert.Equal("{{input}}", preview.Goal);
        Assert.False(File.Exists(Path.Combine(_root.FullName, "orchestrator.db")));
    }

    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _root.Delete(recursive: true); }
}
