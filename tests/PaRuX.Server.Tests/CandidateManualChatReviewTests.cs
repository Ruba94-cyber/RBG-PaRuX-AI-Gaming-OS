using Xunit;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Server.Tests;

public sealed class CandidateManualChatReviewTests
{
    private static readonly DateTime Now = new(2026, 12, 15, 11, 0, 0, DateTimeKind.Utc);
    private const string Name = "example-Q4_K_M.gguf";

    private static ModelDiscoveryCandidate Candidate() => new()
    {
        Key = new string('a', 64), RepoId = "org/example", Revision = new string('b', 40),
        RepoFilePath = "variants/" + Name, PinnedUrl = "https://huggingface.co/org/example/resolve/fixture",
        DeclaredSha256 = new string('c', 64), DeclaredSizeBytes = 1234, DeclaredLicense = "Apache-2.0",
        PublicUngatedVerified = true, LastSeenUtc = Now.AddMinutes(-1)
    };

    private static GeneralChatCandidateReview Review(ModelDiscoveryCandidate candidate, string name = Name) =>
        new(new(candidate.Key, new(name, Path.Combine(Path.GetTempPath(), name),
                candidate.DeclaredSizeBytes!.Value, candidate.LastSeenUtc), candidate.RepoId, candidate.Revision,
                candidate.RepoFilePath, candidate.PinnedUrl, candidate.DeclaredSha256!),
            candidate.LastSeenUtc, candidate.DeclaredLicense, ModelLicenseMetadataStatus.Declared,
            candidate.DeclaredLicense, candidate.LastSeenUtc, false, false, null);

    [Fact]
    public void Exact_public_standard_install_can_be_adopted_manually_without_a_benchmark()
    {
        var candidate = Candidate();
        var review = Review(candidate);
        Assert.Same(review, CandidateManualChatReview.Eligible(candidate, review, Now));
    }

    [Theory]
    [InlineData("fallback")]
    [InlineData("alternate-lane")]
    [InlineData("publisher-now-gated")]
    [InlineData("publisher-declares-embeddings")]
    [InlineData("publisher-changed-revision")]
    [InlineData("publisher-changed-hash")]
    [InlineData("publisher-changed-file")]
    [InlineData("publisher-changed-license")]
    [InlineData("license-review")]
    [InlineData("license-unavailable")]
    [InlineData("license-future")]
    [InlineData("license-conflict")]
    public void Unqualified_or_changed_candidate_cannot_be_offered_for_this_standard_action(string scenario)
    {
        var candidate = Candidate();
        var review = Review(candidate, scenario == "fallback" ? "Qwen3.5-4B-Q4_K_M.gguf" : Name);
        switch (scenario)
        {
            case "alternate-lane": candidate.DeclaredTags.Add("uncensored"); break;
            case "publisher-now-gated": candidate.PublicUngatedVerified = false; break;
            case "publisher-declares-embeddings": candidate.DeclaredPipelineTag = "feature-extraction"; break;
            case "publisher-changed-revision": candidate.Revision = new string('d', 40); break;
            case "publisher-changed-hash": candidate.DeclaredSha256 = new string('d', 64); break;
            case "publisher-changed-file": candidate.RepoFilePath = "other/" + Name; break;
            case "publisher-changed-license": candidate.DeclaredLicense = "custom"; break;
            case "license-review": review = review with { ReviewRequired = true }; break;
            case "license-unavailable": review = review with { LicenseStatus = ModelLicenseMetadataStatus.Unavailable }; break;
            case "license-future": review = review with { LicenseObservedUtc = Now.AddMinutes(1) }; break;
            case "license-conflict": review = review with { StoredLicense = "MIT" }; break;
        }
        Assert.Null(CandidateManualChatReview.Eligible(candidate, review, Now));
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("wrong-file", false)]
    [InlineData("other-selector", false)]
    [InlineData("auto", false)]
    [InlineData("unreadable", false)]
    public void Only_the_exact_authoritative_manual_receipt_can_open_chat(string kind, bool expected)
    {
        var receipt = new ChatRoutingPreferenceDto { Mode = RouteMode.Manual, ManualModelFileName = Name, Selector = "parux-manual:" + Name };
        switch (kind)
        {
            case "wrong-file": receipt.ManualModelFileName = "other.gguf"; break;
            case "other-selector": receipt.Selector = "parux-manual:other.gguf"; break;
            case "auto": receipt.Mode = RouteMode.Auto; break;
            case "unreadable": receipt.Unreadable = true; break;
        }
        Assert.Equal(expected, CandidateManualChatReview.Confirms(Review(Candidate()), receipt));
    }

    [Fact]
    public void Candidate_card_shows_the_exact_target_requires_consent_and_uses_only_existing_manual_transport()
    {
        string view = Read("Views", "ModelHubView.cs");
        Assert.Contains("await UseCandidateInChatAsync(adoptionReview, adoptionPeer, adopt)", view);
        Assert.Contains("GetPinnedShortlistChallenger(key)", view);
        int first = view.IndexOf("private async Task UseCandidateInChatAsync(", StringComparison.Ordinal);
        Assert.True(first >= 0);
        string action = view[first..view.IndexOf("private async Task<DiscoverSpeedTarget[]?> ChooseShortlistAsync(", first, StringComparison.Ordinal)];
        Assert.Contains("_measuredShortlistVisit.Owns(visit, _activeTab == ModelHubTab.Text)", action);
        Assert.Contains("TryReadReviewedCoreIdentity() == peer", action);
        Assert.Contains("GetCandidateManualChatReview(key) == reviewed", action);
        Assert.Contains("reviewed.File.Revision", action);
        Assert.Contains("reviewed.File.LocalFile.FileName", action);
        Assert.Contains("reviewed.DeclaredLicense", action);
        int consent = action.IndexOf("confirm.ShowAsync()", StringComparison.Ordinal);
        int primary = action.IndexOf("decision != ContentDialogResult.Primary", consent, StringComparison.Ordinal);
        int recheck = action.IndexOf("if (!IsCurrent() || !CanUseReviewedComparison())", primary, StringComparison.Ordinal);
        Assert.True(primary > consent);
        int capture = action.IndexOf("ReadReviewedSelectionIntentAsync(", StringComparison.Ordinal);
        Assert.True(capture >= 0 && capture < consent);
        Assert.Contains("reviewed.File.LocalFile, peer, intent", action);
        int post = action.IndexOf("UseReviewedLocalModelWithIntentAsync(", recheck, StringComparison.Ordinal);
        int receipt = action.IndexOf("CandidateManualChatReview.Confirms(reviewed, result)", post, StringComparison.Ordinal);
        int chat = action.IndexOf("ShowChat()", receipt, StringComparison.Ordinal);
        Assert.True(consent >= 0 && consent < recheck && recheck < post && post < receipt && receipt < chat);
        Assert.Contains("ContentDialogResult.Primary", action[consent..recheck]);
        Assert.Contains("reviewed.File.LocalFile, peer", action);
        Assert.Equal(1, action.Split("UseReviewedLocalModelWithIntentAsync(", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("PromoteCandidate", action);
        Assert.DoesNotContain("StartDownload", action);
        Assert.DoesNotContain("StartCandidateEvaluation", action);
    }

    [Fact]
    public void Candidate_confirmation_is_bound_to_the_attested_intent_route_without_legacy_fallback()
    {
        const string endpoint = "/api/v1/chat/model-routing/reviewed-intent";
        string client = Read("Services", "ModelRoutingClient.cs");
        int begin = client.IndexOf("private const string ReviewedSelectionIntentRoute", StringComparison.Ordinal);
        string transport = client[begin..client.IndexOf("public Task<AutoRoutingTuningDto>", begin, StringComparison.Ordinal)];
        Assert.Contains(endpoint, transport);
        Assert.Contains("TryReadReviewedCoreIdentity() != peer", transport);
        Assert.Contains("receipt.Intent[..32] != intent[..32]", transport);
        Assert.Contains("current == receipt.Intent", transport);
        Assert.Contains("ReadSelectionIntentReplyAsync<ReviewedChatSelectionIntent>", transport);
        Assert.Contains("ReadSelectionIntentReplyAsync<ReviewedChatSelectionReceipt>", transport);
        Assert.Equal(2, transport.Split("readResponse:", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("UseReviewedLocalModelAsync(", transport);
        Assert.DoesNotContain("EnsureRunningAsync", transport);
        Assert.DoesNotContain("SetChatPreferenceAsync", transport);
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("GET", endpoint));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("POST", endpoint));
        Assert.False(WebSessionEndpointPolicy.IsAllowed("GET", new Microsoft.AspNetCore.Http.PathString(endpoint)));
        Assert.False(WebSessionEndpointPolicy.IsAllowed("POST", new Microsoft.AspNetCore.Http.PathString(endpoint)));
        string view = Read("Views", "ModelHubView.cs");
        int action = view.IndexOf("private async Task UseCandidateInChatAsync", StringComparison.Ordinal);
        string dialog = view[action..view.IndexOf("private static bool TryCopyCandidatePublisherChecksum", action, StringComparison.Ordinal)];
        Assert.Contains("trigger.Unloaded += cancel", dialog);
        Assert.Contains("trigger.Unloaded -= cancel", dialog);
        Assert.Contains("peer, intent, lifetime.Token", dialog);
        Assert.DoesNotContain("UseReviewedLocalModelAsync(", dialog);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("missing-current-review", false)]
    [InlineData("new-file", false)]
    [InlineData("new-revision", false)]
    [InlineData("new-license", false)]
    [InlineData("invalid-digest", false)]
    [InlineData("invalid-size", false)]
    public void Only_the_current_exact_review_exposes_the_canonical_public_checksum(string scenario, bool expected)
    {
        var review = Review(Candidate());
        if (scenario == "invalid-digest") review = review with { File = review.File with { Sha256 = new string('C', 64) } };
        if (scenario == "invalid-size") review = review with { File = review.File with { LocalFile = review.File.LocalFile with { SizeBytes = 0 } } };
        GeneralChatCandidateReview? current = scenario switch
        {
            "missing-current-review" => null,
            "new-file" => review with { File = review.File with { LocalFile = review.File.LocalFile with { FileName = "different.gguf" } } },
            "new-revision" => review with { File = review.File with { Revision = new string('d', 40) } },
            "new-license" => review with { DeclaredLicense = "MIT" },
            _ => review with { }
        };
        Assert.Equal(expected ? new string('c', 64) : null, CandidateManualChatReview.RecordedPublisherChecksum(review, current));
    }

    [Fact]
    public void Copy_publisher_checksum_is_separate_from_the_existing_manual_assignment()
    {
        string view = Read("Views", "ModelHubView.cs");
        int start = view.IndexOf("private async Task UseCandidateInChatAsync(", StringComparison.Ordinal);
        int secondary = view.IndexOf("if (decision == ContentDialogResult.Secondary)", start, StringComparison.Ordinal);
        int primary = secondary < 0 ? -1 : view.IndexOf("if (decision != ContentDialogResult.Primary) return;", secondary, StringComparison.Ordinal);
        Assert.True(secondary > start && primary > secondary);
        string copy = view[secondary..primary];
        Assert.Contains("!IsCurrent()", copy);
        Assert.Contains("RecordedPublisherChecksum(reviewed, GetCandidateManualChatReview(key)) != displayedChecksum", copy);
        Assert.Contains("TryCopyCandidatePublisherChecksum(displayedChecksum)", copy);
        Assert.DoesNotContain("UseReviewedLocalModelAsync", copy);
        Assert.DoesNotContain("SettingsStore", copy);
        Assert.DoesNotContain("ShowChat()", copy);
        Assert.Contains("not a new file check", view[start..secondary]);
        Assert.Contains("ReferenceEquals(trigger.XamlRoot, dialogRoot)", view[start..secondary]);
        int clip = view.IndexOf("private static bool TryCopyCandidatePublisherChecksum", primary, StringComparison.Ordinal);
        int end = view.IndexOf("private async Task<DiscoverSpeedTarget[]?> ChooseShortlistAsync", clip, StringComparison.Ordinal);
        string payload = view[clip..end];
        Assert.Contains("data.SetText(checksum)", payload);
        Assert.Contains("IsAllowedInHistory = false, IsRoamable = false", payload);
    }

    private static string Read(string area, string file)
    {
        string relative = Path.Combine("src", "PaRuX.App", area, file);
        for (DirectoryInfo? root = new(AppContext.BaseDirectory); root is not null; root = root.Parent)
        {
            string path = Path.Combine(root.FullName, relative);
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        throw new FileNotFoundException(relative);
    }
}
