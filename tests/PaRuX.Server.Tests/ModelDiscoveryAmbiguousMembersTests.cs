using System.Net;
using System.Text;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDiscoveryAmbiguousMembersTests
{
    private static readonly string Revision = new('a', 40);
    private static readonly string SecondRevision = new('b', 40);
    private static readonly string Hash = new('c', 64);
    private static readonly string SecondHash = new('d', 64);
    private static readonly string ValidDetails = $$$"""
        {"id":"org/safe","sha":"{{{Revision}}}","private":false,"gated":false,
         "cardData":{"license":"apache-2.0"},"gguf":{"architecture":"llama"},
         "siblings":[{"rfilename":"model.gguf","size":2048,"lfs":{"sha256":"{{{Hash}}}","size":2048}}]}
        """;

    [Theory]
    [InlineData("\"id\":\"org/safe\"", "\"id\":\"org/wrong\",\"id\":\"org/safe\"")]
    [InlineData("\"sha\":\"REV\"", "\"sha\":\"ALT\",\"\\u0073ha\":\"REV\"")]
    [InlineData("\"siblings\":", "\"siblings\":[],\"siblings\":")]
    [InlineData("\"rfilename\":\"model.gguf\"", "\"rfilename\":\"another.gguf\",\"rfilename\":\"model.gguf\"")]
    [InlineData("\"sha256\":\"HASH\"", "\"sha256\":\"ALT_HASH\",\"sha256\":\"HASH\"")]
    [InlineData("\"size\":2048", "\"size\":1024,\"size\":2048")]
    [InlineData("\"lfs\":", "\"lfs\":null,\"lfs\":")]
    [InlineData("\"private\":false", "\"private\":true,\"private\":false")]
    [InlineData("\"license\":\"apache-2.0\"", "\"license\":\"custom\",\"license\":\"apache-2.0\"")]
    [InlineData("\"architecture\":\"llama\"", "\"architecture\":\"different\",\"architecture\":\"llama\"")]
    public async Task Exact_publisher_metadata_does_not_choose_the_last_decision_field(string before, string after)
    {
        string json = ValidDetails.Replace(Fill(before), Fill(after), StringComparison.Ordinal);
        using var http = new HttpClient(new InertHandler(_ => json));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var refusal = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(() =>
            provider.DiscoverExplicitAsync(["org/safe"], CancellationToken.None));

        Assert.Equal("invalid_feed", refusal.Code);
    }

    [Theory]
    [InlineData("\"sha256\":\"HASH\"", "\"sha256\":\"HASH\",\"OID\":\"ALT_HASH\"")]
    [InlineData("\"sha256\":\"HASH\"", "\"oid\":\"HASH\",\"Sha256\":\"ALT_HASH\"")]
    [InlineData("\"size\":2048,\"lfs\":", "\"Size\":1024,\"lfs\":")]
    [InlineData("\"size\":2048,\"lfs\":", "\"size\":2048,\"LFS\":{\"size\":1024},\"lfs\":")]
    [InlineData("\"rfilename\":\"model.gguf\"", "\"rfilename\":\"model.gguf\",\"Rfilename\":\"other.gguf\"")]
    public async Task Noncanonical_publisher_pin_fields_do_not_admit_a_partial_pin(string before, string after)
    {
        string json = ValidDetails.Replace(Fill(before), Fill(after), StringComparison.Ordinal);
        using var http = new HttpClient(new InertHandler(uri => uri.AbsolutePath switch
        {
            "/api/models" => """[{"id":"org/safe"},{"id":"org/independent"}]""",
            "/api/models/org/safe" => json,
            "/api/models/org/independent" => ValidDetails.Replace("org/safe", "org/independent", StringComparison.Ordinal),
            _ => throw new InvalidOperationException("Unexpected canned route.")
        }));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var refusal = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(() =>
            provider.DiscoverExplicitAsync(["org/safe"], CancellationToken.None));
        Assert.Equal("invalid_feed", refusal.Code);
        var independent = Assert.Single(await provider.DiscoverAsync(CancellationToken.None));
        Assert.Equal("org/independent", independent.RepoId);
        Assert.Equal(Hash, independent.DeclaredSha256);
        Assert.Contains("trending", independent.DiscoveryCohorts);
    }

    [Fact]
    public async Task Broad_discovery_keeps_an_independent_repo_and_never_looks_up_an_ambiguous_feed_row()
    {
        int lookedUpAmbiguousId = 0;
        using var http = new HttpClient(new InertHandler(uri =>
        {
            switch (uri.AbsolutePath)
            {
                case "/api/models":
                    return """[{"id":"org/wrong","id":"org/ambiguous"},{"id":"org/invalid"},{"id":"org/safe"}]""";
                case "/api/models/org/invalid":
                    return ValidDetails.Replace("org/safe", "org/invalid", StringComparison.Ordinal)
                        .Replace("\"size\":2048", "\"size\":1024,\"size\":2048", StringComparison.Ordinal);
                case "/api/models/org/ambiguous":
                    Interlocked.Increment(ref lookedUpAmbiguousId);
                    return ValidDetails.Replace("org/safe", "org/ambiguous", StringComparison.Ordinal);
                case "/api/models/org/safe":
                    return ValidDetails.Replace("\"id\":", "\"ignored\":1,\"ignored\":2,\"id\":",
                        StringComparison.Ordinal)
                        .Replace("\"size\":2048", "\"ignored\":3,\"ignored\":4,\"size\":2048",
                            StringComparison.Ordinal);
                default: throw new InvalidOperationException("Unexpected canned route.");
            }
        }));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var row = Assert.Single(await provider.DiscoverAsync(CancellationToken.None));

        Assert.Equal("org/safe", row.RepoId);
        Assert.Equal(Hash, row.DeclaredSha256);
        Assert.Equal(0, lookedUpAmbiguousId);
        Assert.Contains("trending", row.DiscoveryCohorts);
    }

    [Theory]
    [InlineData("\"schemaVersion\":1", "\"schemaVersion\":2,\"schemaVersion\":1")]
    [InlineData("\"candidates\":", "\"candidates\":[],\"candidates\":")]
    [InlineData("\"revision\":\"REV\"", "\"revision\":\"ALT\",\"revision\":\"REV\"")]
    [InlineData("\"sha256\":\"HASH\"", "\"sha256\":\"ALT_HASH\",\"sha256\":\"HASH\"")]
    [InlineData("\"sizeBytes\":2048", "\"sizeBytes\":1024,\"sizeBytes\":2048")]
    public async Task Versioned_feed_refuses_repeated_decision_fields(string before, string after)
    {
        string json = Fill("""
            {"schemaVersion":1,"candidates":[{"repoId":"org/safe","revision":"REV",
             "filePath":"model.gguf","sizeBytes":2048,"sha256":"HASH"}]}
            """).Replace(Fill(before), Fill(after), StringComparison.Ordinal);
        using var http = new HttpClient(new InertHandler(_ => json));
        var provider = new VersionedModelDiscoveryAdapter(new Uri("https://discovery.invalid/feed"), http);

        var refusal = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(() =>
            provider.DiscoverAsync(CancellationToken.None));

        Assert.Equal("invalid_feed", refusal.Code);
    }

    [Theory]
    [InlineData("sha256")]
    [InlineData("OID")]
    public async Task Exact_refresh_preserves_the_previous_catalogue_and_its_observation(string conflictingField)
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var directory = Directory.CreateTempSubdirectory("discovery-exact-fields-");
        try
        {
            DateTime now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
            string body = ValidDetails;
            using var http = new HttpClient(new InertHandler(_ => body));
            var service = new ModelDiscoveryService(new HuggingFaceModelDiscoveryProvider(http),
                new ModelDiscoveryCatalogStore(directory.FullName), () => now);
            var request = new ModelDiscoveryExplicitRefreshRequest { RepositoryIds = ["org/safe"] };
            Assert.Equal(now, (await service.RefreshExplicitAsync(request, CancellationToken.None)).ObservedUtc);

            DateTime prior = now;
            now = now.AddHours(1);
            body = body.Replace("\"sha256\":\"" + Hash + "\"", "\"sha256\":\"" + Hash
                + "\",\"" + conflictingField + "\":\"" + SecondHash + "\"", StringComparison.Ordinal);

            var failed = await service.RefreshExplicitAsync(request, CancellationToken.None);
            Assert.Equal("failed", failed.Outcome);
            Assert.Equal("invalid_feed", failed.ErrorCode);
            Assert.Null(failed.ObservedUtc);
            var catalogue = service.GetCatalog();
            Assert.Equal(prior, catalogue.LastSuccessUtc);
            Assert.Equal(Hash, Assert.Single(catalogue.Candidates).DeclaredSha256);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Versioned_feed_keeps_opaque_metadata_and_valid_exact_pins()
    {
        string json = Fill("""
            {"schemaVersion":1,"extra":1,"extra":2,"candidates":[{"repoId":"org/safe","revision":"REV",
             "filePath":"model.gguf","extra":{"sha256":1,"sha256":2},"sizeBytes":2048,"sha256":"HASH"}]}
            """);
        using var http = new HttpClient(new InertHandler(_ => json));
        var provider = new VersionedModelDiscoveryAdapter(new Uri("https://discovery.invalid/feed"), http);

        var row = Assert.Single(await provider.DiscoverAsync(CancellationToken.None));

        Assert.Equal(Revision, row.Revision);
        Assert.Equal(Hash, row.DeclaredSha256);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(64)]
    public async Task Discovery_keeps_a_declared_lane_marker_outside_the_stored_tag_prefix(int position)
    {
        string[] tags = Enumerable.Repeat("plain", 64).ToArray();
        // Keep the published license unchanged while preserving the original declared tag.
        tags[position - 1] = "uncensored";
        using var http = new HttpClient(new InertHandler(_ => WithTags(tags)));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var row = Assert.Single(await provider.DiscoverExplicitAsync(["org/safe"], CancellationToken.None));

        Assert.Equal(32, row.DeclaredTags.Count);
        Assert.Contains("uncensored", row.DeclaredTags);
        Assert.Equal(ModelLaneClassifier.Uncensored,
            ModelLaneClassifier.Assign(row.RepoId, row.RepoFilePath, row.DeclaredTags).Lane);
        Assert.Equal("apache-2.0", row.DeclaredLicense);
    }

    [Theory]
    [InlineData("oversized")]
    [InlineData("bad-shape")]
    [InlineData("bad-item")]
    [InlineData("bad-unicode")]
    public async Task Invalid_discovery_tags_refuse_that_repo_without_hiding_an_independent_offer(string variant)
    {
        string[] oversized = Enumerable.Repeat("plain", 65).ToArray();
        oversized[^1] = "uncensored";
        string tags = variant switch
        {
            "oversized" => System.Text.Json.JsonSerializer.Serialize(oversized),
            "bad-shape" => """{"unexpected":"plain"}""",
            "bad-item" => """["plain",42]""",
            "bad-unicode" => """["plain","\uD800"]""",
            _ => throw new ArgumentOutOfRangeException(nameof(variant))
        };
        using var http = new HttpClient(new InertHandler(uri => uri.AbsolutePath switch
        {
            "/api/models" => """[{"id":"org/invalid"},{"id":"org/safe"}]""",
            "/api/models/org/invalid" => WithRawTags(tags).Replace("org/safe", "org/invalid", StringComparison.Ordinal),
            "/api/models/org/safe" => WithTags(Enumerable.Repeat("plain", 64).ToArray()),
            _ => throw new InvalidOperationException("Unexpected canned route.")
        }));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var refusal = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(() =>
            provider.DiscoverExplicitAsync(["org/invalid"], CancellationToken.None));
        Assert.Equal("invalid_repository_details", refusal.Code);
        var row = Assert.Single(await provider.DiscoverAsync(CancellationToken.None));
        Assert.Equal("org/safe", row.RepoId);
        Assert.Equal(ModelLaneClassifier.Standard,
            ModelLaneClassifier.Assign(row.RepoId, row.RepoFilePath, row.DeclaredTags).Lane);
    }

    private static string WithTags(string[] tags) => WithRawTags(System.Text.Json.JsonSerializer.Serialize(tags));

    private static string WithRawTags(string json) => ValidDetails.Replace("\"siblings\":",
        "\"tags\":" + json + ",\"siblings\":", StringComparison.Ordinal);

    private static string Fill(string input) => input.Replace("ALT_HASH", SecondHash, StringComparison.Ordinal)
        .Replace("HASH", Hash, StringComparison.Ordinal).Replace("REV", Revision, StringComparison.Ordinal)
        .Replace("ALT", SecondRevision, StringComparison.Ordinal);

    private sealed class InertHandler(Func<Uri, string> json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(json(request.RequestUri!), Encoding.UTF8, "application/json")
            });
    }
}
