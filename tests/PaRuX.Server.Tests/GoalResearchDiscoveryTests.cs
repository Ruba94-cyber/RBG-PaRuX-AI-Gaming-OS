using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchDiscoveryTests
{
    [Theory]
    [InlineData("fresh design trends", "sources.example.com", false)]
    [InlineData("fresh design trends", "https://sources.example.com/notes", true)]
    [InlineData("fresh design trends", "library.local", true)]
    [InlineData("first\nsecond", "sources.example.com", true)]
    [InlineData(" fresh design trends", "sources.example.com", true)]
    public async Task Discovery_does_not_dispatch_without_an_exact_reviewable_request(string text, string host, bool confirmed)
    {
        int calls = 0;
        await Assert.ThrowsAsync<InvalidGoalResearchRequestException>(() =>
            GoalResearchDiscovery.SearchAsync(new(text, host, confirmed), (_, _, _) =>
            {
                calls++;
                return Task.FromResult(new List<WebSearchResult>());
            }, default));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task A_reviewed_query_only_returns_distinct_links_from_its_exact_host()
    {
        string? dispatch = null;
        var result = await GoalResearchDiscovery.SearchAsync(new("recent design trends", "SOURCE.example.com", true), (phrase, limit, _) =>
        {
            dispatch = phrase;
            Assert.Equal(12, limit);
            return Task.FromResult(new List<WebSearchResult>
            {
                new() { Title = "Original research", Url = "https://source.example.com/news#source", Snippet = "Unverified snippet." },
                new() { Url = "https://source.example.com/news#another-section" },
                new() { Url = "https://other.example.com/news" },
                new() { Url = "https://sub.source.example.com/news" },
                new() { Url = "http://source.example.com/news" }
            });
        }, default);

        Assert.Equal("recent design trends site:source.example.com", dispatch);
        Assert.Equal("source.example.com", result.ApprovedHost);
        var lead = Assert.Single(result.Leads);
        Assert.Equal("https://source.example.com/news", lead.Url);
    }

    [Fact]
    public async Task Tracking_variants_share_a_slot_but_the_retained_link_and_functional_query_are_unchanged()
    {
        const string prefix = "https://source.example.com/article";
        const string first = prefix + "?topic=printing&utm_source=feed&edition=2";
        var result = await GoalResearchDiscovery.SearchAsync(new("design trends", "source.example.com", true),
            (_, _, _) => Task.FromResult(new List<WebSearchResult>
            {
                new() { Url = first + "#intro" },
                new() { Url = prefix + "?topic=printing&edition=2&gclid=other" },
                new() { Url = prefix + "?topic=printing&edition=2" },
                new() { Url = prefix + "?topic=printing&edition=3" },
                new() { Url = prefix + "?topic=printing&edition=2&utm_custom=kept" },
                new() { Url = prefix + "?edition=2&topic=printing" },
                new() { Url = "https://unapproved.example.com/article?topic=printing&edition=2" }
            }), default);

        Assert.Equal(new[] { first, prefix + "?topic=printing&edition=3",
            prefix + "?topic=printing&edition=2&utm_custom=kept",
            prefix + "?edition=2&topic=printing" }, result.Leads.Select(x => x.Url));
        Assert.Equal(first, GoalResearchDiscovery.ApprovePage(new("source.example.com", first, true)).AbsoluteUri);
    }

    [Fact]
    public async Task Cancellation_during_discovery_does_not_return_late_leads()
    {
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GoalResearchDiscovery.SearchAsync(new("design trends", "source.example.com", true), (_, _, ct) =>
            {
                stop.Cancel();
                Assert.True(ct.IsCancellationRequested);
                return Task.FromResult(new List<WebSearchResult> { new() { Url = "https://source.example.com/news" } });
            }, stop.Token));
    }
}
