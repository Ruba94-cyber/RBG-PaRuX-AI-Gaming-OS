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

    [Theory]
    [InlineData("exact", true)]
    [InlineData("legacy-full-review-without-projector", false)]
    [InlineData("missing-shard", false)]
    [InlineData("conflicting-shard", false)]
    [InlineData("duplicate-companion-tree-row", false)]
    [InlineData("unsignalled-extra-review-projector", false)]
    public async Task Text_weight_review_still_replans_the_complete_tree_without_adding_a_vision_companion(
        string scenario, bool admitted)
    {
        const string repo = "fixture/Qwen3-VL-8B-Instruct";
        const string first = "repo/Qwen3-VL-8B-Instruct-Q4_K_M-00001-of-00002.gguf";
        const string second = "repo/Qwen3-VL-8B-Instruct-Q4_K_M-00002-of-00002.gguf";
        const string companion = "mmproj-Qwen3-VL-8B-F16.gguf";
        var entries = new GgufSplitSetGrouper.Entry[] { new(first, 12, Digest), new(second, 12, Digest), new(companion, 12, Digest) };
        ModelDownloadPlan full = ModelDownloadPlanner.Plan(repo, Revision, entries, "Q4_K_M");
        Assert.Equal(companion, full.Projector?.FileName);
        var reviewed = ModelDownloadPlanner.Plan(repo, Revision, entries, "Q4_K_M", textWeightsOnly: true);
        Assert.True(reviewed.TextWeightsOnly);
        Assert.Null(reviewed.Projector);
        Assert.Equal(24L, reviewed.TotalBytes);
        if (scenario == "legacy-full-review-without-projector") reviewed.TextWeightsOnly = false;
        if (scenario == "unsignalled-extra-review-projector") reviewed.Projector = full.Projector;
        string body = scenario switch
        {
            "missing-shard" => Body(first, companion),
            "conflicting-shard" => Body(first, second, companion).Replace(Digest, new string('c', 64)),
            "duplicate-companion-tree-row" => Body(first, second, companion, companion.ToUpperInvariant()),
            _ => Body(first, second, companion)
        };
        using var handler = new Handler((_, _) => Page(body));
        using var client = new HttpClient(handler);
        if (!admitted)
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                GuidedGgufPublisherTree.VerifyAsync(client, reviewed, CancellationToken.None));
        else
        {
            var verified = await GuidedGgufPublisherTree.VerifyAsync(client, reviewed, CancellationToken.None);
            Assert.True(verified.TextWeightsOnly);
            Assert.Null(verified.Projector);
            Assert.Equal(new[] { first, second }, verified.Parts.Select(p => p.RepoFilePath));
        }
    }

    [Fact]
    public void The_desktop_guided_admissions_keep_the_same_core_and_have_no_generic_text_fallback()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string Read(string path) => File.ReadAllText(Path.Combine(root!.FullName, path));
        string launch = Read("src/PaRuX.App/Views/OnboardingView.AutoSetup.cs");
        string hub = Read("src/PaRuX.App/Views/ModelHubView.cs");
        string client = Read("src/PaRuX.App/Services/ModelDownloadClient.cs");
        string core = Read("src/PaRuX.Server/Program.cs");
        Assert.Contains("ReviewGuidedTextWeightsAsync(peer, repoId, choice, ct)", launch);
        Assert.Contains("StartReviewedTextWeightsPlanAsync(RequireTextWeightsReview(plan), request, ct)", launch);
        Assert.Contains("guidedTextWeights: expectedPublisherFiles", launch);
        Assert.Contains("ReviewGuidedTextWeightsAsync(manualCore!, repoId, choice", hub);
        Assert.Contains("StartReviewedTextWeightsPlanAsync(", hub);
        Assert.Contains("request, ct, requireWholeReply: true", client);
        Assert.Contains("TextWeightsOnly: true, SupportsExpectedPublisherFiles: true, Projector: null", client);
        Assert.Contains("/api/v1/models/download-plan/text-weights-review", core);
        Assert.Contains("""("/api/v1/models/download-plan/start-publisher-pinned-text-weights", true, true)""", core);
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
