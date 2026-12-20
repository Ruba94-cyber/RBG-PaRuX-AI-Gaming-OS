using System.Security.Cryptography;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateLocalFileCheckTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 11, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("matched", "matched")]
    [InlineData("same-size-different-bytes", "mismatch")]
    [InlineData("missing-file", "unavailable")]
    [InlineData("wrong-file-spelling", "unavailable")]
    [InlineData("wrong-reviewed-digest", "unavailable")]
    [InlineData("wrong-reviewed-size", "unavailable")]
    [InlineData("changed-publisher-pin", "unavailable")]
    [InlineData("publisher-no-longer-public", "unavailable")]
    [InlineData("uncensored-lane", "unavailable")]
    [InlineData("embedding-pipeline", "unavailable")]
    [InlineData("license-review-needed", "unavailable")]
    [InlineData("old-unverified-install", "unavailable")]
    public async Task Reopened_catalog_and_provenance_never_substitute_a_file_or_write_a_receipt(string scenario, string expected)
    {
        string root = Path.Combine(Path.GetTempPath(), "parux-local-integrity", Guid.NewGuid().ToString("N"));
        string state = Path.Combine(root, "state");
        string models = Path.Combine(root, "models");
        Directory.CreateDirectory(models);
        try
        {
            const string name = "approved-Q4_K_M.gguf";
            const string repo = "org/approved";
            const string path = "variants/" + name;
            string revision = new('a', 40);
            string key = ModelDiscoveryIdentity.Key(repo, revision, path);
            string url = ModelDiscoveryIdentity.PinnedUrl(repo, revision, path);
            byte[] payload = Encoding.UTF8.GetBytes("synthetic original model bytes");
            string digest = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
            string other = new('b', 64);
            File.WriteAllBytes(Path.Combine(models, scenario == "wrong-file-spelling" ? name.ToUpperInvariant() : name),
                scenario == "same-size-different-bytes" ? new byte[payload.Length] : payload);
            if (scenario == "missing-file") File.Delete(Path.Combine(models, name));
            var candidate = new ModelDiscoveryCandidate
            {
                Provider = ModelDiscoveryIdentity.Provider, ProviderAdapterVersion = ModelDiscoveryIdentity.AdapterVersion,
                Key = key, RepoId = repo, Revision = revision, RepoFilePath = path, PinnedUrl = url,
                PublicUngatedVerified = scenario != "publisher-no-longer-public",
                DeclaredSizeBytes = payload.Length,
                DeclaredSha256 = scenario == "changed-publisher-pin" ? other : digest,
                DeclaredLicense = scenario == "license-review-needed" ? "custom" : "MIT",
                DeclaredPipelineTag = scenario == "embedding-pipeline" ? "feature-extraction" : "text-generation",
                DeclaredTags = scenario == "uncensored-lane" ? ["uncensored"] : [],
                FirstSeenUtc = Now, LastSeenUtc = Now
            };
            new ModelDiscoveryCatalogStore(state).Save(new ModelDiscoveryCatalog { Candidates = [candidate] });
            ModelDownloadProvenanceManifestStore.Upsert(models, name, new ModelDownloadProvenance
            {
                RepoId = repo, Revision = revision, ModelCardUrl = "https://huggingface.co/" + repo + "/tree/" + revision,
                RepoFilePath = path, PinnedSourceUrl = url,
                LicenseMetadataStatus = ModelLicenseMetadataStatus.Declared, PublisherDeclaredLicense = candidate.DeclaredLicense,
                MetadataObservedUtc = Now, ComputedSha256 = digest,
                ReviewRequired = scenario == "license-review-needed", ReviewAcknowledged = scenario == "license-review-needed",
                ReviewAcknowledgedUtc = scenario == "license-review-needed" ? Now : null,
                ExpectedSha256 = scenario == "old-unverified-install" ? null : digest,
                IntegrityStatus = scenario == "old-unverified-install" ? "unavailable" : "verified",
                SizeBytes = payload.Length, FileLastWriteUtc = Now, CompletedUtc = Now
            });
            var request = new CandidateUtilityComparisonRequest(key, name)
            {
                ReviewedPublisherSha256 = scenario == "wrong-reviewed-digest" ? other : digest,
                ReviewedPublisherSizeBytes = payload.Length + (scenario == "wrong-reviewed-size" ? 1 : 0)
            };
            var service = new CandidateEvidenceService(new ModelDiscoveryCatalogStore(state), new CandidateEvidenceStore(state),
                models, utcNow: () => Now);
            Dictionary<string, string> Snapshot() => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .ToDictionary(file => file, file => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));
            var before = Snapshot();
            Assert.Equal(expected, await service.CheckReviewedStandardFileAsync(request, CancellationToken.None));
            string body = JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            await CheckRoute("desktop", IPAddress.Loopback, false, body, 200);
            if (scenario == "matched")
            {
                await CheckRoute(null, IPAddress.Loopback, false, body, 403);
                await CheckRoute("paired", IPAddress.Loopback, false, body, 403);
                await CheckRoute("desktop", IPAddress.Parse("192.0.2.1"), false, body, 403);
                await CheckRoute("desktop", IPAddress.Loopback, true, body, 409);
                await CheckRoute("desktop", IPAddress.Loopback, false, "{" + body[1..^1]
                    + ",\"candidateKey\":\"" + key + "\"}", 400);
                await CheckRoute("desktop", IPAddress.Loopback, false, body + new string(' ', 1024), 413);
                await CheckRoute("desktop", IPAddress.Loopback, false, body, 429, busy: true);
            }

            async Task CheckRoute(string? owner, IPAddress address, bool gaming, string input, int code, bool busy = false)
            {
                using var gate = new SemaphoreSlim(busy ? 0 : 1, 1);
                var context = new DefaultHttpContext();
                context.Connection.RemoteIpAddress = address;
                context.Items["PaRuXOwner"] = owner;
                context.Request.ContentType = "application/json";
                byte[] bytes = Encoding.UTF8.GetBytes(input);
                context.Request.ContentLength = bytes.Length;
                using var stream = new MemoryStream(bytes, writable: false);
                context.Request.Body = stream;
                IResult outcome = await CandidateUtilityEndpoints.ReadLocalFileCheckAsync(context, gate, service,
                    () => gaming, CancellationToken.None);
                Assert.Equal(code, Assert.IsAssignableFrom<IStatusCodeHttpResult>(outcome).StatusCode);
                Assert.Equal(busy ? 0 : 1, gate.CurrentCount);
                if (code == 200)
                {
                    Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
                    var payload = JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<IValueHttpResult>(outcome).Value);
                    Assert.Equal(expected, payload.GetProperty("status").GetString());
                    Assert.Single(payload.EnumerateObject());
                }
            }

            Assert.Equal(before.OrderBy(item => item.Key), Snapshot().OrderBy(item => item.Key));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.CheckReviewedStandardFileAsync(request, new CancellationToken(canceled: true)));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("{\"status\":\"matched\"}", "matched")]
    [InlineData("{\"status\":\"mismatch\"}", "mismatch")]
    [InlineData("{\"status\":\"gaming\"}", "unavailable")]
    [InlineData("{\"status\":\"timed_out\"}", "timed_out")]
    [InlineData("{\"status\":\"matched\",\"status\":\"mismatch\"}", "unavailable")]
    [InlineData("{\"status\":\"matched\",\"authorization\":true}", "unavailable")]
    [InlineData("{\"Status\":\"matched\"}", "unavailable")]
    [InlineData("{\"status\":true}", "unavailable")]
    [InlineData("\"matched\"", "unavailable")]
    public void Display_only_accepts_the_fixed_single_status_envelope(string json, string expected)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.Equal(expected, CandidateManualChatReview.ReadFileCheckStatus(document.RootElement));
    }

    [Theory]
    [InlineData("whole", "matched")]
    [InlineData("no-length", "matched")]
    [InlineData("wrong-type", "unavailable")]
    [InlineData("accepted", "unavailable")]
    [InlineData("partial", "unavailable")]
    [InlineData("range", "unavailable")]
    [InlineData("encoding", "unavailable")]
    [InlineData("too-short", "unavailable")]
    [InlineData("too-long", "unavailable")]
    [InlineData("zero", "unavailable")]
    [InlineData("duplicate", "unavailable")]
    [InlineData("comma", "unavailable")]
    [InlineData("invalid-length", "unavailable")]
    [InlineData("too-large", "unavailable")]
    [InlineData("trailing-data", "unavailable")]
    [InlineData("empty", "unavailable")]
    [InlineData("gaming", "gaming")]
    [InlineData("busy", "busy")]
    public async Task Display_accepts_only_a_whole_bounded_HTTP_200_reply(string scenario, string expected)
    {
        const string valid = "{\"status\":\"matched\"}";
        string body = scenario switch
        {
            "too-large" => valid + new string(' ', CandidateManualChatReview.MaximumFileCheckResponseBytes),
            "trailing-data" => valid + "{}",
            "empty" => "",
            _ => valid
        };
        byte[] bytes = Encoding.UTF8.GetBytes(body);
        using var response = new HttpResponseMessage(scenario switch
        {
            "accepted" => HttpStatusCode.Accepted, "partial" => HttpStatusCode.PartialContent,
            "gaming" => HttpStatusCode.Conflict, "busy" => HttpStatusCode.TooManyRequests, _ => HttpStatusCode.OK
        }) { Content = new ByteArrayContent(bytes) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(scenario == "wrong-type" ? "text/plain" : "application/json");
        switch (scenario)
        {
            case "range": response.Content.Headers.TryAddWithoutValidation("Content-Range", "invalid value"); break;
            case "encoding": response.Content.Headers.TryAddWithoutValidation("Content-Encoding", "gzip"); break;
            case "too-short": response.Content.Headers.ContentLength = bytes.Length - 1; break;
            case "too-long": response.Content.Headers.ContentLength = bytes.Length + 1; break;
            case "zero": response.Content.Headers.ContentLength = 0; break;
            case "duplicate": response.Content.Headers.TryAddWithoutValidation("Content-Length",
                [bytes.Length.ToString(), bytes.Length.ToString()]); break;
            case "comma": response.Content.Headers.TryAddWithoutValidation("Content-Length", $"{bytes.Length}, {bytes.Length}"); break;
            case "invalid-length": response.Content.Headers.TryAddWithoutValidation("Content-Length", "+18"); break;
            case "no-length": break;
            default: response.Content.Headers.ContentLength = bytes.Length; break;
        }
        Assert.Equal(expected, await CandidateManualChatReview.ReadFileCheckReplyAsync(response, CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CandidateManualChatReview.ReadFileCheckReplyAsync(
            response, new CancellationToken(canceled: true)));
    }
}
