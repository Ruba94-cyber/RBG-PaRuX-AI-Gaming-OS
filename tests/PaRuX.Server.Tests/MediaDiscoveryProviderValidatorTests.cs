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

    [Theory]
    [InlineData(HttpStatusCode.PartialContent, null)]
    [InlineData(HttpStatusCode.OK, "bytes 0-1/500")]
    [InlineData(HttpStatusCode.OK, "malformed")]
    [InlineData(HttpStatusCode.Accepted, null)]
    [InlineData(HttpStatusCode.NotModified, "bytes 0-1/500")]
    public async Task Search_cannot_publish_or_renew_a_partial_catalogue_page(HttpStatusCode status, string? range)
    {
        using var http = new HttpClient(new Stub(_ => CatalogPage(status, range)));
        var error = await Assert.ThrowsAsync<MediaDiscoveryFetchException>(() =>
            Provider(http).SearchAsync(Query, "\"saved\"", default));
        Assert.Equal(status == HttpStatusCode.NotModified ? "unverified_search_not_modified" : "incomplete_catalogue_page",
            error.Code);
    }

    [Theory]
    [InlineData(HttpStatusCode.PartialContent, null)]
    [InlineData(HttpStatusCode.OK, "bytes 0-1/500")]
    [InlineData(HttpStatusCode.OK, "malformed")]
    public async Task Tree_cannot_treat_a_partial_file_listing_as_complete(HttpStatusCode status, string? range)
    {
        using var http = new HttpClient(new Stub(_ => CatalogPage(status, range)));
        var error = await Assert.ThrowsAsync<MediaDiscoveryFetchException>(() =>
            Provider(http).ListFilesAsync("fixture/image", new string('a', 40), default));
        Assert.Equal("incomplete_catalogue_page", error.Code);
    }

    private static HttpResponseMessage CatalogPage(HttpStatusCode status, string? range)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent("[]") };
        response.Headers.TryAddWithoutValidation("ETag", "\"saved\"");
        if (range is not null) response.Content.Headers.TryAddWithoutValidation("Content-Range", range);
        return response;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Valid_publisher_cursor_keeps_the_exact_bounded_discovery_query(bool relative)
    {
        int calls = 0;
        using var http = new HttpClient(new Stub(request =>
        {
            Assert.False(request.Headers.Contains("If-None-Match"));
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
            if (++calls == 1)
            {
                Uri uri = request.RequestUri!;
                string reordered = string.Join('&', uri.Query[1..].Split('&').Reverse());
                string prefix = relative ? "?" : uri.GetLeftPart(UriPartial.Path) + "?";
                response.Headers.TryAddWithoutValidation("Link", "<" + prefix + reordered + "&cursor=opaque%2B%2F%3D>; rel=\"next\"");
            }
            else
                Assert.Contains("cursor=opaque%2B%2F%3D", request.RequestUri!.Query);
            return response;
        }));
        MediaSearchPage page = await Provider(http).SearchAsync(Query with { MaxPages = 2 }, "\"saved\"", default);
        Assert.False(page.NotModified);
        Assert.Null(page.ETag);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Cursor_only_link_reapplies_the_exact_first_page_query()
    {
        int calls = 0;
        string original = string.Empty;
        using var http = new HttpClient(new Stub(request =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
            if (++calls == 1)
            {
                original = request.RequestUri!.AbsoluteUri;
                response.Headers.TryAddWithoutValidation("Link", "<https://huggingface.co/api/models?cursor=abc>; rel=\"next\"");
            }
            else
                Assert.Equal(original + "&cursor=abc", request.RequestUri!.AbsoluteUri);
            return response;
        }));
        await Provider(http).SearchAsync(Query with { MaxPages = 2, Filters = ["safetensors"], Search = "image model" }, null, default);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Production_hub_expand_alias_preserves_the_original_projection()
    {
        int calls = 0;
        string original = string.Empty;
        using var http = new HttpClient(new Stub(request =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
            if (++calls == 1)
            {
                original = request.RequestUri!.AbsoluteUri;
                string publisherUri = original.Replace("expand[]=", "expand=", StringComparison.Ordinal)
                    .Replace("expand%5B%5D=", "expand=", StringComparison.Ordinal);
                Assert.Contains("&expand=downloads", publisherUri);
                response.Headers.TryAddWithoutValidation("Link", "<" + publisherUri + "&cursor=opaque%3D>; rel=\"next\"");
            }
            else
                Assert.Equal(original + "&cursor=opaque%3D", request.RequestUri!.AbsoluteUri);
            return response;
        }));
        await Provider(http).SearchAsync(Query with { MaxPages = 2, Filters = ["safetensors"] }, null, default);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("path")]
    [InlineData("filter")]
    [InlineData("sort")]
    [InlineData("tag")]
    [InlineData("authority")]
    [InlineData("userinfo")]
    [InlineData("fragment")]
    [InlineData("no-cursor")]
    [InlineData("empty-cursor")]
    [InlineData("ambiguous-cursor")]
    [InlineData("fake-parameter")]
    [InlineData("changed-projection")]
    [InlineData("mixed-projection")]
    public async Task A_publisher_link_cannot_switch_the_search_being_cached(string change)
    {
        int calls = 0;
        var query = Query with { MaxPages = 2, Filters = ["safetensors"], Search = "image model" };
        using var http = new HttpClient(new Stub(request =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
            if (++calls != 1) return response;
            string original = request.RequestUri!.AbsoluteUri;
            string next = change switch
            {
                "path" => original.Replace("/api/models?", "/api/datasets?") + "&cursor=abc",
                "filter" => original.Replace("filter=safetensors", "filter=comfyui") + "&cursor=abc",
                "sort" => original.Replace("sort=downloads", "sort=trendingScore") + "&cursor=abc",
                "tag" => original.Replace("pipeline_tag=text-to-image", "pipeline_tag=text-to-video") + "&cursor=abc",
                "authority" => original.Replace("huggingface.co", "hf.co") + "&cursor=abc",
                "userinfo" => original.Replace("huggingface.co", "untrusted@huggingface.co") + "&cursor=abc",
                "fragment" => original + "&cursor=abc#ignored",
                "no-cursor" => original,
                "empty-cursor" => original + "&cursor=",
                "ambiguous-cursor" => original + "&cursor=abc&cursor=def",
                "changed-projection" => original.Replace("expand[]=", "expand=").Replace("expand%5B%5D=", "expand=")
                    .Replace("&expand=disabled", "&expand=siblings") + "&cursor=abc",
                "mixed-projection" => original.Replace("expand[]=private", "expand=private")
                    .Replace("expand%5B%5D=private", "expand=private") + "&cursor=abc",
                _ => original.Replace("sort=downloads", "sort%3Ddownloads") + "&cursor=abc",
            };
            response.Headers.TryAddWithoutValidation("Link", "<" + next + ">; rel=\"next\"");
            return response;
        }));
        var error = await Assert.ThrowsAsync<MediaDiscoveryFetchException>(() => Provider(http).SearchAsync(query, null, default));
        Assert.Equal("unexpected_search_page", error.Code);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_redirect_cannot_substitute_a_different_cursor_or_page_for_a_search(bool laterPage)
    {
        int calls = 0;
        using var http = new HttpClient(new Stub(request =>
        {
            int number = ++calls;
            if (laterPage && number == 1)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
                response.Headers.TryAddWithoutValidation("Link", "<" + request.RequestUri!.AbsoluteUri + "&cursor=first>; rel=\"next\"");
                return response;
            }
            if (number == (laterPage ? 2 : 1))
            {
                var response = new HttpResponseMessage(HttpStatusCode.Redirect);
                response.Headers.Location = new Uri(laterPage
                    ? request.RequestUri!.AbsoluteUri.Replace("cursor=first", "cursor=different")
                    : request.RequestUri!.AbsoluteUri + "&cursor=skips-first-page");
                return response;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        }));
        var error = await Assert.ThrowsAsync<MediaDiscoveryFetchException>(() => Provider(http).SearchAsync(Query with { MaxPages = 2 }, null, default));
        Assert.Equal("unexpected_search_page", error.Code);
        Assert.Equal(laterPage ? 2 : 1, calls);
    }

    private static HuggingFaceMediaDiscoveryProvider Provider(HttpClient http) => new(http, "https://huggingface.co");

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
