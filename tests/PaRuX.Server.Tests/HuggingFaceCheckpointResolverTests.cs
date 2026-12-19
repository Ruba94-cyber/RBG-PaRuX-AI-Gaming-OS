using System.Net;
using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class HuggingFaceCheckpointResolverTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";
    private const string Digest = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";

    private static string Detail(string file = "unet/model-fp8.safetensors", string extra = "") =>
        "{\"id\":\"owner/name\",\"sha\":\"" + Sha + "\",\"cardData\":{\"license\":\"apache-2.0\"},\"siblings\":["
        + "{\"rfilename\":\"README.md\",\"size\":10},"
        + "{\"rfilename\":\"" + file + "\",\"size\":4000000000,\"lfs\":{\"size\":4000000000,\"sha256\":\"" + Digest + "\"}}" + extra + "]}";

    [Fact]
    public void Resolves_size_revision_and_builds_pinned_url_itself()
    {
        var r = HuggingFaceCheckpointResolver.BuildResolution("owner/name", "unet/model-fp8.safetensors", Detail());
        Assert.Equal(Sha, r.Revision);
        Assert.Equal(4_000_000_000L, r.SizeBytes);
        Assert.Equal(Digest, r.Sha256);
        Assert.Equal("model-fp8.safetensors", r.FileName);
        Assert.Equal("https://huggingface.co/owner/name/resolve/" + Sha + "/unet/model-fp8.safetensors", r.DownloadUrl);
        Assert.Equal("apache-2.0", r.License);
    }

    [Fact]
    public void Recorded_current_hub_response_preserves_exact_lfs_identity()
    {
        const string listing = """
        {
          "id": "Comfy-Org/ACE-Step-1.5",
          "sha": "371bb1680f8c88d8c1083f6ffb6330d3d55bff76",
          "cardData": { "license": "apache-2.0" },
          "siblings": [
            {
              "rfilename": "checkpoints/ace_step_1.5_turbo_aio.safetensors",
              "size": 10025478736,
              "lfs": { "size": 10025478736, "sha256": "67b0f43aa5c51c840bd0228e6a935d8ff416ec87e5df2fc0637da17a561252bc" }
            }
          ]
        }
        """;
        var file = HuggingFaceCheckpointResolver.BuildResolution(
            "Comfy-Org/ACE-Step-1.5", "checkpoints/ace_step_1.5_turbo_aio.safetensors", listing);
        Assert.Equal(10_025_478_736, file.SizeBytes);
        Assert.Equal("67b0f43aa5c51c840bd0228e6a935d8ff416ec87e5df2fc0637da17a561252bc", file.Sha256);
    }

    [Fact]
    public void File_not_in_listing_is_refused()
    {
        var ex = Assert.Throws<InvalidDataException>(() =>
            HuggingFaceCheckpointResolver.BuildResolution("owner/name", "other.safetensors", Detail()));
        Assert.Contains("not listed", ex.Message);
    }

    [Fact]
    public void Missing_commit_is_refused_so_nothing_unpinned_is_downloaded()
    {
        string noSha = Detail().Replace(Sha, "main");
        Assert.Throws<InvalidDataException>(() =>
            HuggingFaceCheckpointResolver.BuildResolution("owner/name", "unet/model-fp8.safetensors", noSha));
    }

    [Fact]
    public void Missing_size_is_refused()
    {
        string json = "{\"sha\":\"" + Sha + "\",\"siblings\":[{\"rfilename\":\"m.safetensors\"}]}";
        Assert.Throws<InvalidDataException>(() => HuggingFaceCheckpointResolver.BuildResolution("o/n", "m.safetensors", json));
    }

    [Fact]
    public void Missing_lfs_hash_wrong_repo_and_duplicate_path_are_refused()
    {
        const string file = "unet/model-fp8.safetensors";
        Assert.Throws<InvalidDataException>(() => HuggingFaceCheckpointResolver.BuildResolution(
            "owner/name", file, Detail().Replace(Digest, "etag-only")));
        Assert.Throws<InvalidDataException>(() => HuggingFaceCheckpointResolver.BuildResolution(
            "different/name", file, Detail()));
        Assert.Throws<InvalidDataException>(() => HuggingFaceCheckpointResolver.BuildResolution(
            "owner/name", file, Detail(extra: ",{\"rfilename\":\"" + file + "\"}")));
    }

    [Theory]
    [InlineData("3999999999", null)]
    [InlineData("0", null)]
    [InlineData("\"4000000000\"", null)]
    [InlineData(null, "\"bad-oid\"")]
    [InlineData(null, "\"1111111111111111111111111111111111111111111111111111111111111111\"")]
    [InlineData(null, "1234")]
    public async Task ResolveAsync_refuses_conflicting_selected_checkpoint_pin_claims(string? size, string? oid)
    {
        const string file = "unet/model-fp8.safetensors";
        string listing = Detail().Replace("\"size\":4000000000,\"lfs\"", "\"size\":" + (size ?? "4000000000") + ",\"lfs\"",
            StringComparison.Ordinal);
        if (oid is not null)
            listing = listing.Replace("\"sha256\":", "\"oid\":" + oid + ",\"sha256\":", StringComparison.Ordinal);
        var handler = new FakeHandler { Body = listing };
        using var http = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new HuggingFaceCheckpointResolver(http).ResolveAsync("owner/name", file, default));
        Assert.Contains("contradictory size or digest", error.Message);
    }

    [Fact]
    public void Matching_redundant_digest_or_null_size_leave_exact_lfs_identity_unchanged()
    {
        string listing = Detail().Replace("\"size\":4000000000,\"lfs\"", "\"size\":null,\"lfs\"", StringComparison.Ordinal)
            .Replace("\"sha256\":", "\"oid\":\"" + Digest.ToUpperInvariant() + "\",\"sha256\":", StringComparison.Ordinal);
        var actual = HuggingFaceCheckpointResolver.BuildResolution("owner/name", "unet/model-fp8.safetensors", listing);
        Assert.Equal(4_000_000_000L, actual.SizeBytes);
        Assert.Equal(Digest, actual.Sha256);
    }

    [Fact]
    public void Garbage_listing_is_refused() =>
        Assert.Throws<InvalidDataException>(() => HuggingFaceCheckpointResolver.BuildResolution("o/n", "m.safetensors", "<html>"));

    [Fact]
    public void Missing_licence_is_null_not_invented()
    {
        string json = Detail("m.safetensors").Replace("owner/name", "o/n").Replace("\"cardData\":{\"license\":\"apache-2.0\"},", "");
        Assert.Null(HuggingFaceCheckpointResolver.BuildResolution("o/n", "m.safetensors", json).License);
    }

    [Fact]
    public void Path_segments_are_escaped_in_the_url()
    {
        var r = HuggingFaceCheckpointResolver.BuildResolution("o/n", "a+b/m(1).safetensors",
            Detail("a+b/m(1).safetensors").Replace("owner/name", "o/n"));
        Assert.DoesNotContain(" ", r.DownloadUrl);
        Assert.EndsWith("/a%2B" + "b/m%281%29.safetensors", r.DownloadUrl);
    }

    [Theory]
    [InlineData("owner/name", "m.safetensors")]
    [InlineData(" owner/name ", "/dir/m.safetensors")]
    [InlineData("owner/name", "dir\\m.safetensors")]
    public void Valid_inputs_are_normalised(string repo, string path)
    {
        var (r, p) = HuggingFaceCheckpointResolver.ValidateInputs(repo, path);
        Assert.Equal("owner/name", r);
        Assert.DoesNotContain("\\", p);
        Assert.False(p.StartsWith('/'));
    }

    [Theory]
    [InlineData("", "m.safetensors")]
    [InlineData("owner", "m.safetensors")]
    [InlineData("a/b/c", "m.safetensors")]
    [InlineData("../x", "m.safetensors")]
    [InlineData("https://huggingface.co/a", "m.safetensors")]
    [InlineData("owner/name", "")]
    [InlineData("owner/name", "../m.safetensors")]
    [InlineData("owner/name", "a/../m.safetensors")]
    [InlineData("owner/name", "a//m.safetensors")]
    [InlineData("owner/name", "m.gguf")]
    [InlineData("owner/name", "m.safetensors?download=true")]
    [InlineData("owner/name", "https://evil.example/m.safetensors")]
    [InlineData("owner/name", "CON.safetensors")]
    public void Unsafe_inputs_are_refused(string repo, string path) =>
        Assert.Throws<InvalidDataException>(() => HuggingFaceCheckpointResolver.ValidateInputs(repo, path));

    private sealed class FakeHandler : HttpMessageHandler
    {
        public Uri? Requested;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string Body = "";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requested = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task ResolveAsync_asks_only_the_hugging_face_model_api()
    {
        var handler = new FakeHandler { Body = Detail() };
        var r = await new HuggingFaceCheckpointResolver(new HttpClient(handler)).ResolveAsync("owner/name", "unet/model-fp8.safetensors", default);
        Assert.Equal("https://huggingface.co/api/models/owner/name?blobs=true", handler.Requested!.ToString());
        Assert.Equal(Sha, r.Revision);
    }

    [Fact]
    public async Task ResolveAsync_refuses_an_oversized_listing()
    {
        var handler = new FakeHandler { Body = new string('x', 6 * 1024 * 1024 + 1) };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new HuggingFaceCheckpointResolver(new HttpClient(handler)).ResolveAsync("owner/name", "m.safetensors", default));
    }

    [Fact]
    public async Task ResolveAsync_reports_unknown_repository_honestly()
    {
        var handler = new FakeHandler { Status = HttpStatusCode.NotFound };
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new HuggingFaceCheckpointResolver(new HttpClient(handler)).ResolveAsync("owner/name", "m.safetensors", default));
        Assert.Contains("no public repository", ex.Message);
    }

    [Fact]
    public async Task ResolveAsync_does_not_call_the_network_for_invalid_input()
    {
        var handler = new FakeHandler { Body = Detail() };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new HuggingFaceCheckpointResolver(new HttpClient(handler)).ResolveAsync("owner/name", "../x.safetensors", default));
        Assert.Null(handler.Requested);
    }

    [Fact]
    public async Task ResolveAsync_surfaces_upstream_error_status()
    {
        var handler = new FakeHandler { Status = HttpStatusCode.ServiceUnavailable };
        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new HuggingFaceCheckpointResolver(new HttpClient(handler)).ResolveAsync("owner/name", "m.safetensors", default));
        Assert.Contains("503", ex.Message);
    }
}
