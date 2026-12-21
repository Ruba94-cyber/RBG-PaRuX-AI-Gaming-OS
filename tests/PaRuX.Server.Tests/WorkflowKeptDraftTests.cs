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

    [Fact]
    public void Imported_template_keeps_edited_contents_as_untrusted_local_v1_on_the_same_core()
    {
        WorkflowDto original = Previous();
        original.Id = "10000000000000000000000000000001";
        original.PreviousVersionId = "10000000000000000000000000000002";
        var parsed = Assert.IsType<CreateWorkflowRequest>(WorkflowTemplateExchange.Parse(
            Assert.IsType<string>(WorkflowTemplateExchange.Format(original))));
        Assert.Null(parsed.PreviousVersionId);
        parsed.Steps[1].Goal = "  updated offline excerpt  ";
        var captured = Assert.IsType<WorkflowKeptDraft>(WorkflowKeptDraft.CaptureImportedTemplate(
            Peer, parsed.Name + " revised", parsed.Description ?? "", parsed.Steps));
        parsed.Steps[1].Goal = "replacement";
        Assert.True(captured.IsImportedTemplate);
        Assert.True(captured.TryResolve(Peer, null, out WorkflowDto? previous));
        Assert.Null(previous);
        Assert.False(captured.TryResolve(Peer with { BootstrapUtcTicks = 99 }, null, out _));
        Assert.Equal("Existing revised", captured.Name);
        Assert.Equal("  updated offline excerpt  ", captured.OpenSteps()[1].Goal);
        Assert.Equal(new[] { 0 }, captured.OpenSteps()[1].DependsOnStepIndexes);
        Assert.False(WorkflowKeptDraft.Capture(Peer, null, parsed.Name, "", parsed.Steps)!.IsImportedTemplate);
        Assert.Null(WorkflowKeptDraft.CaptureImportedTemplate(Peer, new string('a', 128 * 1024 + 1), "", parsed.Steps));
    }

    [Fact]
    public void Workspace_preserves_the_untrusted_import_review_without_enabling_saved_copy_Keep()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("bool importedTemplate = imported is not null || resume?.Snapshot.IsImportedTemplate == true;", view);
        Assert.Contains("if (importedTemplate && (previous is not null || copyFrom is not null || restoreStepsFrom is not null)) return;", view);
        Assert.Contains("bool offersStarter = previous is null && copyFrom is null && !importedTemplate;", view);
        Assert.Contains("Title = importedTemplate ? T(\"Review imported template\"", view);
        Assert.Contains("bool canKeep = copyFrom is null &&", view);
        Assert.Contains("WorkflowKeptDraft.CaptureImportedTemplate(editorPeer!, name.Text, description.Text, steps)", view);
    }

    [Fact]
    public void Restored_Keep_wiring_reopens_the_edit_and_checks_the_same_basis_at_explicit_save()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("resume?.Snapshot.OpenSteps() ?? (restoreStepsFrom is not null", view);
        Assert.Contains("resume?.Snapshot.Restoration", view);
        int start = view.IndexOf("bool canKeep =", StringComparison.Ordinal);
        int keep = view.IndexOf("dialog.SecondaryButtonClick +=", start, StringComparison.Ordinal);
        int save = view.IndexOf("dialog.PrimaryButtonClick +=", keep, StringComparison.Ordinal);
        int dispatch = view.IndexOf("WorkflowClient.Current.SaveAuthoringDraftAsync", save, StringComparison.Ordinal);
        Assert.True(start >= 0 && keep > start && save > keep && dispatch > save);
        Assert.Contains("WorkflowKeptDraft.CaptureRestored", view[keep..save]);
        Assert.DoesNotContain("WorkflowClient.", view[keep..save]);
        Assert.Contains("!RestoreIsCurrent() || !RestorationReviewCurrent() || !ResumeMatchesCurrent()", view[save..dispatch]);
        Assert.Contains("if (!RestorationReviewCurrent())", view[save..dispatch]);
        Assert.Contains("kept.Snapshot.TryResolve(editorPeer, _workflowHistory, out _)", view[dispatch..]);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("source-changed", false)]
    [InlineData("head-changed", false)]
    [InlineData("source-removed", false)]
    [InlineData("branch", false)]
    [InlineData("new-head", false)]
    [InlineData("core-changed", false)]
    public void Kept_historical_steps_reopen_only_from_exact_current_lineage_without_overwriting_edits(string change, bool allowed)
    {
        const string sourceId = "10000000000000000000000000000001";
        const string headId = "10000000000000000000000000000002";
        const string competingId = "10000000000000000000000000000003";
        var source = Previous();
        source.Id = sourceId;
        source.PreviousVersionId = null;
        source.VersionNumber = 1;
        var head = Previous();
        head.Id = headId;
        head.PreviousVersionId = sourceId;
        List<WorkflowDto> entries = [source, head];
        var history = new WorkflowAuthoringSnapshot(Peer, entries);
        var reviewedSource = history.Rows[0];
        var reviewedHead = history.Rows[1];
        // Reflect the new entrypoints so this same baseline comparator can compile
        // against the pre-feature source without supplying a compatibility implementation.
        const System.Reflection.BindingFlags internalStatic =
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        var reviewType = typeof(WorkflowKeptDraft).GetNestedType("RestorationReview", System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(reviewType);
        var review = reviewType.GetMethod("Capture", internalStatic)!.Invoke(null, [Peer, history, reviewedHead, reviewedSource]);
        Assert.NotNull(review);
        var edited = WorkflowStepEditor.Copy(reviewedSource.Steps);
        edited[1].Goal = "  new draft text  ";
        var keepMethod = typeof(WorkflowKeptDraft).GetMethod("CaptureRestored", internalStatic)!;
        var kept = Assert.IsType<WorkflowKeptDraft>(keepMethod.Invoke(null, [review, Peer, history, reviewedHead, "Edited", "", edited]));
        edited[1].Goal = "transient editor update";
        Assert.Equal("draft", reviewedSource.Steps[1].Goal);
        Assert.Equal("draft", reviewedHead.Steps[1].Goal);
        Assert.Equal("  new draft text  ", kept.OpenSteps()[1].Goal);
        Assert.Equal(new[] { 0 }, kept.OpenSteps()[1].DependsOnStepIndexes);

        switch (change)
        {
            case "source-changed": source.Steps[0].Goal = "different saved bytes"; break;
            case "head-changed": head.Steps[0].Goal = "different head"; break;
            case "source-removed": entries.Remove(source); break;
            case "branch": entries.Add(new() { Id = competingId, PreviousVersionId = sourceId, VersionNumber = 2 }); break;
            case "new-head": entries.Add(new() { Id = competingId, PreviousVersionId = headId, VersionNumber = 3 }); break;
        }
        var current = change == "core-changed" ? Peer with { BootstrapUtcTicks = 99 } : Peer;
        var observed = new WorkflowAuthoringSnapshot(current, entries);
        Assert.Equal(allowed, kept.TryResolve(current, observed, out var exact));
        Assert.Equal(allowed ? headId : null, exact?.Id);
        Assert.Equal(allowed, keepMethod.Invoke(null, [review, current, observed, observed.Rows.Single(row => row.Id == headId),
            "Edited again", "", edited]) is WorkflowKeptDraft);
        Assert.Null(kept.DetachSuperseded(current, observed, out var successor));
        Assert.Null(successor);
        Assert.Equal("  new draft text  ", kept.OpenSteps()[1].Goal);
    }

    [Theory]
    [InlineData("fresh-same-history", true)]
    [InlineData("peer-changed", false)]
    [InlineData("wrong-history-peer", false)]
    [InlineData("edit-exists", false)]
    [InlineData("aliased-successor", false)]
    [InlineData("aliased-basis", false)]
    [InlineData("unrelated-legacy-row", true)]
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
            scenario switch
            {
                "missing-row" => [],
                "edit-exists" => [after, newer],
                "aliased-successor" => [after, new WorkflowDto
                    { Id = "workflow-v3", PreviousVersionId = after.Id.ToUpperInvariant(), VersionNumber = 3 }],
                "aliased-basis" => [after, new WorkflowDto { Id = after.Id.ToUpperInvariant(), Steps = after.Steps }],
                "unrelated-legacy-row" => [after, new WorkflowDto { Id = "WORKFLOW-V9", PreviousVersionId = "WORKFLOW-V8" }],
                _ => [after]
            });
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

    [Theory]
    [InlineData("exact", true)]
    [InlineData("missing-basis", false)]
    [InlineData("missing-successor", false)]
    [InlineData("wrong-core", false)]
    [InlineData("wrong-history", false)]
    [InlineData("changed-basis", false)]
    [InlineData("alternate-successor", false)]
    [InlineData("invalid-version", false)]
    [InlineData("aliased-id", false)]
    [InlineData("invalid-successor", false)]
    public void An_exact_superseded_kept_revision_can_be_detached_without_saving_or_rebasing(
        string scenario, bool allowed)
    {
        var directory = Directory.CreateTempSubdirectory("parux-kept-draft-");
        try
        {
            var database = new PaRuX.Server.Workflow.WorkflowStore(directory.FullName);
            List<WorkflowStepTemplate> baseSteps =
            [
                new() { Name = "first", Goal = "Summarize local notes", Role = "documentation" },
                new() { Name = "second", Goal = "Check wording", Role = "review" },
                new() { Name = "draft", Goal = "Write a private draft", DependsOnStepIndexes = [1, 0] }
            ];
            WorkflowDto Create(string name, string? previous = null) =>
                database.Create(new CreateWorkflowRequest { Name = name, Steps = baseSteps, PreviousVersionId = previous });
            var prior = Create("Original");
            var unsent = WorkflowStepEditor.Copy(baseSteps);
            unsent[2].Goal = "  Local notes only  ";
            var kept = Assert.IsType<WorkflowKeptDraft>(
                WorkflowKeptDraft.Capture(Peer, database.Get(prior.Id), "  unsent ", "  unfinished  ", unsent));
            var successor = Create("Separately saved successor", prior.Id);
            var priorRead = database.Get(prior.Id)!;
            var successorRead = database.Get(successor.Id)!;
            var replacementPeer = Peer with { BootstrapUtcTicks = 99 };
            List<WorkflowDto> presented = [priorRead, successorRead];
            switch (scenario)
            {
                case "missing-basis": presented.Remove(priorRead); break;
                case "missing-successor": presented.Remove(successorRead); break;
                case "changed-basis": priorRead.Steps[2].DependsOnStepIndexes.Reverse(); break;
                case "alternate-successor":
                    presented.Add(new WorkflowDto
                    {
                        Id = Guid.NewGuid().ToString("N"), PreviousVersionId = prior.Id,
                        VersionNumber = successor.VersionNumber, Steps = baseSteps
                    });
                    break;
                case "invalid-version": successorRead.VersionNumber += 1; break;
                case "aliased-id":
                    presented.Add(new WorkflowDto { Id = prior.Id.ToUpperInvariant(), Steps = baseSteps });
                    break;
                case "invalid-successor": successorRead.Steps.Clear(); break;
            }
            var history = new WorkflowAuthoringSnapshot(scenario == "wrong-history" ? replacementPeer : Peer, presented);

            var detached = kept.DetachSuperseded(scenario == "wrong-core" ? replacementPeer : Peer, history,
                out var exactSuccessor);
            Assert.Equal(allowed, detached is not null);
            Assert.Equal(allowed ? successor.Id : null, exactSuccessor?.Id);
            if (detached is not null)
            {
                Assert.False(kept.TryResolve(Peer, history, out _));
                Assert.True(detached.TryResolve(Peer, null, out var previous));
                Assert.Null(previous);
                Assert.Equal("  unsent ", detached.Name);
                Assert.Equal("  unfinished  ", detached.Description);
                var reopened = detached.OpenSteps();
                Assert.Equal("  Local notes only  ", reopened[2].Goal);
                Assert.Equal(new[] { 1, 0 }, reopened[2].DependsOnStepIndexes);
                reopened[2].Goal = "Only in the editor";
                Assert.Equal("  Local notes only  ", kept.OpenSteps()[2].Goal);
            }

            if (exactSuccessor is not null)
            {
                var reread = database.Get(successor.Id)!;
                Assert.True(WorkflowKeptDraft.SameVersion(reread, exactSuccessor));
                // A fresh history can retain the same canonical ID yet show a different
                // ordered definition or timestamp. It is not the approved successor.
                reread.Steps[2].DependsOnStepIndexes.Reverse();
                Assert.False(WorkflowKeptDraft.SameVersion(reread, exactSuccessor));
                reread = database.Get(successor.Id)!;
                reread.UpdatedUtc = reread.UpdatedUtc.AddTicks(1);
                Assert.False(WorkflowKeptDraft.SameVersion(reread, exactSuccessor));
                successorRead.Steps.Clear(); // The bound snapshot does not alias the UI DTO.
                Assert.True(WorkflowKeptDraft.SameVersion(database.Get(successor.Id), exactSuccessor));
            }

            Assert.Equal(2, database.List().Count);
            Assert.Equal(prior.Id, database.Get(successor.Id)!.PreviousVersionId);
            Assert.Equal("Write a private draft", database.Get(prior.Id)!.Steps[2].Goal);
        }
        finally
        {
            PaRuX.Server.SqlitePoolIsolation.ClearDatabasePools(Path.Combine(directory.FullName, "workflows.db"));
            Directory.Delete(directory.FullName, recursive: true);
        }
    }

    [Fact]
    public void Workspace_detachment_requires_explicit_consent_and_the_same_read_only_successor()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = view.IndexOf("detachSuperseded.Click +=", StringComparison.Ordinal);
        int end = view.IndexOf("_keptDraftActions.Children.Add(resumeDraft);", begin, StringComparison.Ordinal);
        string handler = view[begin..end];
        int consent = handler.IndexOf("await confirmation.ShowAsync() != ContentDialogResult.Primary", StringComparison.Ordinal);
        int read = handler.IndexOf("ReadAuthoringHistoryAsync(", StringComparison.Ordinal);
        int ownership = handler.IndexOf("!OwnsReview()", read, StringComparison.Ordinal);
        int replace = handler.IndexOf("!ReplaceKeptEditorDraft(kept, new(detached, root))", StringComparison.Ordinal);
        Assert.True(consent >= 0 && consent < read && read < ownership && ownership < replace);
        Assert.Contains("DefaultButton = ContentDialogButton.Close", handler);
        Assert.Contains("reviewed.Core, allowInitialStart: false", handler);
        Assert.Contains("!WorkflowKeptDraft.SameVersion(currentSuccessor, reviewedSuccessor)", handler);
        Assert.Contains("ReferenceEquals(_workflowHistory, reviewed) && ReferenceEquals(_keptEditorDraft, kept)", handler);
        Assert.DoesNotContain("SaveAuthoringDraftAsync", handler);
        Assert.DoesNotContain("CreateOrReviseAsync", handler);
        Assert.DoesNotContain("RunWorkflowRequest", handler);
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
