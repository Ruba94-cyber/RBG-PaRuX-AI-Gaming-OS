using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ReviewedProofPromotionEndpointTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static CandidateUtilityComparisonProof Proof()
    {
        var p = CandidateEvaluationProfileCatalog.GeneralChat;
        CandidateProofSide Side(char key, string file) => new(new("huggingface", new(key, 64),
            "fixture/model", new(key, 40), file, "https://fixture.invalid/" + file, file, 1024, new(key, 64)),
            new('d', 64), ImmutableArray<string>.Empty, new('e', 64), new('f', 64));
        var scope = new CandidateProofEnvironment("fixture-host", "fixture-runtime", "fixture-binary", "fixture-launch", "fixture-workload");
        var proof = new CandidateUtilityComparisonProof(1, p.Capability, p.RouteRole!, p.AutoProfile!,
            CandidateUtilityPolicyDefinition.CurrentSchemaVersion, new('1', 64), p.QualitySuiteId, p.QualitySuiteVersion,
            p.QualitySuiteSha256, p.QualityProfileId, p.QualityProfileVersion, p.QualityProfileSha256,
            p.PerformanceWorkloadId, p.PerformanceWorkloadVersion, p.PerformanceWorkloadSha256, scope, scope,
            new('2', 64), Side('a', "challenger.gguf"), Side('b', "incumbent.gguf"), string.Empty);
        return proof with { ProofSha256 = CandidateUtilityProofDigest.Proof(proof) };
    }

    private static ReviewedProofPromotionRequest Request(CandidateUtilityComparisonProof proof)
    {
        var challenger = proof.Challenger.Identity;
        var incumbent = proof.Incumbent.Identity;
        return new(ReviewedProofPromotionRequest.ProtocolV1, true, 19, challenger.CandidateKey, challenger.ManagedFileName,
            new(challenger.Revision, challenger.LocalSha256, challenger.SizeBytes),
            new(proof.ProofSha256, incumbent.CandidateKey, incumbent.ManagedFileName, incumbent.Revision,
                new(incumbent.LocalSha256, incumbent.SizeBytes)));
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
    [InlineData("browser", 403)]
    [InlineData("paired", 403)]
    [InlineData("remote", 403)]
    [InlineData("wrong-protocol", 400)]
    [InlineData("no-confirmation", 400)]
    [InlineData("missing-generation", 400)]
    [InlineData("old-request", 400)]
    [InlineData("missing-witness", 400)]
    [InlineData("null-witness", 400)]
    [InlineData("dup-confirm", 400)]
    [InlineData("case-alias", 400)]
    [InlineData("legacy-field", 400)]
    [InlineData("auto-field", 400)]
    [InlineData("digest", 400)]
    [InlineData("reference-path", 400)]
    [InlineData("too-big", 413)]
    [InlineData("query", 400)]
    [InlineData("non-json", 415)]
    public async Task InvalidOrUnauthorizedInputNeverReadsProofOrEntersTheWriter(string change, int wantedStatus)
    {
        var proof = Proof();
        var request = Request(proof);
        string json = JsonSerializer.Serialize(request, Json);
        json = change switch
        {
            "wrong-protocol" => JsonSerializer.Serialize(request with { Protocol = "other" }, Json),
            "no-confirmation" => JsonSerializer.Serialize(request with { Confirmed = false }, Json),
            "missing-generation" => json.Replace("\"expectedGeneration\":19,", "", StringComparison.Ordinal),
            "old-request" => "{\"candidateKey\":\"unused\",\"managedFileName\":\"challenger.gguf\",\"reviewedConfirmed\":true}",
            "missing-witness" => json[..json.IndexOf(",\"comparison\"", StringComparison.Ordinal)] + "}",
            "null-witness" => JsonSerializer.Serialize(request with { Comparison = null! }, Json),
            "dup-confirm" => "{\"confirmed\":false," + json[1..],
            "case-alias" => "{\"Confirmed\":true," + json[1..],
            "legacy-field" => "{\"reviewedConfirmed\":true," + json[1..],
            "auto-field" => "{\"automatic\":true," + json[1..],
            "digest" => JsonSerializer.Serialize(request with { Comparison = request.Comparison with { ProofSha256 = "bad" } }, Json),
            "reference-path" => JsonSerializer.Serialize(request with { Comparison = request.Comparison with { ReferenceManagedFileName = "../incumbent.gguf" } }, Json),
            "too-big" => json + new string(' ', 6000),
            _ => json
        };
        var context = Context(json);
        switch (change)
        {
            case "browser": context.Items["PaRuXOwner"] = "browser"; break;
            case "paired": context.Items["PaRuXOwner"] = "device:fixture"; break;
            case "remote": context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.4"); break;
            case "query": context.Request.QueryString = new("?automatic=true"); break;
            case "non-json": context.Request.ContentType = "text/plain"; break;
        }
        var source = new ProofSource(proof);
        using var gate = new SemaphoreSlim(1, 1);
        IResult result = await ReviewedProofPromotionEndpoint.HandleAsync(context, gate,
            () => throw new InvalidOperationException("unexpected state read"), source, () => true,
            (_, _, _) => throw new InvalidOperationException("unexpected writer"));
        Assert.Equal(wantedStatus, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal(0, source.Reads);
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
    }

    [Theory]
    [InlineData("wrong-witness", "promotion_reviewed_proof_changed")]
    [InlineData("fresh-other-proof", "promotion_reviewed_proof_changed")]
    [InlineData("fresh-other-reference", "promotion_reviewed_proof_changed")]
    [InlineData("negative", "promotion_reviewed_proof_changed")]
    [InlineData("policy", "promotion_reviewed_proof_changed")]
    [InlineData("snapshot", "promotion_reviewed_proof_changed")]
    [InlineData("stale-before", "stale_generation")]
    [InlineData("state-changed", "stale_generation")]
    [InlineData("gaming", "gaming_active")]
    [InlineData("busy", "transition_in_progress")]
    public async Task NeitherAnInvalidWitnessNorAChangedSnapshotCanReachTheWriter(string change, string expected)
    {
        var proof = Proof();
        var request = Request(proof);
        if (change == "wrong-witness") request = request with { Comparison = request.Comparison with { ProofSha256 = new('e', 64) } };
        var fresh = change switch
        {
            "fresh-other-proof" => Rehash(proof with { EvidenceLedgerSha256 = new('9', 64) }),
            "fresh-other-reference" => Rehash(proof with
            {
                Incumbent = proof.Incumbent with
                {
                    Identity = proof.Incumbent.Identity with { CandidateKey = new('8', 64), LocalSha256 = new('7', 64) }
                }
            }),
            _ => proof
        };
        var source = new ProofSource(fresh)
        {
            Positive = change != "negative", SnapshotCurrent = change != "snapshot", PolicyCurrent = change != "policy"
        };
        var context = Context(JsonSerializer.Serialize(request, Json));
        using var gate = new SemaphoreSlim(change == "busy" ? 0 : 1, 1);
        int reads = 0;
        IResult result = await ReviewedProofPromotionEndpoint.HandleAsync(context, gate,
            () => new(change == "stale-before" || (++reads > 1 && change == "state-changed") ? 20 : 19, null, null, null, null),
            source, () => change != "gaming", (_, _, _) => throw new InvalidOperationException("unexpected writer"));
        var body = Assert.IsType<CandidateRecommendationTransitionResponse>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        Assert.Equal(expected, body.ReasonCode);
        Assert.Equal(RecommendationTransitionResult.Refused, body.Outcome);
    }

    [Fact]
    public async Task ExactConfirmedProofPassesExactlyOnceToTheProofBoundDelegateNeverTheLegacyOne()
    {
        var proof = Proof();
        var request = Request(proof);
        var source = new ProofSource(proof);
        using var gate = new SemaphoreSlim(1, 1);
        int dispatches = 0;
        var result = await ReviewedProofPromotionEndpoint.HandleAsync(Context(JsonSerializer.Serialize(request, Json)), gate,
            () => new(19, null, null, null, null), source, () => true, (actual, binding, _) =>
            {
                dispatches++;
                Assert.Equal(request, actual);
                Assert.True(binding.Matches(proof, request.ExpectedGeneration));
                return Task.FromResult(new RecommendationTransitionResult(RecommendationTransitionResult.Refused,
                    "fixture_no_write_permitted", request.ExpectedGeneration));
            });
        var response = Assert.IsType<CandidateRecommendationTransitionResponse>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        Assert.Equal("fixture_no_write_permitted", response.ReasonCode);
        Assert.Equal(1, source.Reads);
        Assert.Equal(1, dispatches);
    }

    private static CandidateUtilityComparisonProof Rehash(CandidateUtilityComparisonProof proof) =>
        proof with { ProofSha256 = CandidateUtilityProofDigest.Proof(proof) };

    private sealed class ProofSource(CandidateUtilityComparisonProof proof) : IRecommendationProofSource
    {
        public int Reads;
        public bool Positive = true, SnapshotCurrent = true, PolicyCurrent = true;
        public Task<CandidateUtilityProofResult> CreateProofAsync(string key, string file, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult(new CandidateUtilityProofResult(new(Positive
                ? CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin
                : CandidateUtilityComparisonDisposition.NoWinner, "synthetic"), proof));
        }
        public bool IsPolicyCurrent(CandidateUtilityComparisonProof p) => PolicyCurrent;
        public bool IsSnapshotCurrent(CandidateUtilityComparisonProof p) => SnapshotCurrent;
        public bool? IsSideCurrent(CandidateProofSide side) => throw new InvalidOperationException();
        public string? CheckLicenseEvidence(string key, string file, CandidateProofSide? side) => throw new InvalidOperationException();
        public Task<IDisposable?> CaptureLicenseEvidenceReadLeaseAsync(string key, string file, CandidateProofSide? side,
            CancellationToken ct) => throw new InvalidOperationException();
    }
}
