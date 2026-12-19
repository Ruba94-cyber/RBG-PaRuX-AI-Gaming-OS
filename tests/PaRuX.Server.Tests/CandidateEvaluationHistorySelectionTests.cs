using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateEvaluationHistorySelectionTests
{
    [Fact]
    public void AmbiguousNewestHistoryDoesNotReplaceCurrentStatusOrFallBack()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int from = view.IndexOf("private void ReconcileCandidateJobHistory(", StringComparison.Ordinal);
        int to = view.IndexOf("private async Task<bool> TryReconcileCandidateJobHistoryForStartAsync(", from, StringComparison.Ordinal);
        string reconcile = view[from..to];
        int unique = reconcile.IndexOf("newest[0].StartedUtc == newest[1].StartedUtc) continue;", StringComparison.Ordinal);
        int write = reconcile.IndexOf("_candidateJobIds[group.Key] = incoming.JobId;", StringComparison.Ordinal);
        Assert.True(unique >= 0 && write > unique);
        Assert.Contains("status.JobId == id.ToString(\"N\")", reconcile);
        Assert.Contains("id != Guid.Empty", reconcile);
    }
}
