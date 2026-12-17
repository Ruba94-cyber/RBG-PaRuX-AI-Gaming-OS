using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingReviewExclusionRetentionTests
{
    private const string Summary = "src/one.cs | 2 +-\nsrc/two.cs | 1 +";
    private const string TaskId = "review-fixture";
    private const string Destination = "sample/worktree";
    private static readonly string Fingerprint = new('a', 64);
    private static readonly string Replacement = new('b', 64);

    private static CodingTaskReviewModel Prior(bool excludeAll = false)
    {
        var model = CodingTaskReviewModel.Parse(Summary, Fingerprint);
        model.RestoreExactExclusions(null, TaskId, Destination, Fingerprint);
        if (excludeAll) model.RejectAll();
        else Assert.True(model.SetFileAccepted("src/one.cs", false));
        return model;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Exact_refresh_keeps_exclusions_without_reusing_previous_model(bool excludeAll)
    {
        var prior = Prior(excludeAll);
        var current = CodingTaskReviewModel.Parse(Summary, Fingerprint);
        Assert.True(current.RestoreExactExclusions(prior, TaskId, Destination, Fingerprint));
        Assert.NotSame(prior, current);
        Assert.Equal(prior.GetRejectedPaths(), current.GetRejectedPaths());
        Assert.Equal(excludeAll ? 0 : 1, current.AcceptedCount);
        prior.AcceptAll();
        Assert.Equal(excludeAll ? 2 : 1, current.RejectedCount);
    }

    [Theory]
    [InlineData("task")]
    [InlineData("destination")]
    [InlineData("ambiguous destination")]
    [InlineData("different snapshot")]
    [InlineData("remote receipt disagrees")]
    [InlineData("no remote receipt")]
    [InlineData("no observation")]
    [InlineData("empty rows")]
    [InlineData("path case")]
    [InlineData("order")]
    [InlineData("summary")]
    public void Changed_or_unproven_evidence_never_transfers_old_exclusions(string scenario)
    {
        var prior = Prior();
        string? summary = scenario switch
        {
            "path case" => Summary.Replace("one.cs", "One.cs", StringComparison.Ordinal),
            "order" => string.Join("\n", Summary.Split('\n').Reverse()),
            "summary" => Summary.Replace("2 +-", "4 ++--", StringComparison.Ordinal),
            "empty rows" => "",
            _ => Summary
        };
        string? observation = scenario switch
        {
            "different snapshot" => Replacement,
            "no observation" => null,
            _ => Fingerprint
        };
        var current = CodingTaskReviewModel.Parse(summary, observation);
        Assert.False(current.RestoreExactExclusions(prior, scenario == "task" ? "another-task" : TaskId,
            scenario switch { "destination" => "sample/other", "ambiguous destination" => null, _ => Destination },
            scenario switch
            {
                "remote receipt disagrees" or "different snapshot" => Replacement,
                "no remote receipt" => null,
                _ => Fingerprint
            }));
        Assert.Empty(current.GetRejectedPaths());
    }

    [Fact]
    public void Retirement_or_partial_row_mutation_never_replays_exclusions()
    {
        var prior = Prior();
        prior.Files[1].Summary = "changed after rendering";
        var current = CodingTaskReviewModel.Parse(Summary, Fingerprint);
        Assert.False(current.RestoreExactExclusions(prior, TaskId, Destination, Fingerprint));
        Assert.Empty(current.GetRejectedPaths());

        var retired = CodingTaskReviewModel.Parse(Summary, Fingerprint);
        Assert.False(retired.RestoreExactExclusions(prior, TaskId, null, Fingerprint));
        retired.RejectAll();
        Assert.False(current.RestoreExactExclusions(retired, TaskId, Destination, Fingerprint));
        Assert.Empty(current.GetRejectedPaths());
    }

    [Fact]
    public void Refresh_uses_same_message_key_but_replaces_the_apply_review_model()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string ui = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ChatView.NativeCodingHandoff.cs"));
        int load = ui.IndexOf("_codingTaskReviewModels.TryGetValue(message, out CodingTaskReviewModel? priorReview)", StringComparison.Ordinal);
        int restore = ui.IndexOf("reviewModel.RestoreExactExclusions(priorReview", StringComparison.Ordinal);
        int replace = ui.IndexOf("_codingTaskReviewModels[message] = reviewModel", StringComparison.Ordinal);
        Assert.True(load >= 0 && restore > load && replace > restore);
        Assert.Contains("TryGetVerifiedWorkspaceFingerprint(task, message.CodeTaskId)", ui[restore..replace], StringComparison.Ordinal);
        Assert.Contains("if (task is not null && !canReviewForApply) _codingTaskReviewModels.Remove(message)", ui, StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(reviewModel, current)", ui, StringComparison.Ordinal);
    }
}
