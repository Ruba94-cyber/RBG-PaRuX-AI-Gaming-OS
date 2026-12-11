using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowRestorePreviousDraftTests
{
    private static WorkflowDto Draft(int version, string? parent = null) => new()
    {
        Id = Guid.NewGuid().ToString("N"), VersionNumber = version, PreviousVersionId = parent,
        Name = "Workflow v" + version, Description = "Description " + version,
        Steps =
        [
            new() { Name = "Find", Goal = "Find sources " + version, Role = "research" },
            new() { Name = "Check", Goal = "Check claims " + version, Role = "review" },
            new() { Name = "Write", Goal = "Write the report " + version, Role = "documentation", DependsOnStepIndexes = [1, 0] },
        ]
    };

    [Fact]
    public void The_adjacent_snapshot_admits_a_deep_steps_only_draft_on_the_current_head()
    {
        var older = Draft(2);
        var head = Draft(3, older.Id);
        Assert.True(WorkflowStepEditor.CanRestorePreviousSteps([older, head], head, older));
        var request = new CreateWorkflowRequest
        {
            Name = head.Name, Description = head.Description, PreviousVersionId = head.Id,
            Steps = WorkflowStepEditor.Copy(older.Steps)
        };
        request.Steps[0].Goal = "Revised locally";
        Assert.Equal("Find sources 2", older.Steps[0].Goal);
        Assert.Equal("Find sources 3", head.Steps[0].Goal);
        Assert.Equal(new[] { 1, 0 }, request.Steps[2].DependsOnStepIndexes);
        Assert.NotSame(older.Steps[2].DependsOnStepIndexes, request.Steps[2].DependsOnStepIndexes);
        var newVersion = Draft(4, head.Id);
        newVersion.Name = request.Name;
        newVersion.Description = request.Description;
        newVersion.Steps = WorkflowStepEditor.Copy(request.Steps);
        Assert.True(WorkflowStepEditor.ConfirmsSavedVersion(request, head, newVersion));
        newVersion.PreviousVersionId = older.Id;
        Assert.False(WorkflowStepEditor.ConfirmsSavedVersion(request, head, newVersion));
    }

    [Theory]
    [InlineData("new-successor")]
    [InlineData("same-id-replacement")]
    [InlineData("duplicate-source")]
    [InlineData("wrong-parent")]
    [InlineData("other-branch")]
    [InlineData("skipped-version")]
    [InlineData("invalid-steps")]
    [InlineData("no-source")]
    public void Stale_unrelated_or_ambiguous_lineage_cannot_open_or_save(string change)
    {
        var older = Draft(2);
        var head = Draft(3, older.Id);
        List<WorkflowDto> snapshot = [older, head];
        switch (change)
        {
            case "new-successor": snapshot.Add(Draft(4, head.Id)); break;
            case "same-id-replacement": snapshot[1] = Draft(3, older.Id); snapshot[1].Id = head.Id; break;
            case "duplicate-source": snapshot.Add(older); break;
            case "wrong-parent": head.PreviousVersionId = Guid.NewGuid().ToString("N"); break;
            case "other-branch": snapshot.Add(Draft(3, older.Id)); break;
            case "skipped-version": head.VersionNumber++; break;
            case "invalid-steps": older.Steps[0].DependsOnStepIndexes.Add(0); break;
            case "no-source": snapshot.Remove(older); break;
        }
        Assert.False(WorkflowStepEditor.CanRestorePreviousSteps(snapshot, head, older));
    }

    [Fact]
    public void The_store_preserves_both_old_versions_and_refuses_a_second_save_from_the_same_head()
    {
        using var root = new Scratch();
        var store = new PaRuX.Server.Workflow.WorkflowStore(root.Directory.FullName);
        var source = store.Create(Request(Draft(1), null));
        var head = store.Create(Request(Draft(2), source.Id));
        var restore = new CreateWorkflowRequest
        {
            Name = head.Name, Description = head.Description, PreviousVersionId = head.Id,
            Steps = WorkflowStepEditor.Copy(source.Steps)
        };
        var version = store.Create(restore);
        Assert.True(WorkflowStepEditor.ConfirmsSavedVersion(restore, head, version));
        Assert.Throws<InvalidDataException>(() => store.Create(restore));
        Assert.Equal("Find sources 1", store.Get(source.Id)!.Steps[0].Goal);
        Assert.Equal("Find sources 2", store.Get(head.Id)!.Steps[0].Goal);
        Assert.Equal("Find sources 1", store.Get(version.Id)!.Steps[0].Goal);
        Assert.Equal(head.Name, version.Name);
        Assert.Equal(3, store.List().Count);

        static CreateWorkflowRequest Request(WorkflowDto version, string? previousVersion) => new()
        {
            Name = version.Name, Description = version.Description, PreviousVersionId = previousVersion,
            Steps = WorkflowStepEditor.Copy(version.Steps)
        };
    }

    private sealed class Scratch : IDisposable
    {
        internal DirectoryInfo Directory { get; } = System.IO.Directory.CreateTempSubdirectory("workflow-restore-");
        public void Dispose()
        {
            using var pooled = new Microsoft.Data.Sqlite.SqliteConnection(
                PaRuX.Server.SqlitePoolIsolation.BuildConnectionString(Path.Combine(Directory.FullName, "workflows.db"),
                    Microsoft.Data.Sqlite.SqliteOpenMode.ReadWriteCreate, Microsoft.Data.Sqlite.SqliteCacheMode.Shared));
            Microsoft.Data.Sqlite.SqliteConnection.ClearPool(pooled);
            Directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_existing_editor_rechecks_lineage_before_sending_an_explicit_save()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("CreateOrReviseAsync(head, restoreStepsFrom: workflow)", view);
        Assert.Contains("ReferenceEquals(XamlRoot, editorRoot)", view);
        Assert.Contains("WorkflowStepEditor.Copy(restoreStepsFrom.Steps)", view);
        int check = view.IndexOf("if (!RestoreIsCurrent())", StringComparison.Ordinal);
        int dispatch = view.IndexOf("WorkflowClient.Current.CreateAsync(request", check, StringComparison.Ordinal);
        Assert.True(check >= 0 && dispatch > check);
        Assert.Contains("PreviousVersionId = previous?.Id", view[check..dispatch]);
        Assert.Contains("WorkflowStepEditor.ConfirmsSavedVersion(request, previous, receipt)", view[dispatch..]);
    }
}
