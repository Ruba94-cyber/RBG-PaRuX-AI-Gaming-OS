using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OfficialGgufDownloadTests : IDisposable
{
    private const string Repo = "acme/official";
    private const string Revision = "a123456789012345678901234567890123456789";
    private const string FileName = "model-Q4_K_M.gguf";
    private const string Relative = "nested/" + FileName;
    private static readonly byte[] Body = { 1, 3, 5, 7 };
    private static readonly string Digest = Convert.ToHexString(SHA256.HashData(Body)).ToLowerInvariant();
    private readonly string _library = Path.Combine(Path.GetTempPath(), "parux-official-pin-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Exact_nested_file_uses_publisher_pin_even_when_transfer_head_lacks_digest()
    {
        Directory.CreateDirectory(_library);
        using var root = ModelDownloadService.UseModelsDirectoryForTests(_library);
        var fixture = new Fixture("good");
        using var client = new HttpClient(fixture);
        var service = new ModelDownloadService(client, client) { GamingActive = () => false };
        ModelDownloadStatus started = await service.StartOfficialGgufDownloadAsync(Request(), CancellationToken.None);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        ModelDownloadStatus terminal;
        do
        {
            await Task.Delay(20, stop.Token);
            terminal = service.Get(started.Id)!;
        } while (terminal.Status is not ("completed" or "failed" or "cancelled"));

        Assert.Equal("completed", terminal.Status);
        Assert.Equal("verified", terminal.VerificationStatus);
        Assert.Equal(Digest, terminal.Sha256);
        Assert.Equal(Body, File.ReadAllBytes(Path.Combine(_library, FileName)));
        Assert.Equal(1, fixture.Metadata);
        Assert.Equal(1, fixture.Heads);
        Assert.Equal(1, fixture.WeightGets);
    }

    [Theory]
    [InlineData("basename-only")]
    [InlineData("case-collision")]
    [InlineData("wrong-revision")]
    [InlineData("wrong-repo")]
    [InlineData("no-lfs")]
    [InlineData("contradictory-size")]
    [InlineData("contradictory-hash")]
    [InlineData("forged-client-hash")]
    [InlineData("oversized")]
    public async Task Ambiguous_or_unpinned_selection_never_probes_or_transfers_weights(string scenario)
    {
        var fixture = new Fixture(scenario);
        using var client = new HttpClient(fixture);
        var service = new ModelDownloadService(client, client) { GamingActive = () => false };
        ModelDownloadRequest request = Request();
        if (scenario == "forged-client-hash") request.ExpectedSha256 = new string('f', 64);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.StartOfficialGgufDownloadAsync(request, CancellationToken.None));
        Assert.Equal(1, fixture.Metadata);
        Assert.Equal(0, fixture.Heads);
        Assert.Equal(0, fixture.WeightGets);
        Assert.Empty(service.List());
    }

    [Theory]
    [InlineData("old-client", 0)]
    [InlineData("stale-review", 0)]
    [InlineData("changed-license", 1)]
    public async Task Stale_or_missing_licence_review_has_no_weight_admission(string scenario, int expectedMetadata)
    {
        var fixture = new Fixture(scenario);
        using var client = new HttpClient(fixture);
        var service = new ModelDownloadService(client, client) { GamingActive = () => false };
        ModelDownloadRequest request = Request();
        if (scenario == "old-client") { request.Revision = null; request.LicenseEvidence = null; }
        if (scenario == "stale-review") request.LicenseEvidence!.MetadataObservedUtc = DateTime.UtcNow.AddDays(-1);
        await Assert.ThrowsAsync<ModelDownloadReviewRequiredException>(() =>
            service.StartOfficialGgufDownloadAsync(request, CancellationToken.None));
        Assert.Equal(expectedMetadata, fixture.Metadata);
        Assert.Equal(0, fixture.Heads);
        Assert.Equal(0, fixture.WeightGets);
    }

    [Theory]
    [InlineData("mmproj-model.gguf")]
    [InlineData("model-Q4_K_M-00001-of-00002.gguf")]
    public async Task Partial_group_or_projector_requires_a_reviewed_model_plan(string name)
    {
        var fixture = new Fixture("good");
        using var client = new HttpClient(fixture);
        var service = new ModelDownloadService(client, client) { GamingActive = () => false };
        ModelDownloadRequest request = Request();
        request.FileName = name;
        request.DownloadUrl = ModelDiscoveryIdentity.PinnedUrl(Repo, Revision, "nested/" + name);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.StartOfficialGgufDownloadAsync(request, CancellationToken.None));
        Assert.Equal(0, fixture.Metadata);
        Assert.Equal(0, fixture.WeightGets);
    }

    [Fact]
    public async Task Offline_mode_refuses_publisher_metadata_and_weights()
    {
        using var offline = ModelNetworkPolicy.OverrideForTests(true);
        var fixture = new Fixture("good");
        using var client = new HttpClient(fixture);
        var service = new ModelDownloadService(client, client) { GamingActive = () => false };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.StartOfficialGgufDownloadAsync(Request(), CancellationToken.None));
        Assert.Equal(0, fixture.Metadata);
        Assert.Equal(0, fixture.Heads);
        Assert.Equal(0, fixture.WeightGets);
        Assert.Empty(service.List());
    }

    private static ModelDownloadRequest Request() => new()
    {
        RepoId = Repo, FileName = FileName, Revision = Revision, SizeBytes = Body.Length,
        DownloadUrl = ModelDiscoveryIdentity.PinnedUrl(Repo, Revision, Relative),
        LicenseEvidence = new()
        {
            MetadataStatus = ModelLicenseMetadataStatus.Declared, PublisherDeclaredLicense = "MIT",
            MetadataObservedUtc = DateTime.UtcNow.AddSeconds(-1)
        }
    };

    private sealed class Fixture(string scenario) : HttpMessageHandler
    {
        public int Metadata, Heads, WeightGets;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Uri uri = request.RequestUri!;
            Assert.Equal("huggingface.co", uri.Host);
            if (uri.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal))
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("/api/models/" + Repo + "/revision/" + Revision, uri.AbsolutePath);
                Assert.Equal("?blobs=true", uri.Query);
                Interlocked.Increment(ref Metadata);
                object File(string path, string dig) => new
                {
                    rfilename = path, size = scenario == "contradictory-size" ? 9 : Body.Length,
                    lfs = scenario == "no-lfs" ? null : new
                    { oid = dig, sha256 = scenario == "contradictory-hash" ? new string('f', 64) : dig, size = Body.Length }
                };
                var rows = new List<object> { File("other/" + FileName, new string('b', 64)) };
                if (scenario != "basename-only") rows.Add(File(Relative, Digest));
                if (scenario == "case-collision") rows.Add(File(Relative.ToUpperInvariant(), Digest));
                string json = JsonSerializer.Serialize(new
                {
                    id = scenario == "wrong-repo" ? "acme/other" : Repo,
                    sha = scenario == "wrong-revision" ? new string('c', 40) : Revision,
                    cardData = new { license = scenario == "changed-license" ? "custom" : "MIT" },
                    siblings = rows
                });
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent(json, Encoding.UTF8, "application/json") };
                if (scenario == "oversized") response.Content.Headers.ContentLength = 3 * 1024 * 1024;
                return Task.FromResult(response);
            }
            Assert.Equal("/" + Repo + "/resolve/" + Revision + "/" + Relative, uri.AbsolutePath);
            if (request.Method == HttpMethod.Head)
            {
                Interlocked.Increment(ref Heads);
                var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Array.Empty<byte>()) };
                head.Content.Headers.ContentLength = Body.Length;
                return Task.FromResult(head);
            }
            Interlocked.Increment(ref WeightGets);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Body) });
        }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_library)) Directory.Delete(_library, recursive: true); }
        catch (IOException) { }
    }
}
