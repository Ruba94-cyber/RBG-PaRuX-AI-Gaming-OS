using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class IndependentWorkflowCopyTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("workflow-copy-fixture-");

    [Fact]
    public void Archived_version_can_seed_a_separate_v1_without_revising_or_queuing_the_original()
    {
        var store = new WorkflowStore(_root.FullName);
        var original = store.Create(new() { Name = "Fixture", Steps = Steps(), Description = "Original annotation" });
        var next = store.Create(new() { Name = "Successor", Steps = Steps(), PreviousVersionId = original.Id });
        var exactVersion = store.Get(original.Id)!;
        var draft = WorkflowStepEditor.CopySavedStepsAsNewDraft(exactVersion)!;
        Assert.Equal(new[] { 1, 0 }, draft[2].DependsOnStepIndexes);
        Assert.Equal("A literal {{input}} goal", draft[0].Goal);
        Assert.Equal("review", draft[2].Role);
        draft[0].Goal = "Edited only in new copy";
        draft[2].DependsOnStepIndexes.RemoveAt(0);
        var request = new CreateWorkflowRequest { Name = "Separate copy", Steps = draft, Description = exactVersion.Description };
        var created = store.Create(request);
        Assert.True(WorkflowStepEditor.ConfirmsIndependentCopy(request, original.Id, created));
        Assert.Null(created.PreviousVersionId);
        Assert.Equal(1, created.VersionNumber);
        Assert.Equal(original.Id, store.Get(next.Id)!.PreviousVersionId);
        Assert.Equal("A literal {{input}} goal", store.Get(original.Id)!.Steps[0].Goal);
        Assert.Equal(new[] { 1, 0 }, store.Get(original.Id)!.Steps[2].DependsOnStepIndexes);
        Assert.False(File.Exists(Path.Combine(_root.FullName, "orchestrator.db")));
    }

    [Fact]
    public void Invalid_saved_structure_is_not_copied_or_silently_normalized()
    {
        var source = new WorkflowDto { Id = Guid.NewGuid().ToString("N"), VersionNumber = 3, Steps = Steps() };
        source.Steps[2].DependsOnStepIndexes = [2];
        Assert.Null(WorkflowStepEditor.CopySavedStepsAsNewDraft(source));
        Assert.Equal(2, Assert.Single(source.Steps[2].DependsOnStepIndexes));
        source.Steps[2].DependsOnStepIndexes = [0, 0];
        Assert.Null(WorkflowStepEditor.CopySavedStepsAsNewDraft(source));
        source.Steps[2].DependsOnStepIndexes = [1, 0];
        source.Id = "ambiguous";
        Assert.Null(WorkflowStepEditor.CopySavedStepsAsNewDraft(source));
    }

    [Fact]
    public void Copy_receipt_refuses_original_alias_unreviewed_lineage_and_changed_edges()
    {
        string original = Guid.NewGuid().ToString("N");
        var submitted = new CreateWorkflowRequest { Name = "Copy", Steps = Steps() };
        var received = new WorkflowDto
        {
            Id = original.ToUpperInvariant(), Name = submitted.Name, Steps = WorkflowStepEditor.Copy(submitted.Steps)
        };
        Assert.False(WorkflowStepEditor.ConfirmsIndependentCopy(submitted, original, received));
        received.Id = Guid.NewGuid().ToString("N");
        received.PreviousVersionId = original;
        Assert.False(WorkflowStepEditor.ConfirmsIndependentCopy(submitted, original, received));
        received.PreviousVersionId = null;
        received.Steps[2].DependsOnStepIndexes.Reverse();
        Assert.False(WorkflowStepEditor.ConfirmsIndependentCopy(submitted, original, received));
        received.Steps[2].DependsOnStepIndexes.Reverse();
        Assert.True(WorkflowStepEditor.ConfirmsIndependentCopy(submitted, original, received));
    }

    private static List<WorkflowStepTemplate> Steps() =>
    [
        new() { Name = "First", Goal = "A literal {{input}} goal", Role = "planner" },
        new() { Name = "Second", Goal = "An inert second goal" },
        new() { Name = "Final", Goal = "An inert final goal", Role = "review", DependsOnStepIndexes = [1, 0] }
    ];

    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _root.Delete(recursive: true); }
}
