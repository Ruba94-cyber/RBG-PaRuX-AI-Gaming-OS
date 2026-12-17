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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Borrowed_kept_snapshot_survives_cancel_or_hidden_visit_until_an_exact_explicit_replacement(bool hidden)
    {
        var previous = Previous();
        var first = Assert.IsType<WorkflowKeptDraft>(WorkflowKeptDraft.Capture(Peer, previous, "original", "", previous.Steps));
        WorkflowKeptDraft? slot = null;
        Assert.True(WorkflowKeptDraft.ReplaceExactSlot(ref slot, null, first));
        List<WorkflowStepTemplate> borrowed = first.OpenSteps();
        borrowed[0].Goal = "only in the open editor";
        if (hidden)
            Assert.False(first.TryResolve(null, null, out _)); // retired visit, no slot transition
        Assert.Same(first, slot);
        Assert.Equal("read", slot!.OpenSteps()[0].Goal);

        var revised = Assert.IsType<WorkflowKeptDraft>(WorkflowKeptDraft.Capture(Peer, previous, "updated", "", borrowed));
        Assert.True(WorkflowKeptDraft.ReplaceExactSlot(ref slot, first, revised));
        Assert.False(WorkflowKeptDraft.ReplaceExactSlot(ref slot, first, null));
        Assert.Equal("only in the open editor", slot!.OpenSteps()[0].Goal);
    }

    [Fact]
    public void Only_the_exact_borrowed_slot_can_be_consumed_and_late_completion_cannot_restore_or_overwrite_it()
    {
        var first = Assert.IsType<WorkflowKeptDraft>(WorkflowKeptDraft.Capture(Peer, null, "original", "", Previous().Steps));
        var newer = Assert.IsType<WorkflowKeptDraft>(WorkflowKeptDraft.Capture(Peer, null, "newer", "", Previous().Steps));
        WorkflowKeptDraft? slot = first;
        Assert.True(WorkflowKeptDraft.ReplaceExactSlot(ref slot, first, null));
        Assert.Null(slot);
        Assert.False(WorkflowKeptDraft.ReplaceExactSlot(ref slot, first, first)); // attempted restore after uncertain receipt
        Assert.True(WorkflowKeptDraft.ReplaceExactSlot(ref slot, null, newer));
        Assert.False(WorkflowKeptDraft.ReplaceExactSlot(ref slot, first, null)); // delayed old Save
        Assert.False(WorkflowKeptDraft.ReplaceExactSlot(ref slot, null, first)); // delayed new-draft Keep from before replacement
        Assert.Same(newer, slot);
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

    [Fact]
    public void Workspace_borrows_kept_slot_while_open_then_consumes_only_at_exact_first_save_or_replaces_on_keep()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = view.IndexOf("bool canKeep =", StringComparison.Ordinal);
        int opened = view.IndexOf("dialog.Opened +=", begin, StringComparison.Ordinal);
        int closed = view.IndexOf("dialog.Closed +=", opened, StringComparison.Ordinal);
        string open = view[opened..closed];
        Assert.Contains("resumeAdmitted = true;", open);
        Assert.DoesNotContain("SetKeptEditorDraft(", open);
        Assert.DoesNotContain("ReplaceKeptEditorDraft(", open);
        int consume = view.IndexOf("!ReplaceKeptEditorDraft(resume, null)", closed, StringComparison.Ordinal);
        int once = view.IndexOf("submitted = true;", closed, StringComparison.Ordinal);
        int dispatch = view.IndexOf("SaveAuthoringDraftAsync", closed, StringComparison.Ordinal);
        Assert.True(consume > closed && consume < once && once < dispatch);
        Assert.Contains("if (saving || submitted || refreshRequired)", view[closed..consume]);
        int returnKeep = view.IndexOf("result == ContentDialogResult.Secondary && keepOnReturn", dispatch, StringComparison.Ordinal);
        Assert.True(returnKeep > dispatch);
        Assert.DoesNotContain("ReplaceKeptEditorDraft(", view[dispatch..returnKeep]);
        Assert.Contains("ReplaceKeptEditorDraft(resume, kept)", view[returnKeep..]);
    }

}
