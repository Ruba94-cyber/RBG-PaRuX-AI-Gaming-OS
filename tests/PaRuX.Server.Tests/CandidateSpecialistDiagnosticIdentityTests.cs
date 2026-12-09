using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateSpecialistDiagnosticIdentityTests
{
    [Fact]
    public void Coding_diagnostic_does_not_change_the_existing_reasoning_identity_or_gain_utility_scope()
    {
        Assert.Equal("3fa9169d7e0c891c87cd36337ececefb8a69912eb2ca71b11028812d9eb12e75",
            CandidateReasoningDiagnosticSuite.ProfileSha256);
        Assert.Equal("49428eac0938ffa528800fb305942d860610a5e401cb1f364518dd718b4f4df0",
            CandidateReasoningDiagnosticSuite.SuiteSha256);
        var coding = CandidateEvaluationProfileCatalog.CodingDiagnostic;
        var reasoning = CandidateEvaluationProfileCatalog.ReasoningDiagnostic;
        Assert.True(coding.QualityOnly && reasoning.QualityOnly);
        Assert.Equal("coding", coding.RouteRole);
        Assert.Null(coding.AutoProfile);
        Assert.Equal(8, coding.QualityCases.Count);
        Assert.All(coding.QualityCases, item => Assert.True(item.Critical && item.ProductionRequestParity && !item.Json));
        Assert.NotEqual(coding.QualitySuiteSha256, reasoning.QualitySuiteSha256);
        Assert.NotEqual(coding.QualityWorkloadFingerprint, reasoning.QualityWorkloadFingerprint);
        Assert.False(CandidateEvaluationProfileCatalog.TryResolveCapability(coding.Capability, out _));

        Assert.False(CandidateEvaluationScope.IsExactSpecialistDiagnostic(coding.Capability, reasoning.QualitySuiteId,
            coding.QualitySuiteVersion, coding.QualityProfileId, coding.QualityProfileVersion));
        Assert.False(CandidateEvaluationScope.IsExactSpecialistDiagnostic(coding.Capability, coding.QualitySuiteId,
            coding.QualitySuiteVersion, reasoning.QualityProfileId, coding.QualityProfileVersion));
    }
}
