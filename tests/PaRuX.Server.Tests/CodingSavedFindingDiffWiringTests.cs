using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingSavedFindingDiffWiringTests
{
    [Fact]
    public void Published_finding_has_a_separate_owned_read_only_saved_action()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.NativeCodingHandoff.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = source.IndexOf("private async Task ViewSavedCodingDiffAsync", StringComparison.Ordinal);
        int end = source.IndexOf("AgentTaskDto fresh = ", begin, StringComparison.Ordinal);
        string owned = source[begin..end];
        Assert.Contains("ownsFindingOffer?.Invoke() == true", owned);
        Assert.Contains("trigger.Unloaded += Unload;", owned);
        Assert.Contains("finding.ReadOwnedAsync(taskId, expectedResult, expectedDiff, OwnsExactReview", owned);
        Assert.Contains("token => AgentOrchestratorClient.ReadReviewedDispatchTaskAsync(peer, taskId, token)", owned);
        Assert.Contains("BuildSavedFindingDiffDialog(anchor, exactFinding, finding.Target)", owned);
        Assert.Contains("return; // A saved finding never opens the all-file browser or the live worktree.", owned);
        Assert.DoesNotContain("ReviewSingleFileHunksAsync", owned);
        Assert.DoesNotContain("ResolveTaskWorktreeAsync", owned);
        Assert.DoesNotContain("RunGit", owned);
        Assert.DoesNotContain("ApplyReviewedChangesAsync", owned);
        Assert.Contains("rows.Children.Contains(savedFinding)", source);
        Assert.Contains("IsVisibleSavedFindingOwner(savedFinding, panel, currentCard)", source);
        Assert.Contains("node is UIElement { Visibility: not Visibility.Visible }", source);
        Assert.Contains("ReferenceEquals(node, this)) return foundCard", source);
        Assert.Contains("finding is null ? PaRuXServerController.TryReadReviewedCoreIdentity() : renderedFindingPeer", owned);
        Assert.Contains("OwnsSavedOffer, renderedPeer", source);
        Assert.Contains("CodingSavedFindingOffer.MatchesRenderedReview(task, reviewed, taskId)", source);
        Assert.Contains("reviewedTaskPeer = observedPeer", source);
        Assert.Contains("reviewedTaskPeer == lastReviewedTaskPeer", source);
        Assert.Contains("ReferenceEquals(region.FindingsFileFilterControl, filter)", source);
        int dialog = source.IndexOf("private static ContentDialog BuildSavedFindingDiffDialog", end, StringComparison.Ordinal);
        int next = source.IndexOf("private sealed class CodingPublishedReviewRegion", dialog, StringComparison.Ordinal);
        string exactDialog = source[dialog..next];
        Assert.Contains("Text = finding.ExactFileDiff, IsReadOnly = true", exactDialog);
        Assert.DoesNotContain("PrimaryButtonText", exactDialog);
    }
}
