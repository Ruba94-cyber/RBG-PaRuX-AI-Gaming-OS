using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateUtilityPairJobReviewTests
{
    [Theory]
    [InlineData("same", true)]
    [InlineData("other-job", false)]
    [InlineData("changed-start", false)]
    [InlineData("changed-completion", false)]
    [InlineData("unknown-completion", false)]
    [InlineData("local-time", false)]
    [InlineData("invalid-job-id", false)]
    [InlineData("wrong-candidate", false)]
    [InlineData("running", false)]
    [InlineData("not-eligible", false)]
    [InlineData("same-job-different-file", false)]
    [InlineData("same-job-different-peer", false)]
    public void Retains_only_the_exact_reviewed_completed_job(string scenario, bool retained)
    {
        string candidateKey = new('a', 64);
        var target = new DiscoverSpeedTarget(candidateKey, new("demo.gguf", "fixture", 1024, DateTime.UnixEpoch),
            "fixture/model", new string('b', 40), "demo.gguf", "fixture", new string('c', 64));
        var peer = new WorkflowQueueIdentity(new Uri("http://127.0.0.1:51123"), "fixture", 2, 3, 4, "fixture", "fixture");
        var job = new CandidateEvaluationJobStatus
        {
            CandidateKey = candidateKey, JobId = new string('d', 32), Status = "Completed",
            StartedUtc = DateTime.UnixEpoch.AddSeconds(1), CompletedUtc = DateTime.UnixEpoch.AddSeconds(2),
            Eligibility = "EligibleForFurtherReview"
        };
        var original = Assert.IsType<CandidateUtilityPairReview>(CandidateUtilityPairReview.Capture(target, peer, job));
        switch (scenario)
        {
            case "other-job": job.JobId = new string('e', 32); break;
            case "changed-start": job.StartedUtc = job.StartedUtc.AddTicks(1); break;
            case "changed-completion": job.CompletedUtc = job.CompletedUtc!.Value.AddTicks(1); break;
            case "unknown-completion": job.CompletedUtc = null; break;
            case "local-time": job.StartedUtc = DateTime.SpecifyKind(job.StartedUtc, DateTimeKind.Local); break;
            case "invalid-job-id": job.JobId = "unknown"; break;
            case "wrong-candidate": job.CandidateKey = new string('f', 64); break;
            case "running": job.Status = "running"; break;
            case "not-eligible": job.Eligibility = "not-eligible"; break;
            case "same-job-different-file": target = target with { Sha256 = new string('1', 64) }; break;
            case "same-job-different-peer": peer = peer with { ProcessStartUtcTicks = 6 }; break;
        }
        Assert.Equal(retained, original == CandidateUtilityPairReview.Capture(target, peer, job));
    }

    [Fact]
    public void Pair_observation_is_rechecked_at_display_response_and_existing_owner_confirmation()
    {
        string relative = Path.Combine("src", "PaRuX.App", "Views", "ModelHubView.cs");
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("CaptureUtilityPairReview(candidateKey, requireNewReviewAdmission: false) == recorded", source);
        Assert.Contains("CaptureUtilityPairReview(candidate.Key, requireNewReviewAdmission: false) == comparedTarget", source);
        Assert.Contains("CaptureUtilityPairReview(candidateKey) == pairReview", source);
        Assert.Contains("CandidateUtilityPairReview? displayedPairReview = CaptureUtilityPairReview(candidate.Key);", source);
        Assert.Contains("CompareCandidateUtilityAsync(candidate.Key, pairReview: displayedPairReview)", source);
        Assert.Contains("if (response == null || !IsCurrentComparison()) return;", source);
        Assert.Contains("current != reviewed || CaptureUtilityPairReview(candidateKey) != reviewed", source);
        Assert.Contains("ConfirmRecommendationTransitionAsync(confirm)", source);
    }
}
