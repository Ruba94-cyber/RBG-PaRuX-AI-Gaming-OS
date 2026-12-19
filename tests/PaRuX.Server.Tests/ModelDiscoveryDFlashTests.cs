using System.Net;
using System.Text;
using System.Text.Json;
using PaRuX.Intelligence;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDiscoveryDFlashTests
{
    [Theory]
    [InlineData("dflash-example-Q4_K.gguf", true)]
    [InlineData("nested/DFLASH/example.gguf", true)]
    [InlineData("nested/example.DFlash.Q4_K.gguf", true)]
    [InlineData("dflashlight/example.gguf", false)]
    [InlineData("example-dflashlight-Q4_K.gguf", false)]
    [InlineData("example-Q4_K.gguf", false)]
    public void DFlash_is_auxiliary_only_as_a_distinct_marker(string path, bool auxiliary)
    {
        Assert.Equal(auxiliary, GgufFileNaming.IsAuxiliaryHead(path));
        Assert.Equal(!auxiliary, GgufFileNaming.IsSinglePrimaryTextWeight(path));
    }

    [Fact]
    public async Task Discovery_keeps_real_models_but_never_lists_DFlash_companions()
    {
        string[] paths = ["example-Q4_K.gguf", "dflash-example-Q4_K.gguf", "nested/DFlash/example.gguf",
            "example-dflashlight-Q4_K.gguf", "mmproj-example.gguf", "draft-example-Q4_K.gguf"];
        string metadata = JsonSerializer.Serialize(new
        {
            id = "publisher/example", sha = new string('a', 40), @private = false, gated = false,
            cardData = new { license = "apache-2.0" },
            siblings = paths.Select(path => new
            {
                rfilename = path, size = 1234L, lfs = new { size = 1234L, sha256 = new string('b', 64) }
            })
        });
        using var http = new HttpClient(new RecordedMeta(metadata));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var rows = await provider.DiscoverExplicitAsync(["publisher/example"], CancellationToken.None);

        Assert.Equal(new[] { "example-Q4_K.gguf", "example-dflashlight-Q4_K.gguf" },
            rows.Select(row => row.RepoFilePath));
    }

    [Fact]
    public void Existing_draft_proposals_do_not_start_offering_DFlash_only_names()
    {
        Assert.Null(DraftHeadProposals.Pick([("dflash-example-Q4_K.gguf", 100L)], "example-Q4_K.gguf"));
        var proposed = DraftHeadProposals.Pick(
            [("dflash-example-Q4_K.gguf", 100L), ("draft-example-Q4_K.gguf", 200L)], "example-Q4_K.gguf");
        Assert.Equal("draft-example-Q4_K.gguf", proposed?.FileName);
    }

    private sealed class RecordedMeta(string metadata) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://huggingface.co/api/models/publisher/example?blobs=true",
                request.RequestUri?.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(metadata, Encoding.UTF8, "application/json")
            });
        }
    }
}
