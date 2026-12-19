using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowSaveReceiptTests
{
    private static readonly WorkflowDto Parent = new() { Id = "legacy-parent", VersionNumber = 3 };
    private static CreateWorkflowRequest Request(string? predecessor = "legacy-parent") => new()
    {
        Name = "Public fixture",
        Description = "Description",
        PreviousVersionId = predecessor,
        Steps =
        [
            new() { Name = "Read", Goal = "Read {{input}}" },
            new() { Name = "Check", Goal = "Check", Role = "review" },
            new() { Name = "Write", Goal = "Write\nexactly", Role = "documentation", DependsOnStepIndexes = [1, 0, 1] }
        ]
    };

    private static WorkflowDto Receipt(CreateWorkflowRequest request, int version = 4) => new()
    {
        Id = "88c3336a2f6744de9081b843acd19507",
        Name = request.Name,
        Description = request.Description,
        PreviousVersionId = request.PreviousVersionId,
        VersionNumber = version,
        Steps = WorkflowStepEditor.Copy(request.Steps)
    };

    [Fact]
    public void Exact_receipt_allows_only_the_existing_first_occurrence_dependency_normalization()
    {
        var request = Request();
        var receipt = Receipt(request);
        receipt.Steps[2].DependsOnStepIndexes = [1, 0];
        Assert.True(WorkflowStepEditor.ConfirmsSavedVersion(request, Parent, receipt));
        Assert.Equal(new[] { 1, 0, 1 }, request.Steps[2].DependsOnStepIndexes);
        receipt.Steps[2].DependsOnStepIndexes = [0, 1];
        Assert.False(WorkflowStepEditor.ConfirmsSavedVersion(request, Parent, receipt));
    }

    [Fact]
    public void A_new_root_has_no_predecessor_and_version_one()
    {
        var request = Request(null);
        var receipt = Receipt(request, version: 1);
        receipt.Steps[2].DependsOnStepIndexes = [1, 0];
        Assert.True(WorkflowStepEditor.ConfirmsSavedVersion(request, null, receipt));
        receipt.PreviousVersionId = string.Empty;
        Assert.False(WorkflowStepEditor.ConfirmsSavedVersion(request, null, receipt));
    }

    [Theory]
    [InlineData("id")]
    [InlineData("same-as-parent")]
    [InlineData("version")]
    [InlineData("predecessor")]
    [InlineData("name")]
    [InlineData("description")]
    [InlineData("order")]
    [InlineData("goal")]
    [InlineData("role")]
    [InlineData("null-dependencies")]
    public void An_unrelated_or_incomplete_success_response_cannot_confirm_the_edit(string defect)
    {
        var request = Request();
        var receipt = Receipt(request);
        receipt.Steps[2].DependsOnStepIndexes = [1, 0];
        WorkflowDto parent = Parent;
        switch (defect)
        {
            case "id": receipt.Id = Guid.Empty.ToString("N"); break;
            case "same-as-parent":
                parent = new WorkflowDto { Id = receipt.Id, VersionNumber = 3 };
                receipt.PreviousVersionId = request.PreviousVersionId = receipt.Id;
                break;
            case "version": receipt.VersionNumber = 5; break;
            case "predecessor": receipt.PreviousVersionId = "other-parent"; break;
            case "name": receipt.Name = "Another draft"; break;
            case "description": receipt.Description = null; break;
            case "order": (receipt.Steps[0], receipt.Steps[1]) = (receipt.Steps[1], receipt.Steps[0]); break;
            case "goal": receipt.Steps[2].Goal = "Write exactly"; break;
            case "role": receipt.Steps[2].Role = "review"; break;
            case "null-dependencies": receipt.Steps[2].DependsOnStepIndexes = null!; break;
        }
        Assert.False(WorkflowStepEditor.ConfirmsSavedVersion(request, parent, receipt));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    public void Matching_malformed_graphs_are_not_save_confirmation(int badIndex)
    {
        var request = Request();
        request.Steps[0].DependsOnStepIndexes = [badIndex];
        var receipt = Receipt(request);
        receipt.Steps[2].DependsOnStepIndexes = [1, 0];
        Assert.False(WorkflowStepEditor.ConfirmsSavedVersion(request, Parent, receipt));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Noncanonical_new_id_or_matching_invalid_goal_cannot_confirm_save(bool badId)
    {
        var request = Request();
        if (!badId) request.Steps[0].Goal = " ";
        var receipt = Receipt(request);
        if (badId) receipt.Id = receipt.Id.ToUpperInvariant();
        receipt.Steps[2].DependsOnStepIndexes = [1, 0];
        Assert.False(WorkflowStepEditor.ConfirmsSavedVersion(request, Parent, receipt));
    }

    [Fact]
    public void Workflow_dialog_requires_exact_receipt_before_success_and_displays_only_the_submitted_snapshot_on_failure()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        int validation = view.IndexOf("ConfirmsSavedVersion(request, previous, receipt)", StringComparison.Ordinal);
        Assert.True(validation >= 0);
        int assignment = view.IndexOf("created = receipt;", validation, StringComparison.Ordinal);
        Assert.True(assignment > validation);
        Assert.Contains("submittedCopy.Text = JsonSerializer.Serialize(request, JsonOptions);", view);
        Assert.Contains("dialog.IsPrimaryButtonEnabled = !submitted && !refreshRequired && OwnsSaveVisit() && SameAuthoringCore()", view);
        Assert.Contains("Content = submittedCopy, Visibility = Visibility.Collapsed", view);
    }
    [Fact]
    public void A_retired_editor_cannot_submit_or_adopt_a_receipt_and_keeps_recovery_text()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        int a = view.IndexOf("private async Task CreateOrReviseAsync(", StringComparison.Ordinal);
        int b = view.IndexOf("private void ClearRetainedRunReview()", a, StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a);
        string editor = view[a..b];
        int dispatch = editor.IndexOf("await WorkflowClient.Current.SaveAuthoringDraftAsync", StringComparison.Ordinal);
        int before = editor.IndexOf("if (!OwnsSaveVisit())", StringComparison.Ordinal);
        int after = editor.IndexOf("if (!OwnsSaveVisit() || !SameAuthoringCore())", dispatch, StringComparison.Ordinal);
        int adopt = editor.IndexOf("created = receipt;", StringComparison.Ordinal);
        Assert.True(before >= 0 && dispatch > before && after > dispatch && adopt > after);
        Assert.Contains("CancellationTokenSource.CreateLinkedTokenSource(saveVisit.Token)", editor);
        Assert.Contains("if (Visibility != Visibility.Visible) RetireEditorVisit();", editor);
        Assert.Contains("OnRangeUnloaded(object sender, RoutedEventArgs args) => RetireEditorVisit()", editor);
        Assert.Contains("saveVisit.Cancel();", editor);
        Assert.Contains("if (!ownsReturn) return;", editor);
        Assert.Contains("submittedCopy.Text = JsonSerializer.Serialize(request, JsonOptions);", editor);
    }

}
