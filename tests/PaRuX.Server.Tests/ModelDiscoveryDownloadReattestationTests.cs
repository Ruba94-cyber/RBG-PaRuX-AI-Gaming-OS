using System.Net;
using System.Text.Json;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDiscoveryDownloadReattestationTests
{
    [Theory]
    [InlineData("text-generation", "llama", true, false)]
    [InlineData("feature-extraction", "llama", false, false)]
    [InlineData(null, "llama", false, false)]
    [InlineData("text-generation", "bert", false, false)]
    [InlineData("text-generation", null, false, false)]
    [InlineData(null, null, true, true)]
    public async Task Current_publisher_must_confirm_the_reviewed_runtime_metadata(
        string? pipeline, string? architecture, bool expected, bool legacy)
    {
        using var online = ModelNetworkPolicy.OverrideForTests(false);
        const string repo = "fixture/runtime";
        const string revision = "0123456789abcdef0123456789abcdef01234567";
        const string path = "chat-Q4_K_M.gguf";
        ModelDiscoveryCandidate Candidate(string? task, string? arch) => new()
        {
            RepoId = repo, Revision = revision, RepoFilePath = path,
            Key = ModelDiscoveryIdentity.Key(repo, revision, path),
            PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(repo, revision, path),
            DeclaredSha256 = new string('a', 64), DeclaredSizeBytes = 1_000_000_000,
            DeclaredLicense = "mit", DeclaredPipelineTag = task, DeclaredArchitecture = arch,
            PublicUngatedVerified = true
        };

        var reviewed = legacy ? Candidate(null, null) : Candidate("text-generation", "llama");
        var detail = new Dictionary<string, object>
        {
            ["id"] = repo, ["sha"] = revision, ["private"] = false, ["gated"] = false,
            ["downloads"] = 7, // Fresh discovery signals are not runtime identity.
            ["tags"] = new[] { "license:mit" },
            ["siblings"] = new[] { new
            {
                rfilename = path,
                size = reviewed.DeclaredSizeBytes,
                lfs = new { sha256 = reviewed.DeclaredSha256, size = reviewed.DeclaredSizeBytes }
            } }
        };
        if (pipeline is not null) detail["pipeline_tag"] = pipeline;
        if (architecture is not null) detail["gguf"] = new { architecture };
        using var handler = new FixtureHandler(JsonSerializer.Serialize(detail));
        using var http = new HttpClient(handler);
        var service = new ModelDiscoveryService(new HuggingFaceModelDiscoveryProvider(http),
            new ModelDiscoveryCatalogStore(Path.GetTempPath()));

        if (expected)
            await service.VerifyCurrentDownloadPinAsync(reviewed, CancellationToken.None, CancellationToken.None);
        else
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                service.VerifyCurrentDownloadPinAsync(reviewed, CancellationToken.None, CancellationToken.None));
        Assert.Equal("https://huggingface.co/api/models/fixture/runtime?blobs=true",
            Assert.Single(handler.Requests).AbsoluteUri);
    }

    private sealed class FixtureHandler(string json) : HttpMessageHandler
    {
        internal List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }
}
