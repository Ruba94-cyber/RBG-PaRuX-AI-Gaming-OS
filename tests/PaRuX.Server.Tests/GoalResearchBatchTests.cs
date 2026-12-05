using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchBatchTests
{
    [Theory]
    [InlineData(true, "library.local", 2)]
    [InlineData(true, "ONE.example.com", 2)]
    [InlineData(false, "second.example.com", 2)]
    [InlineData(true, "second.example.com", 7)]
    public async Task Invalid_scope_or_missing_confirmation_never_partially_searches(bool approved, string nextHost, int limit)
    {
        int searches = 0;
        var scope = new GoalResearchScope("report design trends", ["one.example.com", nextHost], limit);
        await Assert.ThrowsAsync<InvalidGoalResearchRequestException>(() =>
            GoalResearchBatch.RunAsync(new(scope, approved), (_, _, _) =>
            {
                searches++; return Task.FromResult(new List<WebSearchResult>());
            }, ReadFixture, default));
        Assert.Equal(0, searches);
    }

    [Fact]
    public async Task One_approval_reads_distinct_candidates_across_hosts_without_a_callback_for_further_approval()
    {
        var scope = new GoalResearchScope("report design trends", ["one.example.com", "second.example.com"], 3);
        List<string> requests = [];
        GoalResearchBatchResult report = await GoalResearchBatch.RunAsync(new(scope, true), (phrase, _, _) =>
        {
            string host = phrase.Split("site:")[1];
            Assert.Equal("report design trends site:" + host, phrase);
            return Task.FromResult(new List<WebSearchResult>
            {
                new() { Url = "https://not-approved.example.com/story" },
                new() { Url = $"https://{host}/first" },
                new() { Url = $"https://{host}/second" }
            });
        }, (page, _) =>
        {
            Assert.True(page.ConfirmPageRead);
            requests.Add(page.Url);
            return Task.FromResult(new GoalResearchPage(page.Url, "Fixture", page.Url.EndsWith("/first")
                ? "The same reported event." : "A different observation.", false, DateTimeOffset.UtcNow));
        }, default);

        Assert.Equal(new[]
        {
            "https://one.example.com/first", "https://second.example.com/first", "https://one.example.com/second"
        }.AsEnumerable(), requests);
        Assert.Equal(3, report.AttemptedPages);
        Assert.Equal(2, report.Pages.Count);
        Assert.Equal(1, report.DuplicateExcerpts);
    }

    [Fact]
    public async Task Cancellation_stops_the_batch_without_reading_further_pages()
    {
        using var stop = new CancellationTokenSource();
        var scope = new GoalResearchScope("report design trends", ["one.example.com"], 4);
        int reads = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GoalResearchBatch.RunAsync(new(scope, true),
            (_, _, _) => Task.FromResult(new List<WebSearchResult>
            {
                new() { Url = "https://one.example.com/first" }, new() { Url = "https://one.example.com/second" }
            }), (page, ct) =>
            {
                reads++;
                stop.Cancel();
                return ReadFixture(page, ct);
            }, stop.Token));
        Assert.Equal(1, reads);
    }

    private static Task<GoalResearchPage> ReadFixture(GoalResearchPageRequest page, CancellationToken ct) =>
        Task.FromResult(new GoalResearchPage(page.Url, "Fixture", "The page described one release.", false, DateTimeOffset.UtcNow));
}
