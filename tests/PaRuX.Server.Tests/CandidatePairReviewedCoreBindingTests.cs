using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidatePairReviewedCoreBindingTests
{
    [Fact]
    public void Paired_comparison_and_eligibility_use_the_same_attested_inventory_peer()
    {
        string view = AppSource("Views", "ModelHubView.cs");
        string comparison = Between(view, "private async Task CompareCandidateUtilityAsync(", "#if DEBUG");
        Assert.Contains("pairPeer = shortlistMatchingKeys is null ? TryGetShortlistInventoryPeer()", comparison);
        Assert.Contains("OwnsReviewedPairPeer(pairPeer)", comparison);
        Assert.Contains("CompareCandidateUtilityAsync(request, pairPeer!, ct)", comparison);
        Assert.Contains("ReadSimpleManualAdoptionStatusAsync(pairPeer!, ct)", comparison);
        RequireOrder(comparison, "IncludeRecommendationProofWitness = reviewedCapability", "CompareCandidateUtilityAsync(request, pairPeer!, ct)",
            "ReadReviewedProofPromotionCapabilityAsync(pairPeer!, ct)", "AdvancedReviewedPairPromotion.Capture(");
        Assert.Contains("pairReview?.Peer != pairPeer", comparison);
        Assert.Contains("OwnsReviewedPairPeer(pairReview.Peer)", comparison);
        Assert.Contains("CaptureUtilityPairReview(candidateKey) == pairReview", comparison);
        Assert.Contains("_candidateUtilityPairTargets[candidateKey] = pairReview", comparison);

        string client = AppSource("Services", "ModelDownloadClient.cs");
        string read = Between(client, "private static async Task<T> ReadReviewedRecommendationAsync<T>",
            "internal async Task<CandidateMeasuredShortlistRead>");
        RequireOrder(read, "RequireReviewedRecommendationCore(reviewedCore, ct);",
            "client.SendAsync(request, ct)");
        RequireOrder(read, "client.SendAsync(request, ct)",
            "RequireReviewedRecommendationCore(reviewedCore, ct);");
        Assert.Contains("CreateRecommendationPeerClient(reviewedCore, timeout)", read);
        Assert.Contains("method == HttpMethod.Get ? RecommendationWireJson : null", read);
        Assert.DoesNotContain("EnsureRunningAsync", read);
    }

    [Fact]
    public void Promotion_rechecks_the_exact_review_after_owner_confirmation_and_does_not_repeat_the_request()
    {
        string view = AppSource("Views", "ModelHubView.cs");
        string promote = Between(view, "private async Task PromoteCandidateAsync(", "private async Task RollbackRecommendationAsync(");
        RequireOrder(promote, "await ConfirmRecommendationTransitionAsync(confirm)",
            "_recommendationStatus != status || !OwnsReviewedPairPeer(reviewed.Peer)", "await RunRecommendationTransitionAsync");
        RequireOrder(promote, "ReferenceEquals(currentProof, displayed)", "displayed.CreateRequest(current, status, dispatchAt)",
            "PromoteReviewedProofAsync(exact, reviewed.Peer, CancellationToken.None)");
        Assert.DoesNotContain("PromoteCandidateRecommendationAsync(", promote);
        Assert.DoesNotContain("ForReviewedFile(", promote);
        Assert.Contains("_measuredShortlistVisit.Owns(reviewVisit, _activeTab == ModelHubTab.Text)", promote);

        string transition = Between(view, "private async Task RunRecommendationTransitionAsync(", "private async Task IgnoreCandidateAsync(");
        Assert.Equal(1, transition.Split("await send()", StringSplitOptions.None).Length - 1);
        RequireOrder(transition, "else observed = await ModelDownloadClient.Current.ReadReviewedCandidateRecommendationStatusAsync(reviewedCore,",
            "if (reviewedCore is not null && !ReviewCoreStillOwned())", "receipt = null;", "observed = null;",
            "ReadPreviouslyConfirmedStoredRecommendationAsync(",
            "if (!exactStored || !expected.IsFreshAt(DateTimeOffset.UtcNow)) receipt = null;",
            "_recommendationStatus = observed;");
    }

    [Fact]
    public void Reviewed_promotion_pins_the_post_to_the_exact_authenticated_process_without_the_legacy_start_branch()
    {
        string client = AppSource("Services", "ModelDownloadClient.cs");
        string transport = Between(client, "private static async Task<CandidateRecommendationTransitionResponse> SendRecommendationTransitionAsync(",
            "public async Task<CandidateEvaluationJobStatus?> GetCandidateEvaluationJobAsync(");
        Assert.Contains("if (reviewedCore is null)\n                server = await PaRuXServerController.Current.EnsureRunningAsync", transport);
        Assert.Contains("reviewedCore?.OwnerToken ?? server!.Token", transport);
        RequireOrder(transport, "RequireReviewedRecommendationCore(reviewedCore, ct);", "CreateRecommendationPeerClient(reviewedCore, TimeSpan.FromSeconds(30))",
            "(reviewedClient ?? Http).SendAsync(", "if (reviewedCore is not null) RequireReviewedRecommendationCore(reviewedCore, ct);");
        Assert.Equal(1, transport.Split(".SendAsync(", StringSplitOptions.None).Length - 1);
        Assert.Contains("new PaRuX.Server.ExpectedPeerIdentity(reviewedCore.ProcessId,", transport);
        Assert.Contains("reviewedCore.ProcessStartUtcTicks, reviewedCore.ImagePath", transport);
        Assert.Contains("endpoint.Port == reviewedCore.Endpoint.Port", transport);
        Assert.Contains("allowUnattestedWhenPlatformUnsupported: false", transport);
    }

    [Fact]
    public void Measured_receipts_are_timed_by_the_exact_reviewed_transport_call()
    {
        string client = AppSource("Services", "ModelDownloadClient.cs");
        string pair = Between(client, "Task<CandidateUtilityComparisonResponse> CompareCandidateUtilityAsync(",
            "Task<CandidateRecommendationStatusResponse> ReadReviewedCandidateRecommendationStatusAsync(");
        RequireOrder(pair, "DateTimeOffset requestedUtc = DateTimeOffset.UtcNow;",
            "await ReadReviewedRecommendationAsync<CandidateUtilityComparisonResponse>(",
            "BindPairVerificationToRead(response, requestedUtc, DateTimeOffset.UtcNow)");

        string shortlist = Between(client, "Task<CandidateMeasuredShortlistRead> ReadMeasuredShortlistAsync(",
            "Task<CandidateRecommendationStatusResponse?> ReadRunningCandidateRecommendationStatusAsync(");
        RequireOrder(shortlist, "TryReadReviewedCoreIdentity() != reviewedCore",
            "DateTimeOffset requestedUtc = DateTimeOffset.UtcNow;",
            "await MediaCheckpointsClient.SendReviewedAsync<CandidateMeasuredShortlistRead>(",
            "TryReadReviewedCoreIdentity() == reviewedCore",
            "BindShortlistVerificationToRead(response, requestedUtc, DateTimeOffset.UtcNow)");
    }

    [Fact]
    public void Rollback_rechecks_the_exact_previous_target_on_the_same_core_before_consent_and_dispatch()
    {
        string view = AppSource("Views", "ModelHubView.cs");
        string rollback = Between(view, "private async Task RollbackRecommendationAsync(", "private string DescribeWithdrawalBlock");
        RequireOrder(rollback, "_measuredShortlistVisit.Capture()", "TryReadReviewedCoreIdentity() is not { } reviewedCore",
            "await ModelDownloadClient.Current.ReadReviewedCandidateRecommendationStatusAsync(",
            "reviewed.MatchesAttestedStatus(attested, reviewedCore,", "if (!confirmed)",
            "await ConfirmRecommendationTransitionAsync(confirm)", "if (!IsCurrentReview()) return;",
            "TryReadReviewedCoreIdentity() != reviewedCore", "await RunRecommendationTransitionAsync",
            "ForReviewedPrevious(reviewed.Generation, reviewed.Previous)",
            "reviewedCore, CancellationToken.None), showRollbackResult: true, reviewedCore: reviewedCore");
        Assert.Contains("_measuredShortlistVisit.Owns(reviewVisit, _activeTab == ModelHubTab.Text)", rollback);
        Assert.DoesNotContain("EnsureRunningAsync", rollback);

        string client = AppSource("Services", "ModelDownloadClient.cs");
        string send = Between(client, "Task<CandidateRecommendationTransitionResponse> RollbackCandidateRecommendationAsync(",
            "Task<CandidateRecommendationTransitionResponse> WithdrawCandidateRecommendationAsync(");
        Assert.Contains("WorkflowQueueIdentity reviewedCore", send);
        Assert.Contains("request, ct, reviewedCore", send);
        Assert.DoesNotContain("EnsureRunningAsync", send);

        string transition = Between(view, "private async Task RunRecommendationTransitionAsync(", "private async Task IgnoreCandidateAsync(");
        Assert.Contains("PaRuXServerController.TryReadReviewedCoreIdentity() == reviewedCore", transition);
        Assert.Contains("else observed = await ModelDownloadClient.Current.ReadReviewedCandidateRecommendationStatusAsync(reviewedCore,", transition);
        Assert.Equal(1, transition.Split("await send()", StringSplitOptions.None).Length - 1);
    }

    private static void RequireOrder(string source, params string[] pieces)
    {
        int position = 0;
        foreach (string piece in pieces)
        {
            int index = source.IndexOf(piece, position, StringComparison.Ordinal);
            Assert.True(index >= 0, piece);
            position = index + piece.Length;
        }
    }

    private static string Between(string text, string after, string before)
    {
        int start = text.IndexOf(after, StringComparison.Ordinal);
        Assert.True(start >= 0, after);
        int end = text.IndexOf(before, start + after.Length, StringComparison.Ordinal);
        Assert.True(end > start, before);
        return text[start..end];
    }

    private static string AppSource(string area, string file)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root!.FullName, "src", "PaRuX.App", area, file)).ReplaceLineEndings("\n");
    }
}
