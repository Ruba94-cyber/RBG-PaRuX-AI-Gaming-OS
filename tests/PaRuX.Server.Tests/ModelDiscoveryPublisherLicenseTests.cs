using System.Net;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDiscoveryPublisherLicenseTests
{
    private static readonly string Revision = new('a', 40);
    private static readonly string Sha = new('b', 64);

    [Theory]
    [InlineData("{\"license\":\"mit\"}", "apache-2.0")]
    [InlineData("{\"license\":\"mit\"}", "mit", "other")]
    [InlineData("{\"license\":[\"mit\",\"apache-2.0\"]}", "mit")]
    [InlineData("{}", "mit", "other")]
    [InlineData("{\"license\":\"mit\",\"License\":\"other\"}", "mit")]
    [InlineData("{\"License\":\"other\"}", "mit")]
    [InlineData("{\"license\":[\"mit\",7]}", "mit")]
    [InlineData("{\"license\":\"mit\"}", "")]
    [InlineData("{\"license\":\"\\uD800\"}", "mit")]
    public async Task Refuses_incomplete_or_conflicting_license_metadata(string card, params string[] tagTerms)
    {
        using var http = new HttpClient(new InertHandler(_ => Details("org/model", card,
            tagTerms.Select(term => "license:" + term).ToArray())));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var refusal = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(() =>
            provider.DiscoverExplicitAsync(["org/model"], CancellationToken.None));

        Assert.Equal("invalid_repository_details", refusal.Code);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(33)]
    [InlineData(64)]
    public async Task License_conflict_is_found_even_outside_persisted_tag_prefix(int position)
    {
        string[] tags = Enumerable.Repeat("plain", 64).ToArray();
        tags[0] = "license:mit";
        tags[position - 1] = "license:custom";
        using var http = new HttpClient(new InertHandler(_ => Details("org/model", "{\"license\":\"mit\"}", tags)));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var refusal = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(() =>
            provider.DiscoverExplicitAsync(["org/model"], CancellationToken.None));

        Assert.Equal("invalid_repository_details", refusal.Code);
    }

    [Theory]
    [InlineData("{\"license\":\" MIT \"}", "MIT", false, "license:mit", "LICENSE:MIT")]
    [InlineData("{\"license\":null}", "Apache-2.0", false, "License:Apache-2.0")]
    [InlineData("{}", null, true)]
    [InlineData("{\"license\":[\"mit\",\"apache-2.0\"]}", "mit, apache-2.0", true,
        "license:apache-2.0", "license:MIT")]
    [InlineData("{\"license\":\"custom-research-only\"}", "custom-research-only", true)]
    public async Task Keeps_agreeing_license_or_unknown_and_reviews_nonpermissive_terms(string card,
        string? expected, bool review, params string[] tags)
    {
        using var http = new HttpClient(new InertHandler(_ => Details("org/model", card, tags)));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var row = Assert.Single(await provider.DiscoverExplicitAsync(["org/model"], CancellationToken.None));

        Assert.Equal(expected, row.DeclaredLicense);
        Assert.Equal(review, ModelLicenseReviewRules.RequiresReview(row.DeclaredLicense, metadataRetrieved: true));
        Assert.Equal(Sha, row.DeclaredSha256);
    }

    [Fact]
    public async Task Keeps_the_only_declared_license_after_the_persisted_tag_prefix()
    {
        string[] tags = Enumerable.Repeat("plain", 64).ToArray();
        tags[^1] = "license:mit";
        using var http = new HttpClient(new InertHandler(_ => Details("org/model", "{}", tags)));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var row = Assert.Single(await provider.DiscoverExplicitAsync(["org/model"], CancellationToken.None));

        Assert.Equal("mit", row.DeclaredLicense);
        Assert.Equal(32, row.DeclaredTags.Count);
        Assert.DoesNotContain("license:mit", row.DeclaredTags);
    }

    [Fact]
    public async Task A_broad_feed_conflict_does_not_hide_an_independent_trending_offer()
    {
        using var http = new HttpClient(new InertHandler(uri => uri.AbsolutePath switch
        {
            "/api/models" => """[{"id":"org/conflict"},{"id":"org/independent"}]""",
            "/api/models/org/conflict" => Details("org/conflict", "{\"license\":\"mit\"}", ["license:other"]),
            "/api/models/org/independent" => Details("org/independent", "{\"license\":\"mit\"}", ["license:MIT"]),
            _ => throw new InvalidOperationException("Unexpected canned route.")
        }));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var row = Assert.Single(await provider.DiscoverAsync(CancellationToken.None));

        Assert.Equal("org/independent", row.RepoId);
        Assert.Equal("mit", row.DeclaredLicense);
        Assert.Contains("trending", row.DiscoveryCohorts);
    }

    private static string Details(string repository, string card, string[] tags) => $$$"""
        { "id":"{{{repository}}}", "sha":"{{{Revision}}}", "private":false, "gated":false,
          "cardData":{{{card}}}, "tags":{{{JsonSerializer.Serialize(tags)}}},
          "siblings":[{"rfilename":"model.gguf","size":2048,"lfs":{"sha256":"{{{Sha}}}","size":2048}}] }
        """;

    private sealed class InertHandler(Func<Uri, string> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(reply(request.RequestUri!), Encoding.UTF8, "application/json")
            });
    }
}
