using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowKeptDraftTests
{
    private static readonly WorkflowQueueIdentity Peer = new(new Uri("http://127.0.0.1:4123/"),
        "fixture-only", 10, 20, 30, "fixture-core", "fixture-bootstrap");

    private static WorkflowDto Previous() => new()
    {
        Id = "workflow-v2", PreviousVersionId = "workflow-v1", VersionNumber = 2,
        Name = "Existing", Description = "Original", CreatedUtc = DateTime.UnixEpoch, UpdatedUtc = DateTime.UnixEpoch,
        Steps = [new() { Name = "one", Goal = "read" }, new() { Name = "two", Goal = "draft", DependsOnStepIndexes = [0] }]
    };

    [Fact]
    public void Keeping_an_incomplete_draft_retains_raw_text_and_ordered_inputs_without_reusing_mutable_steps()
    {
        List<WorkflowStepTemplate> draftSteps =
        [
            new() { Name = " first  ", Goal = "" },
            new() { Name = "second", Goal = "value\ud800" },
            new() { Name = "third", Goal = "  finish  ", DependsOnStepIndexes = [1, 0] }
        ];
        var draft = Assert.IsType<WorkflowKeptDraft>(WorkflowKeptDraft.Capture(Peer, null, " ", "  ", draftSteps));
        draftSteps[2].DependsOnStepIndexes.Reverse();
        draftSteps[1].Goal = "changed";
        Assert.True(draft.TryResolve(Peer, null, out var previous));
        Assert.Null(previous);
        Assert.Equal(" ", draft.Name);
        Assert.Equal("  ", draft.Description);
        var editing = draft.OpenSteps();
        Assert.Equal(" first  ", editing[0].Name);
        Assert.Equal("value\ud800", editing[1].Goal);
        Assert.Equal(new[] { 1, 0 }, editing[2].DependsOnStepIndexes);
        editing[2].DependsOnStepIndexes.Clear();
        Assert.Equal(new[] { 1, 0 }, draft.OpenSteps()[2].DependsOnStepIndexes);
    }

    [Theory]
    [InlineData("fresh-same-history", true)]
    [InlineData("peer-changed", false)]
    [InlineData("wrong-history-peer", false)]
    [InlineData("edit-exists", false)]
    [InlineData("different-goal", false)]
    [InlineData("missing-row", false)]
    public void Reopening_requires_the_same_attested_peer_and_exact_current_revision(string scenario, bool allowed)
    {
        var before = Previous();
        var draft = Assert.IsType<WorkflowKeptDraft>(WorkflowKeptDraft.Capture(Peer, before, "", "", before.Steps));
        var after = Previous();
        var newer = new WorkflowDto { Id = "workflow-v3", PreviousVersionId = after.Id, VersionNumber = 3 };
        var replacement = Peer with { BootstrapUtcTicks = 99 };
        if (scenario == "different-goal") after.Steps[1].Goal = "changed";
        var snapshot = new WorkflowAuthoringSnapshot(scenario == "wrong-history-peer" ? replacement : Peer,
            scenario switch { "missing-row" => [], "edit-exists" => [after, newer], _ => [after] });
        Assert.Equal(allowed, draft.TryResolve(scenario == "peer-changed" ? replacement : Peer, snapshot, out var basis));
        if (allowed)
        {
            Assert.NotSame(before, basis);
            Assert.Same(after, basis);
        }
        else Assert.Null(basis);
    }

    [Fact]
    public void A_draft_larger_than_the_private_session_budget_is_not_kept()
    {
        Assert.Null(WorkflowKeptDraft.Capture(Peer, null, "large", "",
            [new() { Goal = new string('x', 132_000) }]));
    }

    [Fact]
    public void Workspace_keeps_only_an_unsent_draft_and_never_uses_its_keep_action_to_dispatch()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int from = view.IndexOf("dialog.SecondaryButtonClick +=", view.IndexOf("bool canKeep =", StringComparison.Ordinal), StringComparison.Ordinal);
        int to = view.IndexOf("dialog.PrimaryButtonClick +=", from, StringComparison.Ordinal);
        Assert.True(from >= 0 && to > from);
        string keep = view[from..to];
        Assert.Contains("saving || submitted || refreshRequired", keep);
        Assert.Contains("!OwnsSaveVisit() || !SameAuthoringCore() || !ResumeMatchesCurrent()", keep);
        Assert.Contains("WorkflowKeptDraft.Capture(editorPeer!, previous, name.Text, description.Text, steps)", keep);
        Assert.DoesNotContain("SaveAuthoringDraftAsync", keep);
        Assert.Contains("result == ContentDialogResult.Secondary && keepOnReturn is { } kept && !submitted", view);
    }
}
