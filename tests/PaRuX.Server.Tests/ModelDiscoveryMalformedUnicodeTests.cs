using System.Net;
using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDiscoveryMalformedUnicodeTests
{
    private static readonly string Revision = new('a', 40);
    private static readonly string Hash = new('c', 64);
    private static readonly string Candidate = $$$"""
        {"rfilename":"retained.gguf","size":2048,"lfs":{"sha256":"{{{Hash}}}","size":2048}}
        """;

    [Fact]
    public async Task Undecodable_feed_repository_id_does_not_stop_broad_discovery()
    {
        using var http = new HttpClient(new InertHandler(uri => uri.AbsolutePath switch
        {
            "/api/models" => """[{"id":"org/\uD800"},{"id":"org/safe"}]""",
            "/api/models/org/safe" => Details("org/safe", Candidate),
            _ => throw new InvalidOperationException("Unexpected canned route.")
        }));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var row = Assert.Single(await provider.DiscoverAsync(CancellationToken.None));

        Assert.Equal("org/safe", row.RepoId);
        Assert.Equal(Hash, row.DeclaredSha256);
        Assert.Contains("trending", row.DiscoveryCohorts);
    }

    [Theory]
    [InlineData(CorruptMember.FileName)]
    [InlineData(CorruptMember.FileHash)]
    [InlineData(CorruptMember.AccessFlag)]
    public async Task Undecodable_publisher_value_disqualifies_entire_repository_but_not_its_neighbor(CorruptMember member)
    {
        using var http = new HttpClient(new InertHandler(uri => uri.AbsolutePath switch
        {
            "/api/models" => """[{"id":"org/broken"},{"id":"org/safe"}]""",
            "/api/models/org/broken" => BadDetails(member),
            "/api/models/org/safe" => Details("org/safe", Candidate),
            _ => throw new InvalidOperationException("Unexpected canned route.")
        }));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var row = Assert.Single(await provider.DiscoverAsync(CancellationToken.None));

        Assert.Equal("org/safe", row.RepoId);
        Assert.Equal(Hash, row.DeclaredSha256);
        Assert.True(row.PublicUngatedVerified);

        var failure = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(() =>
            provider.DiscoverExplicitAsync(["org/broken"], CancellationToken.None));
        Assert.Equal("invalid_repository_details", failure.Code);
    }

    [Theory]
    [InlineData("\"Private\":true")]
    [InlineData("\"GATED\":\"manual\"")]
    [InlineData("\"Disabled\":true")]
    [InlineData("\"Tags\":[\"uncensored\"]")]
    [InlineData("\"\\u0054ags\":[\"uncensored\"]")]
    public async Task Noncanonical_access_or_lane_field_cannot_admit_a_repository(string alias)
    {
        using var http = new HttpClient(new InertHandler(uri => uri.AbsolutePath switch
        {
            "/api/models" => """[{"id":"org/broken"},{"id":"org/safe"}]""",
            "/api/models/org/broken" => Details("org/broken", Candidate)
                .Replace("\"siblings\":", alias + ",\"tags\":[],\"siblings\":", StringComparison.Ordinal),
            "/api/models/org/safe" => Details("org/safe", Candidate)
                .Replace("\"siblings\":", "\"VendorField\":false,\"siblings\":", StringComparison.Ordinal),
            _ => throw new InvalidOperationException("Unexpected canned route.")
        }));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var row = Assert.Single(await provider.DiscoverAsync(CancellationToken.None));
        Assert.Equal("org/safe", row.RepoId);
        Assert.True(row.PublicUngatedVerified);
        Assert.Equal(Hash, row.DeclaredSha256);
        var failure = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(() =>
            provider.DiscoverExplicitAsync(["org/broken"], CancellationToken.None));
        Assert.Equal("invalid_repository_details", failure.Code);
    }

    [Fact]
    public async Task Valid_supplementary_character_keeps_exact_publisher_file_identity()
    {
        string files = Candidate.Replace("retained.gguf", """model-\uD83C\uDF19.gguf""", StringComparison.Ordinal);
        using var http = new HttpClient(new InertHandler(_ => Details("org/safe", files)));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var row = Assert.Single(await provider.DiscoverExplicitAsync(["org/safe"], CancellationToken.None));

        Assert.Equal("model-🌙.gguf", row.RepoFilePath);
        Assert.EndsWith("/model-%F0%9F%8C%99.gguf", row.PinnedUrl);
        Assert.Equal(Hash, row.DeclaredSha256);
    }

    [Fact]
    public async Task Case_aliases_share_publisher_identity_and_cohort_membership()
    {
        int detailCalls = 0;
        using var http = new HttpClient(new InertHandler(uri =>
        {
            if (uri.AbsolutePath == "/api/models")
                return uri.Query.Contains("downloads", StringComparison.Ordinal)
                    ? """[{"id":"ORG/Real"},{"id":"org/real"}]"""
                    : """[{"id":"org/real"}]""";
            detailCalls++;
            return Details("Org/Real", Candidate);
        }));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var broad = Assert.Single(await provider.DiscoverAsync(CancellationToken.None));
        Assert.Equal(1, detailCalls);
        Assert.Equal("Org/Real", broad.RepoId);
        Assert.Contains("trending", broad.DiscoveryCohorts);
        Assert.Contains("popular", broad.DiscoveryCohorts);
        Assert.StartsWith("https://huggingface.co/Org/Real/resolve/", broad.PinnedUrl);
        var exact = Assert.Single(await provider.DiscoverExplicitAsync(["org/REAL"], CancellationToken.None));
        Assert.Equal(broad.Key, exact.Key);
        Assert.Equal(broad.PinnedUrl, exact.PinnedUrl);
        Assert.Equal(Hash, exact.DeclaredSha256);
    }

    [Fact]
    public async Task Case_alias_lookup_does_not_accept_a_different_publisher_repository()
    {
        using var http = new HttpClient(new InertHandler(_ => Details("Other/Real", Candidate)));
        var provider = new HuggingFaceModelDiscoveryProvider(http);
        var failure = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(() =>
            provider.DiscoverExplicitAsync(["org/real"], CancellationToken.None));
        Assert.Equal("invalid_repository_details", failure.Code);
    }

    public enum CorruptMember { FileName, FileHash, AccessFlag }

    private static string BadDetails(CorruptMember member) => member switch
    {
        CorruptMember.FileName => Details("org/broken",
            Candidate + """,{"rfilename":"later-\uD800.gguf"}"""),
        CorruptMember.FileHash => Details("org/broken",
            Candidate + """,{"rfilename":"later.gguf","lfs":{"sha256":"\uDC00"}}"""),
        CorruptMember.AccessFlag => Details("org/broken", Candidate)
            .Replace("false,\"cardData\"", "\"\\uD800\",\"cardData\"", StringComparison.Ordinal),
        _ => throw new ArgumentOutOfRangeException(nameof(member))
    };

    private static string Details(string id, string files) => $$$"""
        {"id":"{{{id}}}","sha":"{{{Revision}}}","private":false,"gated":false,"cardData":{"license":"apache-2.0"},
         "siblings":[{{{files}}}]}
        """;

    private sealed class InertHandler(Func<Uri, string> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(reply(request.RequestUri!), Encoding.UTF8, "application/json")
            });
    }
}
