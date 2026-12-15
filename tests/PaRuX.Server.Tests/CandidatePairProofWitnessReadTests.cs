using System.Collections.Immutable;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidatePairProofWitnessReadTests
{
    private static readonly string Policy = new('f', 64);
    private static readonly CandidateProofIdentity Challenger = Id('a', "challenger.gguf");
    private static readonly CandidateProofIdentity Reference = Id('b', "reference.gguf");
    private static readonly CandidateProofEnvironment Quality = new("fixture-hardware", "fixture-runtime",
        "fixture-binary", "fixture-launch", "fixture-quality");
    private static readonly CandidateProofEnvironment Performance = Quality with { WorkloadFingerprint = "fixture-performance" };

    private static CandidateProofIdentity Id(char hash, string file) => new("huggingface",
        new string(hash, 64), "fixture/repo", new string(hash, 40), "public/" + file,
        "https://fixture.invalid/" + file, file, 512, new string(hash, 64));

    private static CandidateUtilityComparisonRequest Request(bool explicitReview = true) =>
        new(Challenger.CandidateKey, Challenger.ManagedFileName) { ReviewedPublisherSha256 = Challenger.LocalSha256,
            ReviewedPublisherSizeBytes = Challenger.SizeBytes, IncludeRecommendationProofWitness = explicitReview };

    private static CandidateUtilityComparisonProof Proof(string change)
    {
        var profile = CandidateEvaluationProfileCatalog.GeneralChat;
        CandidateProofSide Side(CandidateProofIdentity identity) => new(identity, new('d', 64),
            ImmutableArray<string>.Empty, new('e', 64), new('f', 64));
        var proof = new CandidateUtilityComparisonProof(1, profile.Capability, profile.RouteRole!, profile.AutoProfile!,
            CandidateUtilityPolicyDefinition.CurrentSchemaVersion, change == "policy" ? new('4', 64) : Policy,
            profile.QualitySuiteId, change == "suite" ? profile.QualitySuiteVersion - 1 : profile.QualitySuiteVersion,
            profile.QualitySuiteSha256, profile.QualityProfileId, profile.QualityProfileVersion,
            profile.QualityProfileSha256, profile.PerformanceWorkloadId, profile.PerformanceWorkloadVersion,
            profile.PerformanceWorkloadSha256, change == "hardware" ? Quality with { HardwareFingerprint = "different" } : Quality,
            Performance, new('c', 64),
            Side(change == "challenger" ? Challenger with { Revision = new('5', 40) } : Challenger),
            Side(change == "incumbent" ? Reference with { LocalSha256 = new('7', 64) } : Reference), string.Empty);
        return proof with { ProofSha256 = change == "digest" ? new('8', 64) : CandidateUtilityProofDigest.Proof(proof) };
    }

    [Theory]
    [InlineData(true, true, false, true, "available")]
    [InlineData(true, true, false, false, "unavailable")]
    [InlineData(true, true, true, true, "busy")]
    [InlineData(false, true, false, true, "not_applicable")]
    [InlineData(false, true, false, false, "not_applicable")]
    [InlineData(true, false, false, true, null)]
    public void WitnessStatusDoesNotRewriteThePairDecisionOrGrantAuthority(bool positive, bool requested,
        bool busy, bool foundProof, string? expectedStatus)
    {
        var disposition = positive ? "CandidateMeetsReferenceMargin" : "NoWinner";
        var reason = positive ? "candidate_meets_reference_margin" : "quality_insufficient_runs";
        var pair = new CandidateUtilityComparisonResponse(disposition, reason, CandidateEvaluationScope.GeneralChatCapability,
            RequiresHumanReview: true, IsRecommendation: false, PromotionPerformed: false, RoutingChanged: false,
            Interpretation: "fixture");
        var witness = foundProof ? new CandidatePairRecommendationProofWitness(new('e', 64), Reference.CandidateKey,
            Reference.ManagedFileName, Reference.Revision, new(Reference.LocalSha256, Reference.SizeBytes)) : null;
        var response = CandidatePairProofWitnessRead.Attach(pair, requested, witness, busy);
        Assert.Equal(disposition, response.Disposition);
        Assert.Equal(reason, response.ReasonCode);
        Assert.Equal(expectedStatus, response.RecommendationProofStatus);
        Assert.Equal(expectedStatus == "available" ? witness : null, response.RecommendationProofWitness);
        Assert.True(response.RequiresHumanReview);
        Assert.False(response.IsRecommendation);
        Assert.False(response.PromotionPerformed);
        Assert.False(response.RoutingChanged);
    }

    [Fact]
    public async Task PositiveProofReturnsExactReferenceAndCanonicalFullProofDigestWithoutPaths()
    {
        var proof = Proof("exact");
        var source = new Source(proof);
        var live = new Live();
        var witness = Assert.IsType<CandidatePairRecommendationProofWitness>(
            await Read(Request(), source, live, () => true));
        Assert.Equal(proof.ProofSha256, witness.ProofSha256);
        Assert.Equal(Reference.CandidateKey, witness.ReferenceCandidateKey);
        Assert.Equal("reference.gguf", witness.ReferenceManagedFileName);
        Assert.Equal(Reference.Revision, witness.ReferenceRevision);
        Assert.True(witness.ReferencePublisherPin.Matches(Reference.LocalSha256, Reference.SizeBytes));
        var json = System.Text.Json.JsonSerializer.Serialize(witness);
        Assert.DoesNotContain("fixture/reference.gguf", json);
        Assert.DoesNotContain("fixture.invalid", json);
        Assert.DoesNotContain("fixture-hardware", json);
        Assert.Equal(1, source.Reads);
        Assert.Equal(1, live.Reads);
    }

    [Theory]
    [InlineData("non-opt-in", 0, 0)]
    [InlineData("gaming", 0, 0)]
    [InlineData("negative", 1, 0)]
    [InlineData("incumbent", 1, 0)]
    [InlineData("challenger", 1, 0)]
    [InlineData("digest", 1, 0)]
    [InlineData("suite", 1, 0)]
    [InlineData("policy", 1, 0)]
    [InlineData("hardware", 1, 0)]
    [InlineData("file-path", 1, 1)]
    [InlineData("live-unhealthy", 1, 1)]
    [InlineData("live-sha", 1, 1)]
    [InlineData("late-gaming", 1, 1)]
    [InlineData("snapshot", 1, 1)]
    [InlineData("policy-refresh", 1, 1)]
    public async Task ChangedOrUnprovenPairNeverReturnsWitness(string change, int proofReads, int liveReads)
    {
        bool mayRead = change != "gaming";
        var source = new Source(Proof(change))
        {
            Positive = change != "negative", PolicyCurrent = change != "policy-refresh",
            SnapshotCurrent = change != "snapshot"
        };
        var live = new Live
        {
            Path = change == "file-path" ? "fixture/other.gguf" : "fixture/reference.gguf",
            Healthy = change != "live-unhealthy", SameModel = change != "live-sha",
            OnRead = () => { if (change == "late-gaming") mayRead = false; }
        };
        Assert.Null(await Read(Request(change != "non-opt-in"), source, live, () => mayRead));
        Assert.Equal(proofReads, source.Reads);
        Assert.Equal(liveReads, live.Reads);
    }

    private static Task<CandidatePairRecommendationProofWitness?> Read(CandidateUtilityComparisonRequest request,
        Source source, Live live, Func<bool> mayRead) =>
        CandidatePairProofWitnessRead.ReadAsync(request, CandidateUtilityReviewedPublisherPin.FromRequest(request)!,
            Challenger, Reference, Policy, Quality, Performance, source, live, "fixture/reference.gguf", mayRead, default);

    private sealed class Source(CandidateUtilityComparisonProof proof) : IRecommendationProofSource
    {
        public int Reads;
        public bool Positive = true, PolicyCurrent = true, SnapshotCurrent = true;

        public Task<CandidateUtilityProofResult> CreateProofAsync(string key, string file, CancellationToken ct)
        {
            Reads++;
            Assert.Equal(Challenger.CandidateKey, key);
            Assert.Equal(Challenger.ManagedFileName, file);
            return Task.FromResult(new CandidateUtilityProofResult(new(Positive
                ? CandidateUtilityComparisonDisposition.CandidateMeetsReferenceMargin : CandidateUtilityComparisonDisposition.NoWinner,
                "synthetic"), proof));
        }
        public bool IsPolicyCurrent(CandidateUtilityComparisonProof _) => PolicyCurrent;
        public bool IsSnapshotCurrent(CandidateUtilityComparisonProof _) => SnapshotCurrent;
        public bool? IsSideCurrent(CandidateProofSide _) => throw new InvalidOperationException();
        public string? CheckLicenseEvidence(string key, string file, CandidateProofSide? side) => throw new InvalidOperationException();
        public Task<IDisposable?> CaptureLicenseEvidenceReadLeaseAsync(string key, string file, CandidateProofSide? side,
            CancellationToken ct) => throw new InvalidOperationException();
    }

    private sealed class Live : IActiveTextModelIdentitySource
    {
        public int Reads;
        public bool Healthy = true, SameModel = true;
        public string Path = "fixture/reference.gguf";
        public Action? OnRead;
        public Task<(bool Healthy, string? ActivePath)> ReadAsync(CancellationToken ct)
        {
            Reads++;
            OnRead?.Invoke();
            return Task.FromResult((Healthy, (string?)Path));
        }
        public bool IsSameLiveModel(string path, string sha, bool healthy) =>
            SameModel && path == Path && sha == Reference.LocalSha256 && healthy;
    }
}
