using Xunit;

namespace PaRuX.Server.Tests;

public sealed class OnboardingCancellationWiringTests
{
    [Fact]
    public void Onboarding_cancellation_attests_the_original_Core_and_reads_terminal_status()
    {
        string view = ReadSource("src", "PaRuX.App", "Views", "OnboardingView.AutoSetup.cs");
        Assert.Contains("StartReviewedOnboardingPlanAsync(peer, request, ct)", view);
        Assert.Contains("OwnerOf(peer) != owner) return Array.Empty<string>();", view);
        Assert.Contains("Parallel.ForEachAsync(exact", view);
        Assert.Contains("RequestReviewedOnboardingStopAsync(peer, id, token)", view);
        Assert.Contains("ReadReviewedOnboardingDownloadsAsync(peer, read.Token)", view);
        Assert.Contains("TerminalIds(exact, rows)", view);
        Assert.DoesNotContain("CancelDownloadAsync(id,", view);
    }

    [Fact]
    public void Explicit_recheck_stays_read_only_and_returns_before_starting_setup_again()
    {
        string service = ReadSource("src", "PaRuX.App", "Services", "OnboardingAutoSetup.cs");
        Assert.Contains("RecheckCancelledDownloadsAsync(CancellationToken ct) =>\n            SettleCancelledDownloadsAsync(requestStop: false, ct);",
            service.Replace("\r\n", "\n", StringComparison.Ordinal));
        string view = ReadSource("src", "PaRuX.App", "Views", "OnboardingView.AutoSetup.cs");
        int begin = view.IndexOf("private async void AutoSetupStart_Click", StringComparison.Ordinal);
        int check = view.IndexOf("await _autoSetup.RecheckCancelledDownloadsAsync", begin, StringComparison.Ordinal);
        int start = view.IndexOf("_autoSetup.Start();", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && check > begin && start > check);
        Assert.Contains("return;", view[check..start]);
    }

    [Fact]
    public void Cancellation_transport_uses_a_bounded_exact_peer_without_reconnect()
    {
        string client = ReadSource("src", "PaRuX.App", "Services", "ModelDownloadClient.cs");
        int begin = client.IndexOf("internal async Task RequestReviewedOnboardingStopAsync", StringComparison.Ordinal);
        int end = client.IndexOf("public Task CancelDownloadAsync", begin, StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string exactPath = client[begin..end];
        Assert.Contains("CreateRecommendationPeerClient(peer, TimeSpan.FromSeconds(4)", exactPath);
        Assert.Equal(2, exactPath.Split("RequireReviewedRecommendationCore(peer, ct)", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("EnsureRunningAsync", exactPath);
        Assert.DoesNotContain("IsSuccessStatusCode", exactPath);
    }

    [Fact]
    public void Reviewed_progress_preference_and_assignment_use_only_the_original_attested_peer()
    {
        string view = ReadSource("src", "PaRuX.App", "Views", "OnboardingView.AutoSetup.cs");
        int begin = view.IndexOf("private static WorkflowQueueIdentity RequireDownloadPeer", StringComparison.Ordinal);
        int end = view.IndexOf("public async Task<IReadOnlyList<string>> SettleDownloadsAsync", begin, StringComparison.Ordinal);
        string reviewed = view[begin..end];
        Assert.Contains("TryReadReviewedCoreIdentity()", reviewed);
        Assert.Contains("OwnerOf(peer) != owner", reviewed);
        Assert.Contains("ReadReviewedOnboardingDownloadsAsync(RequireDownloadPeer(owner, ct), ct)", reviewed);
        Assert.Contains("ReadReviewedOnboardingChatPreferenceAsync(RequireDownloadPeer(owner, ct), ct)", reviewed);
        Assert.Contains("AssignReviewedOnboardingRolesAsync(RequireDownloadPeer(owner, ct), ct)", reviewed);
        Assert.DoesNotContain("EnsureRunningAsync", reviewed);

        string client = ReadSource("src", "PaRuX.App", "Services", "ModelDownloadClient.cs");
        begin = client.IndexOf("private static async Task<T> SendManualGgufAsync<T>", StringComparison.Ordinal);
        end = client.IndexOf("public Task<List<RecommendedModel>> GetRecommendedAsync", begin, StringComparison.Ordinal);
        string transport = client[begin..end];
        // Before dispatch, after the reply, and (c598497f1) before trusting a quota refusal.
        Assert.Equal(3, transport.Split("RequireReviewedRecommendationCore(peer, ct)", StringSplitOptions.None).Length - 1);
        Assert.Matches(@"RequireReviewedRecommendationCore\(peer, ct\);\s*if \(exactRefusal\) throw", transport);
        Assert.Contains("CreateRecommendationPeerClient(peer", transport);
        Assert.DoesNotContain("EnsureRunningAsync", transport);
        Assert.Contains("SendManualGgufAsync<List<ModelDownloadStatus>>(peer, HttpMethod.Get, \"/api/v1/models/downloads\"", client);
        Assert.Contains("SendManualGgufAsync<ChatRoutingPreferenceDto>(peer, HttpMethod.Get, \"/api/v1/chat/model-routing\"", client);
        Assert.Contains("SendManualGgufAsync<RoleAutoAssignResponse>(peer, HttpMethod.Post, \"/api/v1/models/roles/auto-assign\"", client);

        // dcae7af34: a pinned plan has its own dispatch, gated on the exact reviewed plan and Core.
        Assert.Matches(@"started = expectedPublisherFiles is not null\s*\? await client\.StartReviewedTextWeightsPlanAsync\(RequireTextWeightsReview\(plan\), request, ct\)", view);
        int gate = view.IndexOf("private WorkflowQueueIdentity RequireTextWeightsReview(", StringComparison.Ordinal);
        int gateEnd = view.IndexOf("return reviewed.Peer;", gate, StringComparison.Ordinal);
        Assert.True(gate >= 0 && gateEnd > gate);
        Assert.Contains("!ReferenceEquals(plan, reviewed.Plan)", view[gate..gateEnd]);
        Assert.Contains("PaRuXServerController.TryReadReviewedCoreIdentity() != reviewed.Peer", view[gate..gateEnd]);
        Assert.Contains("throw new OnboardingDownloadCoreChangedException();", view[gate..gateEnd]);
        Assert.Contains("SendManualGgufAsync<GuidedTextWeightsDownloadReceipt>(", client);
    }

    [Fact]
    public void Fresh_advice_uses_the_same_attested_peer_as_the_subsequent_reviewed_start()
    {
        string view = ReadSource("src", "PaRuX.App", "Views", "OnboardingView.AutoSetup.cs");
        int begin = view.IndexOf("WorkflowQueueIdentity? peer = expectedPublisherFiles is not null", StringComparison.Ordinal);
        int check = view.IndexOf("ReadReviewedOnboardingAdviceAsync(reviewedPeer, token)", begin, StringComparison.Ordinal);
        int start = view.IndexOf("StartReviewedOnboardingPlanAsync(peer, request, ct)", check, StringComparison.Ordinal);
        Assert.True(begin >= 0 && check > begin && start > check);
        Assert.Contains("peer is { } reviewedPeer", view[begin..check]);
        Assert.DoesNotContain("GetAdviceForThisPcAsync(", view[begin..start]);

        string client = ReadSource("src", "PaRuX.App", "Services", "ModelDownloadClient.cs");
        Assert.Contains("SendManualGgufAsync<FirstModelAdvice>(peer, HttpMethod.Get, \"/api/v1/models/recommended/for-this-pc\"", client);
    }

    private static string ReadSource(params string[] pieces)
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (DirectoryInfo? root = new(start); root != null; root = root.Parent)
            {
                string path = Path.Combine(root.FullName, Path.Combine(pieces));
                if (File.Exists(Path.Combine(root.FullName, "PaRuX.sln")) && File.Exists(path))
                    return File.ReadAllText(path);
            }
        }
        throw new FileNotFoundException("Repository source is unavailable.");
    }
}
