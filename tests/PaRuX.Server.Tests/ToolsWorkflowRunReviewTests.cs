using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ToolsWorkflowRunReviewTests
{
    private const string First = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Second = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private static readonly WorkflowQueueIdentity Peer = new(new Uri("http://127.0.0.1:4140/"),
        "fixture", 14, 10, 20, "synthetic-image", "synthetic-bootstrap");

    private static WorkflowDto Row(string id = First, int version = 2) => new()
    {
        Id = id, VersionNumber = version, Name = "Same title", Description = "Ordinary description",
        Steps = [new() { Name = "Read", Goal = "Read {{input}}" },
                 new() { Name = "Draft", Goal = "Draft text", DependsOnStepIndexes = [0] }]
    };

    [Fact]
    public async Task The_selected_version_not_the_newer_same_title_queues_the_exact_frozen_input_only_once()
    {
        var selected = Row();
        var newer = Row(Second, 3);
        var history = new WorkflowAuthoringSnapshot(Peer, [newer, selected]);
        var review = Assert.IsType<WorkflowToolsRunReview>(WorkflowToolsRunReview.Capture(history, selected, Peer));
        Assert.Equal(2, review.Version);
        Assert.Equal("Same title", review.Name);
        Assert.True(review.IsCurrent(history, Peer));
        const string exactInput = "  sample\r\ntext  ";
        var attempt = Assert.IsType<WorkflowLegacyQueueReview>(review.FreezeInput(exactInput));
        int sends = 0;
        Task<WorkflowRunResult?> Dispatch(WorkflowQueueIdentity actual, WorkflowLegacyQueueReview frozen, CancellationToken _)
        {
            sends++;
            Assert.Equal(Peer, actual);
            Assert.Equal(First, frozen.WorkflowId);
            Assert.Equal(exactInput, frozen.Input);
            return Task.FromResult<WorkflowRunResult?>(new WorkflowRunResult
            {
                WorkflowId = First, CreatedTaskIds = [First, Second]
            });
        }
        Assert.True(await attempt.ConfirmOnceAsync(() => Peer, Dispatch, default));
        Assert.False(await attempt.ConfirmOnceAsync(() => Peer, Dispatch, default));
        Assert.Equal(1, sends);
    }

    [Theory]
    [InlineData("snapshot replaced")]
    [InlineData("core replaced")]
    [InlineData("version changed")]
    [InlineData("step edited")]
    [InlineData("edges changed")]
    [InlineData("name changed")]
    public void Replacing_history_core_or_reviewed_row_data_retires_the_review(string drift)
    {
        var selected = Row();
        var history = new WorkflowAuthoringSnapshot(Peer, [selected]);
        var review = Assert.IsType<WorkflowToolsRunReview>(WorkflowToolsRunReview.Capture(history, selected, Peer));
        WorkflowQueueIdentity current = Peer;
        switch (drift)
        {
            case "snapshot replaced": history = new(Peer, [selected]); break;
            case "core replaced": current = Peer with { ProcessStartUtcTicks = Peer.ProcessStartUtcTicks + 1 }; break;
            case "version changed": selected.VersionNumber++; break;
            case "step edited": selected.Steps[0].Goal = "Not previously reviewed"; break;
            case "edges changed": selected.Steps[1].DependsOnStepIndexes.Clear(); break;
            case "name changed": selected.Name = "Changed"; break;
        }

        Assert.False(review.IsCurrent(history, current));
    }

    [Fact]
    public void A_borrowed_clone_ambiguous_identity_or_missing_peer_cannot_open_the_review()
    {
        var selected = Row();
        var history = new WorkflowAuthoringSnapshot(Peer, [selected]);
        Assert.Null(WorkflowToolsRunReview.Capture(history, Row(), Peer));
        Assert.Null(WorkflowToolsRunReview.Capture(history, selected, null));
        Assert.Null(WorkflowToolsRunReview.Capture(history, selected, Peer with { OwnerToken = "different-fixture" }));
        Assert.Null(WorkflowToolsRunReview.Capture(new(Peer, [selected, Row(First.ToUpperInvariant())]), selected, Peer));

        selected.Steps[0].DependsOnStepIndexes.Add(1);
        Assert.Null(WorkflowToolsRunReview.Capture(history, selected, Peer));
    }

    [Fact]
    public void Tools_only_publishes_the_attested_history_and_dispatches_after_an_exact_current_explicit_approval()
    {
        string? root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "PaRuX.sln"))) root = Path.GetDirectoryName(root);
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root, "src", "PaRuX.App", "Views", "ToolsAutomationView.cs"));
        Assert.Contains("_workflowRefresh.Retire();", view);
        Assert.Contains("if (Visibility != Visibility.Visible) RetireWorkflowScope();", view);
        Assert.Contains("_workflowRefresh.RunAsync(", view);
        Assert.Contains("ReadAuthoringHistoryAsync(null, allowInitialStart: true, ct)", view);
        Assert.Contains("PaRuXServerController.TryReadReviewedCoreIdentity() != history.Core", view);
        Assert.Contains("Workflow history could not be verified", view);
        Assert.Contains("workflow.Name + \" · v\" + workflow.VersionNumber", view);
        Assert.Contains("await RunWorkflowAsync(history, workflow)", view);
        Assert.Contains("_displayedWorkflows = history;", view);
        Assert.DoesNotContain("WorkflowClient.Current.ListAsync", view);
        Assert.DoesNotContain("WorkflowClient.Current.RunAsync", view);
        int input = view.IndexOf("submission = review.FreezeInput(reviewedInput)", StringComparison.Ordinal);
        int dispatch = view.IndexOf("await submission.ConfirmOnceAsync(", StringComparison.Ordinal);
        Assert.True(input >= 0 && dispatch > input);
        string admission = view[input..dispatch];
        Assert.Contains("decision != ContentDialogResult.Primary", admission);
        Assert.Contains("if (!ExactReview())", admission);
        Assert.Contains("WorkflowQueueSession.SendAttestedLegacyAsync, visit.Token", view[dispatch..]);
        Assert.Contains("confirmed && ExactReview()", view[dispatch..]);
        Assert.Contains("ContentDialogButton.Close", view[..input]);
    }
}
