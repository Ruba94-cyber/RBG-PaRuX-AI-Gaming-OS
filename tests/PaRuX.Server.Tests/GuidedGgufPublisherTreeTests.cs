using System.Net;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GuidedGgufPublisherTreeTests
{
    private static readonly string Revision = new('a', 40);
    private static readonly string Digest = new('b', 64);
    private const string Repo = "fixture/chat";
    private const string First = "pack/model-Q4_K_M-00001-of-00002.gguf";
    private const string Second = "pack/model-Q4_K_M-00002-of-00002.gguf";
    private static string Route => "https://huggingface.co/api/models/" + Repo + "/tree/" + Revision;

    [Fact]
    public async Task Verifies_exact_immutable_multi_page_inventory_without_credentials()
    {
        using var handler = new Handler((_, call) => call == 0
            ? Page(Body(First), "<?cursor=abc%2Fdef%3D&limit=1000&recursive=true>; rel=\"next\"")
            : Page(Body(Second)));
        using var client = new HttpClient(handler);
        ModelDownloadPlan verified = await GuidedGgufPublisherTree.VerifyAsync(client, Reviewed(), CancellationToken.None);
        Assert.Equal(2, verified.Parts.Count);
        Assert.Equal(new[]
        {
            Route + "?recursive=true&limit=1000",
            Route + "?recursive=true&limit=1000&cursor=abc%2Fdef%3D"
        }, handler.Requests);
    }

    [Theory]
    [InlineData("origin")]
    [InlineData("other_revision")]
    [InlineData("duplicate_cursor")]
    [InlineData("recursive_false")]
    [InlineData("invalid_cursor")]
    [InlineData("multi_next")]
    [InlineData("unrecognized_parameter")]
    public async Task Refuses_unsafe_or_ambiguous_continuations_without_issuing_another_request(string fault)
    {
        string link = fault switch
        {
            "origin" => "<https://invalid.example/api/models/fixture/chat/tree/" + Revision + "?cursor=next>; rel=next",
            "other_revision" => "<" + Route[..^40] + new string('c', 40) + "?cursor=next>; rel=next",
            "duplicate_cursor" => "<?cursor=first&cursor=next>; rel=next",
            "recursive_false" => "<?cursor=next&recursive=false>; rel=next",
            "invalid_cursor" => "<?cursor=a%00b>; rel=next",
            "multi_next" => "<?cursor=one>; rel=next, <?cursor=two>; rel=next",
            _ => "<?cursor=next&expand=true>; rel=next"
        };
        using var handler = new Handler((_, _) => Page(Body(First), link));
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            GuidedGgufPublisherTree.VerifyAsync(client, Reviewed(), CancellationToken.None));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("size")]
    [InlineData("hash")]
    [InlineData("duplicate_alias")]
    [InlineData("duplicate_field")]
    [InlineData("missing_shard")]
    [InlineData("missing_hash")]
    public async Task Refuses_incomplete_or_conflicting_tree_inventory(string fault)
    {
        string body = fault switch
        {
            "size" => Body(First, Second).Replace("\"lfs\":{\"size\":12", "\"lfs\":{\"size\":13"),
            "hash" => Body(First, Second).Replace(Digest, new string('c', 64)),
            "duplicate_alias" => Body(First, First.ToUpperInvariant(), Second),
            "duplicate_field" => Body(First, Second).Replace("\"size\":12", "\"SIZE\":13,\"size\":12"),
            "missing_hash" => Body(First, Second).Replace(Digest, ""),
            _ => Body(First)
        };
        using var handler = new Handler((_, _) => Page(body));
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            GuidedGgufPublisherTree.VerifyAsync(client, Reviewed(), CancellationToken.None));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("\"oid\":\"DIGEST\"", "\"oid\":\"DIGEST\",\"Sha256\":\"OTHER\"")]
    [InlineData("\"oid\":\"DIGEST\"", "\"sha256\":\"DIGEST\",\"OID\":\"OTHER\"")]
    [InlineData("\"oid\":\"DIGEST\"", "\"oid\":\"DIGEST\",\"Sha256\":\"DIGEST\"")]
    public async Task Refuses_a_noncanonical_second_digest_before_the_next_tree_page(string before, string after)
    {
        string ReplaceDigest(string text) => text.Replace("DIGEST", Digest, StringComparison.Ordinal)
            .Replace("OTHER", new string('c', 64), StringComparison.Ordinal);
        string body = Body(First).Replace(ReplaceDigest(before), ReplaceDigest(after), StringComparison.Ordinal);
        using var handler = new Handler((_, call) => call == 0
            ? Page(body, "<?cursor=next>; rel=next")
            : Page(Body(Second)));
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            GuidedGgufPublisherTree.VerifyAsync(client, Reviewed(), CancellationToken.None));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Refuses_a_full_page_without_a_continuation_even_when_all_reviewed_files_are_present()
    {
        string[] listed = new[] { First, Second }
            .Concat(Enumerable.Range(1, 998).Select(i => "extra-" + i + ".txt")).ToArray();
        using var handler = new Handler((_, _) => Page(Body(listed)));
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            GuidedGgufPublisherTree.VerifyAsync(client, Reviewed(), CancellationToken.None));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Refuses_an_empty_continuation_that_would_certify_the_previous_page()
    {
        using var handler = new Handler((_, call) => call == 0
            ? Page(Body(First, Second), "<?cursor=next>; rel=next")
            : Page("[]"));
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            GuidedGgufPublisherTree.VerifyAsync(client, Reviewed(), CancellationToken.None));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Refuses_a_last_page_claim_without_a_usable_next()
    {
        using var handler = new Handler((_, _) => Page(Body(First, Second), "<?cursor=end>; rel=last"));
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            GuidedGgufPublisherTree.VerifyAsync(client, Reviewed(), CancellationToken.None));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Refuses_a_remaining_fourth_page_after_the_fixed_limit()
    {
        using var handler = new Handler((_, call) => Page(Body("readme-" + call + ".txt"), "<?cursor=page" + (call + 1) + ">; rel=next"));
        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            GuidedGgufPublisherTree.VerifyAsync(client, Reviewed(), CancellationToken.None));
        Assert.Equal(3, handler.Requests.Count);
    }

    private static ModelDownloadPlan Reviewed() => ModelDownloadPlanner.Plan(Repo, Revision,
        [new(First, 12, Digest), new(Second, 12, Digest)], "Q4_K_M");

    private static string Body(params string[] paths) => JsonSerializer.Serialize(paths.Select(path =>
        new { type = "file", path, size = 12, lfs = new { size = 12, oid = Digest } }));

    private static HttpResponseMessage Page(string json, string? link = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (link != null) response.Headers.TryAddWithoutValidation("Link", link);
        return response;
    }

    private sealed class Handler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal List<string> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            int call = Requests.Count;
            Requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(respond(request, call));
        }
    }
}
