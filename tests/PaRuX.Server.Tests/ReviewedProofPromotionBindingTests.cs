using System.Collections.Immutable;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ReviewedProofPromotionBindingTests
{
    private static readonly CandidateProofIdentity Challenger = Model('a', "challenger.gguf");
    private static readonly CandidateProofIdentity Incumbent = Model('b', "incumbent.gguf");
    private static readonly CandidateProofEnvironment Environment = new("fixture-hardware", "fixture-runtime",
        "fixture-binary", "fixture-launch", "fixture-workload");

    private static CandidateProofIdentity Model(char id, string file) => new("huggingface", new(id, 64),
        "fixture/repo", new(id, 40), "public/" + file, "https://fixture.invalid/" + file, file, 1024, new(id, 64));

    private static CandidateUtilityComparisonProof Proof()
    {
        var p = CandidateEvaluationProfileCatalog.GeneralChat;
        CandidateProofSide Side(CandidateProofIdentity identity) => new(identity, new('d', 64),
            ImmutableArray<string>.Empty, new('e', 64), new('f', 64));
        return Seal(new(1, p.Capability, p.RouteRole!, p.AutoProfile!, CandidateUtilityPolicyDefinition.CurrentSchemaVersion,
            new('1', 64), p.QualitySuiteId, p.QualitySuiteVersion, p.QualitySuiteSha256, p.QualityProfileId,
            p.QualityProfileVersion, p.QualityProfileSha256, p.PerformanceWorkloadId, p.PerformanceWorkloadVersion,
            p.PerformanceWorkloadSha256, Environment, Environment, new('2', 64), Side(Challenger), Side(Incumbent),
            string.Empty));
    }

    private static CandidateUtilityComparisonProof Seal(CandidateUtilityComparisonProof proof) =>
        proof with { ProofSha256 = CandidateUtilityProofDigest.Proof(proof) };

    private static CandidatePairRecommendationProofWitness Witness(CandidateUtilityComparisonProof proof) =>
        new(proof.ProofSha256, Incumbent.CandidateKey, Incumbent.ManagedFileName, Incumbent.Revision,
            new(Incumbent.LocalSha256, Incumbent.SizeBytes));

    private static CandidateEvaluationReviewedPublisherPin Pin() => new(Challenger.Revision,
        Challenger.LocalSha256, Challenger.SizeBytes);

    [Fact]
    public void NewlyIdenticalProofMatchesOnlyItsOriginalGeneration()
    {
        var proof = Proof();
        var binding = Assert.IsType<ReviewedProofPromotionBinding>(ReviewedProofPromotionBinding.Capture(
            7, Challenger.CandidateKey, Challenger.ManagedFileName, Pin(), Witness(proof)));
        Assert.Equal(7, binding.ExpectedGeneration);
        Assert.True(binding.Matches(Proof(), 7));
        Assert.False(binding.Matches(Proof(), 8));
    }

    [Theory]
    [InlineData("no-witness")]
    [InlineData("no-pin")]
    [InlineData("generation")]
    [InlineData("generation-overflow")]
    [InlineData("digest")]
    [InlineData("incumbent-path")]
    [InlineData("incumbent-revision")]
    [InlineData("incumbent-hash")]
    [InlineData("aliased-file")]
    [InlineData("same-key")]
    [InlineData("same-hash")]
    public void MalformedOrAliasedExpectationCannotBeCaptured(string mode)
    {
        CandidatePairRecommendationProofWitness? witness = Witness(Proof());
        CandidateEvaluationReviewedPublisherPin? pin = Pin();
        long generation = 7;
        switch (mode)
        {
            case "no-witness": witness = null; break;
            case "no-pin": pin = null; break;
            case "generation": generation = -1; break;
            case "generation-overflow": generation = long.MaxValue - 1; break;
            case "digest": witness = witness with { ProofSha256 = new('F', 64) }; break;
            case "incumbent-path": witness = witness with { ReferenceManagedFileName = "../original.gguf" }; break;
            case "incumbent-revision": witness = witness with { ReferenceRevision = "main" }; break;
            case "incumbent-hash": witness = witness with { ReferencePublisherPin = new("bad", 1024) }; break;
            case "aliased-file": witness = witness with { ReferenceManagedFileName = "CHALLENGER.GGUF" }; break;
            case "same-key": witness = witness with { ReferenceCandidateKey = Challenger.CandidateKey }; break;
            case "same-hash": witness = witness with { ReferencePublisherPin = new(Challenger.LocalSha256, 1024) }; break;
        }
        Assert.Null(ReviewedProofPromotionBinding.Capture(generation, Challenger.CandidateKey, Challenger.ManagedFileName, pin, witness));
    }

    [Theory]
    [InlineData("fresh-ledger")]
    [InlineData("incumbent")]
    [InlineData("challenger")]
    [InlineData("policy")]
    [InlineData("host")]
    [InlineData("launch")]
    [InlineData("workload")]
    [InlineData("provenance")]
    [InlineData("forged-old-hash")]
    [InlineData("wrong-role")]
    [InlineData("retired-suite")]
    public void RecomputedProofCannotRepurposeTheReviewedDigest(string mode)
    {
        var reviewed = Proof();
        var binding = Assert.IsType<ReviewedProofPromotionBinding>(ReviewedProofPromotionBinding.Capture(7,
            Challenger.CandidateKey, Challenger.ManagedFileName, Pin(), Witness(reviewed)));
        var changed = mode switch
        {
            "fresh-ledger" or "forged-old-hash" => reviewed with { EvidenceLedgerSha256 = new('9', 64) },
            "incumbent" => reviewed with { Incumbent = reviewed.Incumbent with
                { Identity = Incumbent with { Revision = new('3', 40) } } },
            "challenger" => reviewed with { Challenger = reviewed.Challenger with
                { Identity = Challenger with { RepoFilePath = "different/challenger.gguf" } } },
            "policy" => reviewed with { PolicySha256 = new('9', 64) },
            "host" => reviewed with { QualityEnvironment = Environment with { HardwareFingerprint = "different" } },
            "launch" => reviewed with { QualityEnvironment = Environment with { ConfigurationFingerprint = "different" } },
            "workload" => reviewed with { PerformanceEnvironment = Environment with { WorkloadFingerprint = "different" } },
            "provenance" => reviewed with { Incumbent = reviewed.Incumbent with { SourceProvenanceSha256 = new('9', 64) } },
            "wrong-role" => reviewed with { RouteRole = "coding" },
            "retired-suite" => reviewed with { QualitySuiteVersion = reviewed.QualitySuiteVersion - 1 },
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        if (mode != "forged-old-hash") changed = Seal(changed);
        Assert.False(binding.Matches(changed, 7));
    }

    [Theory]
    [InlineData("incumbent-revision")]
    [InlineData("challenger-revision")]
    [InlineData("incumbent-length")]
    [InlineData("challenger-length")]
    public void ARealCurrentDigestStillCannotAuthorizeDifferentReviewedSideMetadata(string mode)
    {
        var proof = Proof();
        var witness = Witness(proof);
        var pin = Pin();
        if (mode == "incumbent-revision") witness = witness with { ReferenceRevision = new('7', 40) };
        if (mode == "challenger-revision") pin = pin with { Revision = new('7', 40) };
        if (mode == "incumbent-length") witness = witness with { ReferencePublisherPin = new(Incumbent.LocalSha256, 2048) };
        if (mode == "challenger-length") pin = pin with { SizeBytes = 2048 };
        var binding = Assert.IsType<ReviewedProofPromotionBinding>(ReviewedProofPromotionBinding.Capture(7,
            Challenger.CandidateKey, Challenger.ManagedFileName, pin, witness));
        Assert.False(binding.Matches(proof, 7));
    }
}
