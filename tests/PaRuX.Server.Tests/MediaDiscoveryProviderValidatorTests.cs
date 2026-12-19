using System.Net;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaDiscoveryProviderValidatorTests
{
    private static readonly MediaSearchQuery Query = new("text-to-image", "downloads", [], 1);

    [Theory]
    [InlineData("")]
    [InlineData("\"saved\"")]
    [InlineData("W/\"saved\"")]
    public async Task Matching_or_omitted_304_validator_can_reuse_the_page(string responseTag)
    {
        using var http = new HttpClient(new Stub(request =>
        {
            Assert.Equal("W/\"saved\"", Assert.Single(request.Headers.GetValues("If-None-Match")));
            var response = new HttpResponseMessage(HttpStatusCode.NotModified);
            if (responseTag.Length != 0) response.Headers.TryAddWithoutValidation("ETag", responseTag);
            return response;
        }));
        MediaSearchPage page = await Provider(http).SearchAsync(Query, "W/\"saved\"", default);
        Assert.True(page.NotModified);
        Assert.Equal("W/\"saved\"", page.ETag);
    }

    [Theory]
    [InlineData("\"different\"", null)]
    [InlineData("\"SAVED\"", null)]
    [InlineData("invalid", null)]
    [InlineData("*", null)]
    [InlineData("\"saved\"", "\"saved\"")]
    public async Task Contradictory_or_ambiguous_304_cannot_renew_the_page(string first, string? second)
    {
        using var http = new HttpClient(new Stub(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.NotModified);
            response.Headers.TryAddWithoutValidation("ETag", second is null ? [first] : new[] { first, second });
            return response;
        }));
        var error = await Assert.ThrowsAsync<MediaDiscoveryFetchException>(() =>
            Provider(http).SearchAsync(Query, "W/\"saved\"", default));
        Assert.Equal("unverified_search_not_modified", error.Code);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("invalid")]
    [InlineData("\"saved\", \"different\"")]
    public async Task Invalid_cached_validator_refetches_without_a_condition(string invalid)
    {
        using var http = new HttpClient(new Stub(request =>
        {
            Assert.False(request.Headers.Contains("If-None-Match"));
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
            response.Headers.TryAddWithoutValidation("ETag", "\"fresh\"");
            return response;
        }));
        MediaSearchPage page = await Provider(http).SearchAsync(Query, invalid, default);
        Assert.False(page.NotModified);
        Assert.Equal("\"fresh\"", page.ETag);
    }

    [Theory]
    [InlineData("*", null)]
    [InlineData("invalid", null)]
    [InlineData("\"first\"", "\"second\"")]
    public async Task Whole_response_body_is_read_but_ambiguous_validator_is_not_saved(string first, string? second)
    {
        using var http = new HttpClient(new Stub(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
            response.Headers.TryAddWithoutValidation("ETag", second is null ? [first] : new[] { first, second });
            return response;
        }));
        MediaSearchPage page = await Provider(http).SearchAsync(Query, null, default);
        Assert.False(page.NotModified);
        Assert.Null(page.ETag);
    }

    private static HuggingFaceMediaDiscoveryProvider Provider(HttpClient http) => new(http, "https://huggingface.co");

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
