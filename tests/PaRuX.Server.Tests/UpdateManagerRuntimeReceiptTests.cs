using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class UpdateManagerRuntimeReceiptTests
{
    [Theory]
    [InlineData("accepted", "b2", "updated to b2")]
    [InlineData("first-install", "b2", "updated to b2")]
    [InlineData("rejected", "b1", "still active: b1")]
    [InlineData("deferred", "b1", "performance check deferred")]
    [InlineData("accepted", "b1", "activation not confirmed")]
    [InlineData("rejected", "b2", "activation not confirmed")]
    [InlineData("accepted", null, "activation not confirmed")]
    [InlineData(null, "b2", "activation not confirmed")]
    [InlineData("rejected", "not/a/tag", "activation not confirmed")]
    public void Text_completion_does_not_conflate_candidate_with_active(string? decision, string? active, string expected)
    {
        var review = new ReviewedRuntimeInstall("text-cuda", "b2", null);
        string text = review.DescribeCompletion("CUDA", new RuntimeInstallStatus
        {
            PerformanceDecision = decision, ActiveTag = active
        }, italian: false);
        Assert.Contains(expected, text);
        if (!expected.StartsWith("updated", StringComparison.Ordinal)) Assert.DoesNotContain("updated to", text);
    }

    [Fact]
    public void Media_receipt_must_keep_explicit_variant_and_never_promises_activation()
    {
        var review = new ReviewedRuntimeInstall("media-comfyui", "v2", "nvidia");
        Assert.Contains("install completed: v2 / nvidia", review.DescribeCompletion("Media", new() { Variant = "nvidia" }, false));
        Assert.Contains("not confirmed", review.DescribeCompletion("Media", new() { Variant = "amd" }, false));
        Assert.Contains("non confermato", review.DescribeCompletion("Media", new(), true));
    }

    [Fact]
    public void Foreign_or_malformed_job_is_not_the_reviewed_build_receipt()
    {
        string id = Guid.NewGuid().ToString("N");
        var review = new ReviewedRuntimeInstall("text-cuda", "b2", null);
        var status = new RuntimeInstallStatus { Id = id, Backend = "text-cuda", Tag = "b2" };
        Assert.True(review.IsSameJob(status, id));
        Assert.False(review.IsSameJob(status, Guid.NewGuid().ToString("N")));
        status.Backend = "text-vulkan";
        Assert.False(review.IsSameJob(status, id));
        status.Backend = "text-cuda";
        status.Tag = "b3";
        Assert.False(review.IsSameJob(status, id));
        status.Tag = "b2";
        status.Id = Guid.Empty.ToString("N");
        Assert.False(review.IsSameJob(status, status.Id));
        Assert.Null(ReviewedRuntimeInstall.Capture("text-vulkan", new() { Backend = "text-cuda", Tag = "b2" }));
    }
}
