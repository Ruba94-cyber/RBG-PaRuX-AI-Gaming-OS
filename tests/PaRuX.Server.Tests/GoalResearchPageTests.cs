using System.Net;
using System.Net.Http;
using System.Text;
using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchPageTests
{
    [Theory]
    [InlineData(false, "https://source.example.com/story")]
    [InlineData(true, "https://second.example.com/story")]
    [InlineData(true, "https://source.example.com/story#notes")]
    public void Reading_requires_confirming_one_exact_url_from_the_reviewed_domain(bool confirmed, string url) =>
        Assert.Throws<InvalidGoalResearchRequestException>(() =>
            GoalResearchDiscovery.ApprovePage(new GoalResearchPageRequest("source.example.com", url, confirmed)));

    [Fact]
    public async Task Exact_html_returns_a_bounded_excerpt_and_preserves_url_identity()
    {
        Uri approved = GoalResearchDiscovery.ApprovePage(new("source.example.com", "https://source.example.com/story", true));
        using var handler = new StaticResponse(HttpStatusCode.OK, new StringContent(
            "<html><head><title>Release notes</title><meta property='article:published_time' content='2002-03-04'></head><article><p>" + new string('s', 2600) + "</p></article></html>",
            Encoding.UTF8, "text/html"));
        using var client = new HttpClient(handler);
        GoalResearchPage page = await GoalResearchPageTransport.ReadAsync(client, approved,
            (content, ct) => content.ReadAsStringAsync(ct), default);

        Assert.Equal(1, handler.Calls);
        Assert.Equal(HttpMethod.Get, handler.Method);
        Assert.Equal(approved.AbsoluteUri, page.Url);
        Assert.Equal("Release notes", page.Title);
        Assert.Equal("2002-03-04", page.DeclaredPublication?.Value);
        Assert.True(page.RetrievedUtc.Year > 2002);
        Assert.True(page.Truncated);
        Assert.True(page.Excerpt.Length <= GoalResearchPageTransport.MaximumExcerptCharacters);
    }

    [Fact]
    public async Task A_normal_redirect_is_not_read_as_the_original_page()
    {
        Uri approved = GoalResearchDiscovery.ApprovePage(new("source.example.com", "https://source.example.com/story", true));
        using var handler = new StaticResponse(HttpStatusCode.MovedPermanently, new StringContent("Not the article"));
        using var client = new HttpClient(handler);
        int reads = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => GoalResearchPageTransport.ReadAsync(client, approved, (body, ct) =>
        {
            reads++;
            return body.ReadAsStringAsync(ct);
        }, default));
        Assert.Equal(1, handler.Calls);
        Assert.Equal(0, reads);
    }

    private sealed class StaticResponse(HttpStatusCode status, HttpContent body) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        internal HttpMethod? Method { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Method = request.Method;
            return Task.FromResult(new HttpResponseMessage(status) { RequestMessage = request, Content = body });
        }
    }
}
