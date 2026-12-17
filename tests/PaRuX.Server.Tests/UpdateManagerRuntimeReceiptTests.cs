using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class UpdateManagerRuntimeReceiptTests
{
    private static WorkflowQueueIdentity TestCore(int pid = 10) =>
        new(new Uri("http://127.0.0.1:19830"), "inert", pid, 20, 30, "inert-image", "inert-bootstrap");

    private static RuntimeBuildOption ReviewRow(int? version = ReviewedComfyRuntimeProtocol.Version) =>
        new() { Backend = "media-comfyui", Tag = "v1.test", Variant = "nvidia", AssetSizeBytes = 100,
            ReviewedComfyVariantVersion = version };

    [Theory]
    [InlineData(null, false)]
    [InlineData(0, false)]
    [InlineData(2, false)]
    [InlineData(ReviewedComfyRuntimeProtocol.Version, true)]
    public void Only_positive_protocol_rows_offer_an_exact_review(int? version, bool offered)
    {
        var row = ReviewRow(version);
        var peer = TestCore();
        var reviews = ReviewedComfyRuntimeOffer.Capture(peer, [row]);
        if (!offered) { Assert.Empty(reviews); return; }

        var review = Assert.Single(reviews);
        row.Variant = "nvidia-cu126";
        row.Tag = "v-replaced";
        row.ReviewedComfyVariantVersion = null;
        Assert.Equal(peer, review.Core);
        var request = review.ToRequest();
        Assert.Equal("v1.test", request.Tag);
        Assert.Equal("nvidia", request.Variant);
        Assert.Equal(ReviewedComfyRuntimeProtocol.Version, request.ReviewedComfyVariantVersion);
        Assert.True(request.AutoUnload);
    }

    [Fact]
    public void Incomplete_duplicate_or_noncanonical_review_offer_is_not_selectable()
    {
        var peer = TestCore();
        var row = ReviewRow();
        Assert.Empty(ReviewedComfyRuntimeOffer.Capture(peer, [row, ReviewRow(null)]));
        row.Variant = "nvidia_cu126";
        Assert.Empty(ReviewedComfyRuntimeOffer.Capture(peer, [row]));
        row.Variant = "nvidia";
        row.AssetSizeBytes = 0;
        Assert.Empty(ReviewedComfyRuntimeOffer.Capture(peer, [row]));
    }

    [Fact]
    public async Task Reviewed_transport_never_dispatches_to_replaced_core_or_accepts_its_result()
    {
        var peer = TestCore();
        WorkflowQueueIdentity? current = TestCore(11);
        int sends = 0;
        Task<string> Send(WorkflowQueueIdentity dispatched, CancellationToken ct)
        {
            Assert.Equal(peer, dispatched);
            sends++;
            return Task.FromResult("inert");
        }

        await Assert.ThrowsAsync<LocalAiException>(() =>
            ReviewedComfyRuntimeOffer.ObserveCoreAsync(peer, () => current, Send, default));
        Assert.Equal(0, sends);
        current = null;
        await Assert.ThrowsAsync<LocalAiException>(() =>
            ReviewedComfyRuntimeOffer.ObserveCoreAsync(peer, () => current, Send, default));
        Assert.Equal(0, sends);

        current = peer;
        var held = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receipt = ReviewedComfyRuntimeOffer.ObserveCoreAsync(peer, () => current, (dispatched, _) =>
        {
            Assert.Equal(peer, dispatched);
            sends++;
            return held.Task;
        }, default);
        current = TestCore(11);
        held.SetResult("inert");
        await Assert.ThrowsAsync<LocalAiException>(() => receipt);
        Assert.Equal(1, sends);

        current = peer;
        Assert.Equal("inert", await ReviewedComfyRuntimeOffer.ObserveCoreAsync(peer, () => current, Send, default));
        Assert.Equal(2, sends);
    }

    [Theory]
    [InlineData("nvidia", ReviewedComfyRuntimeProtocol.Version, true)]
    [InlineData("nvidia-cu126", ReviewedComfyRuntimeProtocol.Version, false)]
    [InlineData(null, ReviewedComfyRuntimeProtocol.Version, false)]
    [InlineData("nvidia", null, false)]
    public void Exact_job_receipt_uses_the_same_variant_and_version(string? variant, int? version, bool expected)
    {
        var review = Assert.Single(ReviewedComfyRuntimeOffer.Capture(TestCore(), [ReviewRow()]));
        string id = Guid.NewGuid().ToString("N");
        Assert.Equal(expected, review.Build.IsSameJob(new RuntimeInstallStatus
        {
            Id = id, Backend = "media-comfyui", Tag = "v1.test", Variant = variant,
            ReviewedComfyVariantVersion = version
        }, id));
    }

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

    [Fact]
    public void Rollback_inventory_must_identify_the_single_exact_active_build()
    {
        RuntimeBuildOption Row(string toolkit, bool active, string backend = "text-cuda") => new()
        {
            Backend = backend, Tag = "build1", CudaToolkit = toolkit, InstalledLocally = true, IsActive = active
        };

        ReviewedRuntimeRollback review = Assert.Single(ReviewedRuntimeRollback.Targets("text-cuda", [Row("13.1", false)]));
        Assert.Equal("build1 / CUDA 13.1", review.Label);
        Assert.True(review.IsObservedActive([Row("12.6", false), Row("13.1", true)]));
        Assert.False(review.IsObservedActive([Row("12.6", true)]));
        Assert.False(review.IsObservedActive([Row("12.6", true), Row("13.1", true)]));
        Assert.False(review.IsObservedActive([Row("13.1", false), Row("13.1", true)]));
        Assert.False(review.IsObservedActive([null!, Row("13.1", true)]));
        Assert.Empty(ReviewedRuntimeRollback.Targets("text-cuda", [Row("13.1", false), Row("13.1", true)]));
        Assert.Empty(ReviewedRuntimeRollback.Targets("text-cuda", [Row("13.1", false, "text-vulkan")]));
    }

    [Fact]
    public void Media_rollback_requires_a_reviewed_installed_variant_and_keeps_legacy_builds()
    {
        RuntimeBuildOption Row(string? variant, bool active = false) => new()
        {
            Backend = "media-comfyui", Tag = "legacy", Variant = variant, InstalledLocally = true, IsActive = active
        };
        Assert.Null(ReviewedRuntimeRollback.Capture("media-comfyui", Row(null)));
        ReviewedRuntimeRollback review = Assert.Single(ReviewedRuntimeRollback.Targets("media-comfyui", [Row("legacy")]));
        Assert.False(review.IsObservedActive([Row("nvidia", true)]));
        Assert.True(review.IsObservedActive([Row("legacy", true)]));
    }
}
