using System.Net;
using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDiscoveryObservationAliasTests
{
    private static readonly string Revision = new('a', 40);
    private static readonly string Hash = new('c', 64);
    private static readonly string Details = $$$"""
        {"id":"org/safe","sha":"{{{Revision}}}","private":false,"gated":false,
         "lastModified":"2025-05-21T06:31:50.000Z","downloads":1200,
         "cardData":{"license":"apache-2.0"},"gguf":{"architecture":"llama"},
         "siblings":[{"rfilename":"model.gguf","size":2048,"lfs":{"sha256":"{{{Hash}}}","size":2048}}]}
        """;

    [Theory]
    [InlineData("Id", "\"org/wrong\"", "invalid_repository_details")]
    [InlineData("Sha", "\"unconfirmed\"", "invalid_repository_details")]
    [InlineData("Siblings", "[]", "invalid_repository_details")]
    [InlineData("GGUF", "{\"architecture\":\"different\"}", "invalid_repository_details")]
    public async Task Exact_identity_and_gguf_container_aliases_are_not_partial_proof(
        string field, string value, string error)
    {
        string json = Details.Insert(1, $"\"{field}\":{value},");
        using var http = new HttpClient(new InertHandler(_ => json));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var refusal = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(() =>
            provider.DiscoverExplicitAsync(["org/safe"], CancellationToken.None));
        Assert.Equal(error, refusal.Code);
    }

    [Fact]
    public async Task Ambiguous_nested_architecture_is_not_advisory_runtime_evidence()
    {
        string json = Details.Replace("\"architecture\":\"llama\"",
            "\"Architecture\":\"different\",\"architecture\":\"llama\"", StringComparison.Ordinal);
        using var http = new HttpClient(new InertHandler(_ => json));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var refusal = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(() =>
            provider.DiscoverExplicitAsync(["org/safe"], CancellationToken.None));
        Assert.Equal("invalid_feed", refusal.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ambiguous_rank_is_unknown_without_discarding_an_independent_exact_file_pin(bool popularity)
    {
        string json = Details.Insert(1, popularity ? "\"Downloads\":80000," : "\"LastModified\":\"2026-03-01T00:00:00Z\",");
        using var http = new HttpClient(new InertHandler(_ => json));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var row = Assert.Single(await provider.DiscoverExplicitAsync(["org/safe"], CancellationToken.None));
        Assert.Equal(Hash, row.DeclaredSha256);
        Assert.Equal("llama", row.DeclaredArchitecture);
        Assert.Equal(popularity ? null : (long?)1200L, row.PublisherDownloads);
        Assert.Equal(popularity ? (DateTime?)new DateTime(2025, 5, 21, 6, 31, 50, DateTimeKind.Utc) : null,
            row.PublisherUpdatedUtc);
    }

    [Fact]
    public async Task A_broad_feed_does_not_lookup_an_ambiguous_identity_or_hide_an_independent_row()
    {
        int ambiguousLookups = 0;
        using var http = new HttpClient(new InertHandler(uri => uri.AbsolutePath switch
        {
            "/api/models" => $$"""[{"id":"org/ambiguous","Id":"org/wrong"},{"id":"org/safe","sha":"{{Revision}}"}]""",
            "/api/models/org/safe" => Details,
            "/api/models/org/ambiguous" => AmbiguousDetails(),
            _ => throw new InvalidOperationException("Unexpected canned route.")
        }));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var row = Assert.Single(await provider.DiscoverAsync(CancellationToken.None));
        Assert.Equal(0, ambiguousLookups);
        Assert.Equal("org/safe", row.RepoId);
        Assert.Equal(2, row.TrendingFeedPosition);

        string AmbiguousDetails()
        {
            Interlocked.Increment(ref ambiguousLookups);
            return Details.Replace("org/safe", "org/ambiguous", StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Canonical_ranks_and_unrelated_opaque_members_keep_existing_behavior()
    {
        string json = Details.Insert(1, "\"FutureMeasure\":80000,\"OtherIdentity\":null,");
        using var http = new HttpClient(new InertHandler(_ => json));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var row = Assert.Single(await provider.DiscoverExplicitAsync(["org/safe"], CancellationToken.None));
        Assert.Equal(Revision, row.Revision);
        Assert.Equal(Hash, row.DeclaredSha256);
        Assert.Equal("llama", row.DeclaredArchitecture);
        Assert.Equal(1200L, row.PublisherDownloads);
        Assert.Equal(new DateTime(2025, 5, 21, 6, 31, 50, DateTimeKind.Utc), row.PublisherUpdatedUtc);
    }

    private sealed class InertHandler(Func<Uri, string> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response(request.RequestUri!), Encoding.UTF8, "application/json")
            });
    }
}
