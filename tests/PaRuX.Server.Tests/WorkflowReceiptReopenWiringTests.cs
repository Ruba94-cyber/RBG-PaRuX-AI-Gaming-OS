using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowReceiptReopenWiringTests
{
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
