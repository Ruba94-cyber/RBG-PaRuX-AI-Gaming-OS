using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MultiRepositoryReadOnlyReviewTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("parux-multi-review-fixture-");
    private string Aggregate => Path.Combine(_temp.FullName, "aggregate");
    private string OriginalA => Path.Combine(_temp.FullName, "origin-a");
    private string OriginalB => Path.Combine(_temp.FullName, "origin-b");
    private string CommonA => Path.Combine(_temp.FullName, "metadata-a");
    private string CommonB => Path.Combine(_temp.FullName, "metadata-b");
    private string WorktreeA => Path.Combine(Aggregate, "primary");
    private string WorktreeB => Path.Combine(Aggregate, "other");

    public void Dispose() => _temp.Delete(true);

    [Theory]
    [InlineData("changed")]
    [InlineData("untracked")]
    [InlineData("clean")]
    public async Task Exact_authorities_yield_the_complete_read_only_diff_summary(string kind)
    {
        var snapshot = await ObserveAsync((directory, args, count) =>
        {
            if (args[0] == "status" && directory == WorktreeA && kind != "clean")
                return new(true, kind == "changed" ? " M sample.txt\n" : "?? sample.txt\n");
            if (args[0] == "diff" && directory == WorktreeA && kind == "changed")
                return new(true, " sample.txt | 1 +\n");
            return Valid(directory, args);
        });

        Assert.True(snapshot.Review.Success, snapshot.Review.Error);
        Assert.Equal(kind != "clean", snapshot.Review.HasChanges);
        Assert.Equal(2, snapshot.Review.Repositories.Count);
        Assert.Equal(kind == "clean" ? 0 : 1, snapshot.Review.Repositories[0].ChangedFiles);
        Assert.Equal(8, snapshot.Calls.Count(call => call.Args[0] == "rev-parse"));
        Assert.All(snapshot.Calls.Where(call => call.Args[0] == "diff"), call =>
        {
            Assert.Contains("--no-ext-diff", call.Args);
            Assert.Contains("--no-textconv", call.Args);
        });
        Assert.DoesNotContain(OriginalA, snapshot.Review.DiffStat);
    }

    [Theory]
    [InlineData("wrong-common-directory")]
    [InlineData("wrong-top-level")]
    [InlineData("different-worktree-after")]
    [InlineData("different-target-after")]
    [InlineData("status-failed")]
    [InlineData("diff-failed")]
    [InlineData("oversize-diff")]
    [InlineData("contradictory-clean")]
    public async Task Wrong_or_incomplete_alias_observations_never_publish_another_alias_partially(string scenario)
    {
        var snapshot = await ObserveAsync((directory, args, count) =>
        {
            if (directory == WorktreeA && args[0] == "status")
                return new(true, " M sample.txt\n");
            if (directory == WorktreeA && args[0] == "diff")
                return new(true, "sample-visible-only-if-complete.txt | 1 +\n");
            if (directory == WorktreeB)
            {
                if (args[0] == "rev-parse")
                {
                    if (scenario == "wrong-common-directory" || (scenario == "different-worktree-after" && count > 1))
                        return new(true, directory + "\n" + CommonA);
                    if (scenario == "wrong-top-level") return new(true, OriginalA + "\n" + CommonB);
                }
                if (args[0] == "status" && scenario == "status-failed")
                    return new(false, "private-data-canary");
                if (args[0] == "diff" && scenario == "diff-failed")
                    return new(false, "private-data-canary");
                if (args[0] == "diff" && scenario == "oversize-diff")
                    return new(true, new string('x', 8_193));
                if (args[0] == "diff" && scenario == "contradictory-clean")
                    return new(true, "different-snapshot.txt | 1 +\n");
            }
            if (directory == OriginalB && scenario == "different-target-after" && count > 1)
                return new(true, directory + "\n" + CommonA);
            return Valid(directory, args);
        });

        Assert.False(snapshot.Review.Success);
        Assert.False(snapshot.Review.HasChanges);
        var row = Assert.Single(snapshot.Review.Repositories);
        Assert.Equal("other", row.Alias);
        Assert.Empty(snapshot.Review.DiffStat);
        Assert.DoesNotContain("private-data-canary", row.Error!);
        Assert.DoesNotContain("sample-visible-only-if-complete", row.Error!);
        if (scenario is "wrong-common-directory" or "wrong-top-level")
            Assert.DoesNotContain(snapshot.Calls, call => call.Directory == WorktreeB && call.Args[0] is "diff" or "status");
    }

    [Fact]
    public async Task Review_capture_keeps_only_a_bounded_overflow_sentinel()
    {
        using var valid = new StringReader(new string('j', 65_536));
        Assert.Equal(65_536, (await MultiRepositoryApplyService.ReadReviewOutputAsync(valid)).Length);
        using var tooLarge = new StringReader(new string('j', 150_000));
        Assert.Equal(65_537, (await MultiRepositoryApplyService.ReadReviewOutputAsync(tooLarge)).Length);
        Assert.Equal(-1, tooLarge.Read());
    }

    private MultiRepositoryApplyService.MultiRepositoryReviewProbe Valid(string directory, string[] args) =>
        new(true, args[0] == "rev-parse"
            ? directory + "\n" + (directory == OriginalA || directory == WorktreeA ? CommonA : CommonB) + "\n"
            : string.Empty);

    private async Task<(MultiRepositoryReviewResult Review, List<(string Directory, string[] Args)> Calls)> ObserveAsync(
        Func<string, string[], int, MultiRepositoryApplyService.MultiRepositoryReviewProbe> response)
    {
        foreach (string path in new[] { OriginalA, OriginalB, CommonA, CommonB, WorktreeA, WorktreeB })
            Directory.CreateDirectory(path);
        var calls = new List<(string Directory, string[] Args)>();
        var result = await MultiRepositoryApplyService.ReviewWithReadOnlyProbeAsync(
            new AgentRepositorySetDto
            {
                TaskId = "fixture",
                Repositories = [new() { Alias = "primary", WorkspaceRoot = OriginalA, IsPrimary = true },
                    new() { Alias = "other", WorkspaceRoot = OriginalB }]
            }, Aggregate,
            (directory, ct, args) =>
            {
                ct.ThrowIfCancellationRequested();
                calls.Add((directory, args));
                return Task.FromResult(response(directory, args,
                    calls.Count(item => item.Directory == directory && item.Args[0] == args[0])));
            }, CancellationToken.None);
        return (result, calls);
    }
}
