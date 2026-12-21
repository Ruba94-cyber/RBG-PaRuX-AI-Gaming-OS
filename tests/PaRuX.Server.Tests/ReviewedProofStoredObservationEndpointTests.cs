using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ReviewedProofStoredObservationEndpointTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static CandidateUtilityComparisonProof Proof()
    {
        const string revision = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        CandidateProofSide Side(string repo, string name, char digest)
        {
            string path = "weights/" + name;
            var identity = new CandidateProofIdentity(ModelDiscoveryIdentity.Provider,
                ModelDiscoveryIdentity.Key(repo, revision, path), repo, revision, path,
                ModelDiscoveryIdentity.PinnedUrl(repo, revision, path), name, 123, new(digest, 64));
            var runs = Enumerable.Range(1, 5).Select(index => new Guid(index, 0, 0, new byte[8]).ToString("N"))
                .OrderBy(id => id, StringComparer.Ordinal).ToImmutableArray();
            return new(identity, new('3', 64), runs, new('4', 64), new('5', 64));
        }
        var p = CandidateEvaluationProfileCatalog.GeneralChat;
        var q = new CandidateProofEnvironment("fixture-hardware", "fixture-runtime", "fixture-binary",
            "ld1-sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            CandidateGeneralChatQualitySuite.WorkloadFingerprint);
        var speed = q with { WorkloadFingerprint = CandidateTextPerformanceWorkload.WorkloadFingerprint };
        var proof = new CandidateUtilityComparisonProof(1, p.Capability, p.RouteRole!, p.AutoProfile!,
            CandidateUtilityPolicyDefinition.CurrentSchemaVersion, new('1', 64), p.QualitySuiteId, p.QualitySuiteVersion,
            p.QualitySuiteSha256, p.QualityProfileId, p.QualityProfileVersion, p.QualityProfileSha256,
            p.PerformanceWorkloadId, p.PerformanceWorkloadVersion, p.PerformanceWorkloadSha256, q, speed,
            new('2', 64), Side("owner/challenger", "challenger.gguf", 'a'), Side("owner/reference", "reference.gguf", 'b'),
            string.Empty);
        return proof with { ProofSha256 = CandidateUtilityProofDigest.Proof(proof) };
    }

    private static ReviewedProofStoredObservationRequest Request(CandidateUtilityComparisonProof proof, DateTimeOffset issued)
    {
        CandidateProofIdentity a = proof.Challenger.Identity, b = proof.Incumbent.Identity;
        return new(0, a.CandidateKey, a.ManagedFileName, new(a.Revision, a.LocalSha256, a.SizeBytes),
            new(proof.ProofSha256, b.CandidateKey, b.ManagedFileName, b.Revision, new(b.LocalSha256, b.SizeBytes)), issued);
    }

    private static DefaultHttpContext Context(string json)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Items["PaRuXOwner"] = "desktop";
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json), writable: false);
        return context;
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("unchanged", false)]
    [InlineData("pending", false)]
    [InlineData("aborted", false)]
    [InlineData("restored", false)]
    [InlineData("changed-proof", false)]
    [InlineData("prior-commit", false)]
    [InlineData("later-generation", false)]
    [InlineData("changed-incumbent-pin", false)]
    [InlineData("changed-challenger-pin", false)]
    [InlineData("changed-during-read", false)]
    [InlineData("expired-during-read", false)]
    [InlineData("future-commit-clock", false)]
    public async Task Only_current_exact_persisted_commit_is_observable(string scenario, bool observed)
    {
        string path = Path.Combine(Path.GetTempPath(), "fixture-parux-stored-proof-" + Guid.NewGuid().ToString("N"));
        try
        {
            var proof = Proof();
            DateTimeOffset dispatch = DateTimeOffset.UtcNow.AddSeconds(-1);
            var request = Request(proof, dispatch);
            var store = new CandidateRecommendationStore(path);
            if (scenario == "restored")
            {
                var old = proof with { Challenger = proof.Incumbent, Incumbent = proof.Challenger };
                old = old with { ProofSha256 = CandidateUtilityProofDigest.Proof(old) };
                Guid seed = Guid.NewGuid();
                var (oldReference, beforeSeed) = Admission(old, old.Incumbent);
                var (oldWinner, afterSeed) = Admission(old, old.Challenger);
                Assert.True(store.TryBeginPending(0, seed, old, oldReference, beforeSeed));
                Assert.True(store.TryCommitPending(1, seed, oldWinner, afterSeed));
                request = request with { ExpectedGeneration = 2 };
            }
            Guid tx = Guid.NewGuid();
            if (scenario != "unchanged")
            {
                var toStore = scenario == "changed-proof"
                    ? proof with { EvidenceLedgerSha256 = new('9', 64) } : proof;
                toStore = toStore with { ProofSha256 = CandidateUtilityProofDigest.Proof(toStore) };
                var (prior, previousChecks) = Admission(toStore, toStore.Incumbent);
                var (winner, newChecks) = Admission(toStore, toStore.Challenger);
                Assert.True(store.TryBeginPending(request.ExpectedGeneration, tx, toStore, prior, previousChecks));
                if (scenario is ("aborted" or "restored")) Assert.True(store.TryAbortPending(request.ExpectedGeneration + 1, tx));
                else if (scenario != "pending") Assert.True(store.TryCommitPending(1, tx, winner, newChecks));
                if (scenario == "later-generation") Assert.True(store.TryClearAuthority(2));
            }

            var reopened = new CandidateRecommendationStore(path);
            var before = reopened.Load();
            if (scenario == "prior-commit") request = request with { DispatchedUtc = before.Active!.PromotedUtc.AddTicks(1) };
            if (scenario == "changed-incumbent-pin") request = request with { Comparison = request.Comparison with
                { ReferencePublisherPin = request.Comparison.ReferencePublisherPin with { SizeBytes = 124 } } };
            if (scenario == "changed-challenger-pin") request = request with
                { Challenger = request.Challenger with { Sha256 = new('d', 64) } };
            DateTimeOffset currentTime = DateTimeOffset.UtcNow.AddSeconds(1);
            if (scenario == "future-commit-clock") currentTime = dispatch.AddTicks(1);
            var context = Context(JsonSerializer.Serialize(request, Json));
            string persisted = Path.Combine(path, CandidateRecommendationStore.FileName);
            byte[]? initial = File.Exists(persisted) ? File.ReadAllBytes(persisted) : null;
            int reads = 0;
            var result = await ReviewedProofStoredObservationEndpoint.HandleAsync(context, () =>
            {
                if (++reads == 2 && scenario == "changed-during-read")
                    Assert.True(reopened.TryClearAuthority(2)); // Adverse control, not an endpoint write.
                if (reads == 2 && scenario == "expired-during-read") currentTime = dispatch.AddMinutes(16);
                return reopened.Load();
            }, () => currentTime);
            var receipt = Assert.IsType<ReviewedProofStoredObservation>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
            Assert.Equal(observed, receipt.ExactProofCurrentlyStored);
            Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
            Assert.Equal(scenario is ("exact" or "changed-during-read" or "expired-during-read") ? 2 : 1, reads);
            if (scenario != "changed-during-read" && initial is not null) Assert.Equal(initial, File.ReadAllBytes(persisted));
            string json = JsonSerializer.Serialize(receipt, Json);
            Assert.DoesNotContain("challenger", json);
            Assert.DoesNotContain(proof.ProofSha256, json);
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData("browser", 403)]
    [InlineData("paired", 403)]
    [InlineData("query", 400)]
    [InlineData("unknown", 400)]
    [InlineData("duplicate", 400)]
    [InlineData("missing-generation", 400)]
    [InlineData("future", 400)]
    [InlineData("expired", 400)]
    [InlineData("oversized", 413)]
    [InlineData("wrong-type", 415)]
    public async Task Informational_read_rejects_bad_wire_before_reading_any_store(string scenario, int expected)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var request = Request(Proof(), scenario == "future" ? now.AddTicks(1) : scenario == "expired" ? now.AddMinutes(-16) : now);
        string body = JsonSerializer.Serialize(request, Json);
        body = scenario switch
        {
            "unknown" => "{\"confirmed\":true," + body[1..],
            "duplicate" => "{\"expectedGeneration\":1," + body[1..],
            "missing-generation" => body.Replace("\"expectedGeneration\":0,", "", StringComparison.Ordinal),
            "oversized" => body + new string(' ', 6000),
            _ => body
        };
        var context = Context(body);
        if (scenario is "browser" or "paired") context.Items["PaRuXOwner"] = scenario == "paired" ? "device:fixture" : "browser";
        if (scenario == "query") context.Request.QueryString = new("?confirmed=true");
        if (scenario == "wrong-type") context.Request.ContentType = "text/plain";
        var response = await ReviewedProofStoredObservationEndpoint.HandleAsync(context,
            () => throw new InvalidOperationException("The read is not allowed."), () => now);
        Assert.Equal(expected, Assert.IsAssignableFrom<IStatusCodeHttpResult>(response).StatusCode);
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
    }

    private static (CandidateLaunchAdmission, RecommendationTransitionChecks) Admission(CandidateUtilityComparisonProof proof,
        CandidateProofSide live)
    {
        var environment = proof.QualityEnvironment;
        var admission = new CandidateLaunchAdmission(environment.ConfigurationFingerprint, "text-cuda",
            environment.HardwareFingerprint, environment.RuntimeFingerprint, environment.BinaryFingerprint,
            "C:/fixture-models/" + live.Identity.ManagedFileName, DateTime.UtcNow);
        var descriptor = new TextLaunchDescriptor(1, admission.Backend, ImmutableArray<string>.Empty, ImmutableArray<string>.Empty,
            admission.ConfigurationFingerprint, admission.ModelPath);
        return (admission, new(() => descriptor, (_, _) => true, _ => true, () => true));
    }
}
