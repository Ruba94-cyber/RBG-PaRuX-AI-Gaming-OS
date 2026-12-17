using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowReceiptReopenWiringTests
{
    [Fact]
    public void Delayed_legacy_queue_status_belongs_only_to_the_latest_visible_review_visit()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        int retire = view.IndexOf("private void ClearRetainedRunReview()", StringComparison.Ordinal);
        int owns = view.IndexOf("private bool OwnsRunReviewVisit", StringComparison.Ordinal);
        int review = view.IndexOf("object runReviewVisit = _runReviewVisit = new object();", StringComparison.Ordinal);
        int receipt = view.IndexOf("bool OwnsLegacyStatus() => OwnsRunReviewVisit(runReviewVisit, reviewRoot);", StringComparison.Ordinal);
        int request = view.IndexOf("await legacyReview.ConfirmOnceAsync(PaRuXServerController.TryReadReviewedCoreIdentity", StringComparison.Ordinal);
        Assert.True(retire >= 0 && owns > retire && review > owns && receipt > review && request > receipt);
        Assert.Contains("_runReviewVisit = null;", view[retire..owns]);
        Assert.Contains("ReferenceEquals(_runReviewVisit, visit) && IsLoaded && Visibility == Visibility.Visible", view[owns..review]);
        Assert.Contains("&& OwnsRunReviewVisit(runReviewVisit, reviewRoot);", view[review..receipt]);
        Assert.Contains("if (!OwnsLegacyStatus()) return;", view[receipt..request]);
        int end = view.IndexOf("private async Task DeleteLeafAsync(", request, StringComparison.Ordinal);
        string result = view[request..end];
        Assert.Contains("if (!OwnsReviewedRunCore())", view[receipt..request]);
        Assert.Contains("legacyWait.Cancel()", view[receipt..request]);
        Assert.Contains("if (!OwnsLegacyStatus() || !ReferenceEquals(_workflowHistory, reviewedHistory)) return;", result);
        Assert.Contains("confirmedLegacy && OwnsReviewedRunCore()", result);
        Assert.Contains(": unconfirmed;", result);
    }

    [Fact]
    public void New_recoverable_approval_uses_exact_displayed_history_before_creating_the_nonce()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        string controller = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "PaRuXServerController.cs"));
        Assert.Contains("WorkflowAuthoringSnapshot? reviewedHistory = _workflowHistory;", view);
        Assert.Contains("ReferenceEquals(_workflowHistory, reviewedHistory)", view);
        Assert.Contains("reviewedHistory.Owns(workflow)", view);
        Assert.Contains("TryReadReviewedCoreIdentity() == reviewedHistory.Core", view);

        int guard = view.IndexOf("TryCaptureWorkflowQueueSession(reviewedHistory.Core)", StringComparison.Ordinal);
        int nonce = view.IndexOf("submitted = new WorkflowQueueAttempt(workflowId, reviewedInput, stepCount)", StringComparison.Ordinal);
        Assert.True(guard >= 0 && nonce > guard);
        Assert.Contains("return;", view[guard..nonce]);
        Assert.Contains("session = captured;", view[guard..nonce]);
        Assert.DoesNotContain("TryCaptureWorkflowQueueSession()", view);
        Assert.Contains("WorkflowQueueSession.CaptureReviewed(reviewedCore, ReadWorkflowQueueIdentity", controller);
        Assert.Contains("WorkflowQueueSession.SendAttestedAsync", controller);
    }

    [Fact]
    public void Reopen_is_explicit_local_read_only_and_retires_when_leaving_the_workspace()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        int entry = view.IndexOf("_reviewLastRun.Click +=", StringComparison.Ordinal);
        Assert.True(entry >= 0);
        string click = view[entry..view.IndexOf("body.Children.Add(_reviewLastRun);", entry, StringComparison.Ordinal)];
        Assert.Contains("!ReferenceEquals(XamlRoot, retained.Root)", click);
        Assert.Contains("await RunAsync(retained.Workflow, retained)", click);
        Assert.DoesNotContain("TryCaptureWorkflowQueueSession", click);
        Assert.DoesNotContain("submitted.Input", click);
        Assert.Contains("Unloaded += (_, _) => ClearRetainedRunReview();", view);
        Assert.Contains("if (Visibility != Visibility.Visible) ClearRetainedRunReview();", view);

        int start = view.IndexOf("private async Task RunAsync(WorkflowDto workflow, RetainedRunReview? reopened)", StringComparison.Ordinal);
        Assert.True(start > entry);
        string scope = view[start..view.IndexOf("private async Task DeleteLeafAsync(", start, StringComparison.Ordinal)];
        Assert.Contains("IsPrimaryButtonEnabled = reopened is null", scope);
        Assert.Contains("DefaultButton = reopened is null ? ContentDialogButton.Primary : ContentDialogButton.Close", scope);
        Assert.Contains("session = reopened?.Session", scope);
        Assert.Contains("submitted = reopened?.Attempt", scope);
        Assert.Contains("if (reopened is not null || busy || submitted is not null || !OwnsReview()) return;", scope);
        Assert.Contains("await SendAsync(check: true);", scope);
        Assert.Contains("if (reopened is not null || resultOfDialog != ContentDialogResult.Primary", scope);
        Assert.Contains("new RetainedRunReview(workflow, reviewRoot, session, submitted)", scope);
    }
}
