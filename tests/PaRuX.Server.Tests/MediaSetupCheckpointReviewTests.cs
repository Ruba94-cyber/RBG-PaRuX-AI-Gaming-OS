using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaSetupCheckpointReviewTests
{
    private const string Filename = "fixture.safetensors";
    private const string License = "Apache-2.0";
    private static readonly DateTime Now = new(2026, 12, 10, 16, 0, 0, DateTimeKind.Utc);
    private static readonly string Offer = new('a', 64);
    private static readonly string BytesDigest = new('b', 64);
    private static readonly string Revision = new('c', 40);
    private const long Bytes = 1_234_567;

    [Theory]
    [InlineData("image", "image-checkpoint")]
    [InlineData("edit", "edit-checkpoint")]
    [InlineData("video", "video-checkpoint")]
    [InlineData("music", "music-model")]
    [InlineData("cutout", "cutout-model")]
    public void Each_download_lane_reviews_its_own_pending_offer(string type, string step)
    {
        var status = Pending(type, step);
        Assert.Equal(MediaSetupPresenter.CheckpointReviewState.Confirmed, Read(type, status, out var reviewed));
        Assert.NotNull(reviewed);
        Assert.Equal(Offer, reviewed.Offer);
        Assert.Contains($"checkpoint: {Filename}", MediaSetupPresenter.CheckpointReviewNote(reviewed, false));
        string it = MediaSetupPresenter.CheckpointReviewNote(reviewed, true);
        Assert.Contains("Dimensione esatta: 1.234.567 byte", it);
        Assert.Contains("SHA-256: " + BytesDigest, it);
        Assert.Contains("Revisione immutabile: " + Revision, it);
        Assert.Contains("Licenza dichiarata dal fornitore: " + License, it);
        Assert.Equal($"/api/v1/media/setup/start?discover=true&type={type}&checkpointOffer={Offer}",
            MediaSetupPresenter.GuidedActionPath(type, reviewed.Offer, verifyOnly: false));
    }

    [Fact]
    public void Guided_music_displays_and_rechecks_the_optional_exact_publisher_file_path()
    {
        var status = Pending("music", "music-model");
        status.DiscoveryLastSuccessUtc = DateTime.UtcNow;
        var proof = status.CheckpointReview! with { PublisherFilePath = "new-folder/" + Filename };
        status.CheckpointReview = proof;
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        string json = System.Text.Json.JsonSerializer.Serialize(status, options);
        var returned = System.Text.Json.JsonSerializer.Deserialize<MediaSetupStatus>(json, options)!;
        Assert.Equal(proof, returned.CheckpointReview);
        Assert.Contains("Publisher file: " + proof.PublisherFilePath, MediaSetupPresenter.CheckpointReviewNote(proof, false));
        Assert.Contains("File del fornitore: " + proof.PublisherFilePath, MediaSetupPresenter.CheckpointReviewNote(proof, true));
        var approval = Assert.IsType<MediaSetupPresenter.CheckpointApproval>(
            MediaSetupPresenter.CheckpointApproval.Capture("music", returned));
        returned.CheckpointReview = proof with { PublisherFilePath = "other-folder/" + Filename };
        Assert.False(approval.Matches("music", returned));
        returned.CheckpointReview = proof with { PublisherFilePath = "../" + Filename };
        Assert.Equal(MediaSetupPresenter.CheckpointReviewState.Unconfirmed,
            MediaSetupPresenter.ReadCheckpointReview("music", returned, out _));
        returned.CheckpointReview = proof with { PublisherFilePath = null };
        Assert.DoesNotContain("publisherFilePath", System.Text.Json.JsonSerializer.Serialize(returned, options));
        Assert.DoesNotContain("Publisher file:", MediaSetupPresenter.CheckpointReviewNote(returned.CheckpointReview, false));
        Assert.NotNull(MediaSetupPresenter.CheckpointApproval.Capture("music", returned));

        const string dialogPath = "src/PaRuX.App/Views/MediaSetupCard.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, dialogPath))) root = root.Parent;
        Assert.NotNull(root);
        string dialog = File.ReadAllText(Path.Combine(root.FullName, dialogPath));
        Assert.Contains("CheckpointReviewNote(offer.Review, UiText.IsItalian)", dialog);
    }

    [Theory]
    [InlineData("image")]
    [InlineData("edit")]
    [InlineData("video")]
    public void Guided_visual_checkpoint_shows_and_rechecks_the_exact_publisher_relative_path(string type)
    {
        var status = Pending(type, type + "-checkpoint");
        status.DiscoveryLastSuccessUtc = DateTime.UtcNow;
        var proof = status.CheckpointReview! with { VisualPublisherFilePath = "Edition 2/subfolder/" + Filename };
        status.CheckpointReview = proof;
        var approval = Assert.IsType<MediaSetupPresenter.CheckpointApproval>(
            MediaSetupPresenter.CheckpointApproval.Capture(type, status));
        Assert.Contains("Publisher file: " + proof.VisualPublisherFilePath, MediaSetupPresenter.CheckpointReviewNote(proof, false));
        Assert.Contains("File del fornitore: " + proof.VisualPublisherFilePath, MediaSetupPresenter.CheckpointReviewNote(proof, true));

        status.CheckpointReview = proof with { VisualPublisherFilePath = "other/" + Filename };
        Assert.False(approval.Matches(type, status));
        status.CheckpointReview = proof with { VisualPublisherFilePath = Filename };
        Assert.Equal(MediaSetupPresenter.CheckpointReviewState.Confirmed,
            MediaSetupPresenter.ReadCheckpointReview(type, status, out _));

        foreach (string invalid in new[] { "../" + Filename, "folder//" + Filename, "folder\\" + Filename,
            "folder/another.safetensors", "folder%2fother/" + Filename, "dir\u202e/" + Filename, "folder./" + Filename })
        {
            status.CheckpointReview = proof with { VisualPublisherFilePath = invalid };
            Assert.Equal(MediaSetupPresenter.CheckpointReviewState.Unconfirmed,
                MediaSetupPresenter.ReadCheckpointReview(type, status, out _));
            Assert.DoesNotContain("Publisher file:", MediaSetupPresenter.CheckpointReviewNote(status.CheckpointReview, false));
        }

        status.CheckpointReview = proof with { PublisherFilePath = "older/" + Filename };
        Assert.Equal(MediaSetupPresenter.CheckpointReviewState.Unconfirmed,
            MediaSetupPresenter.ReadCheckpointReview(type, status, out _));

        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        string json = System.Text.Json.JsonSerializer.Serialize(proof, options);
        Assert.Contains("\"visualPublisherFilePath\"", json);
        Assert.DoesNotContain("\"publisherFilePath\"", json); // Existing music field stays absent on visual offers.
        Assert.Equal(proof, System.Text.Json.JsonSerializer.Deserialize<MediaSetupCheckpointReview>(json, options));

        status.CheckpointReview = proof with { VisualPublisherFilePath = null };
        Assert.False(approval.Matches(type, status));
        Assert.NotNull(MediaSetupPresenter.CheckpointApproval.Capture(type, status)); // Legacy response; no path invented.
    }

    [Fact]
    public void Guided_visual_proof_reads_the_existing_discovery_pin_not_a_download_url()
    {
        const string relative = "src/PaRuX.Server/MediaSetupService.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = source.IndexOf("status.CheckpointReview = new(", StringComparison.Ordinal);
        int end = source.IndexOf("// A settled block", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string proof = source[start..end];
        Assert.Contains("PublisherFilePath = type == \"music\" && checkpoint.IsDiscovered", proof);
        Assert.Contains("VisualPublisherFilePath = checkpoint.IsDiscovered && type is (\"image\" or \"edit\" or \"video\")", proof);
        Assert.Contains("? checkpoint.DiscoveryPin?.PublisherPath : null", proof);
        Assert.DoesNotContain("DownloadUrl", proof);
    }

    [Fact]
    public void Older_or_partial_offer_cannot_send_a_download_action()
    {
        var status = Pending();
        status.CheckpointReview = null;
        Assert.Equal(MediaSetupPresenter.CheckpointReviewState.Unconfirmed, Read("image", status, out var review));
        Assert.Null(review);
        status.CheckpointOffer = null;
        Assert.Equal(MediaSetupPresenter.CheckpointReviewState.Unconfirmed, Read("image", status, out _));
        status.Steps.Clear();
        Assert.Equal(MediaSetupPresenter.CheckpointReviewState.Unconfirmed, Read("image", status, out _));
    }

    [Theory]
    [InlineData("swapped-token")]
    [InlineData("other-type")]
    [InlineData("other-file")]
    [InlineData("other-source")]
    [InlineData("size")]
    [InlineData("hash")]
    [InlineData("licence")]
    [InlineData("repo")]
    [InlineData("revision")]
    [InlineData("duplicate-step")]
    public void Conflicting_or_missing_fields_are_not_reviewable(string change)
    {
        var status = Pending();
        var review = status.CheckpointReview!;
        switch (change)
        {
            case "swapped-token": status.CheckpointOffer = new string('d', 64); break;
            case "other-type": status.CheckpointReview = review with { Type = "video" }; break;
            case "other-file": status.CheckpointOfferName = "same-but-not-exact.safetensors"; break;
            case "other-source": status.CheckpointOfferSource = "seed"; break;
            case "size": status.Steps[0].SizeBytes++; break;
            case "hash": status.CheckpointReview = review with { Sha256 = "" }; break;
            case "licence": status.Steps[0].License = "MIT"; break;
            case "repo": status.CheckpointReview = review with { Repository = "../private" }; break;
            case "revision": status.CheckpointReview = review with { Revision = "main" }; break;
            case "duplicate-step": status.Steps.Add(status.Steps[0]); break;
        }
        Assert.Equal(MediaSetupPresenter.CheckpointReviewState.Unconfirmed, Read("image", status, out var projection));
        Assert.Null(projection);
    }

    [Fact]
    public void Online_offer_requires_current_utc_discovery_observation_even_with_exact_metadata()
    {
        var status = Pending();
        foreach (DateTime? timestamp in new[] { (DateTime?)null, DateTime.SpecifyKind(Now, DateTimeKind.Unspecified),
            Now.AddSeconds(1), Now.AddHours(-24).AddSeconds(-1) })
        {
            status.DiscoveryLastSuccessUtc = timestamp;
            Assert.Equal(MediaSetupPresenter.CheckpointReviewState.Unconfirmed, Read("image", status, out _));
        }
        status.DiscoveryLastSuccessUtc = Now.AddHours(-24);
        Assert.Equal(MediaSetupPresenter.CheckpointReviewState.Confirmed, Read("image", status, out _));
    }

    [Fact]
    public void Runtime_only_local_verify_and_cancel_are_independent()
    {
        var runtime = new MediaSetupStatus
        {
            Steps = [new() { Id = "image-checkpoint", State = "done" }, new() { Id = "comfy-engine", State = "pending" }]
        };
        Assert.Equal(MediaSetupPresenter.CheckpointReviewState.NotNeeded, Read("image", runtime, out _));
        foreach (var status in new MediaSetupStatus[] { new() { InventoryReady = true }, new() { State = "running" },
            new() { State = "queued" }, new() { State = "waiting" }, new() { State = "blocked" } })
            Assert.Equal(MediaSetupPresenter.CheckpointReviewState.NotNeeded, Read("image", status, out _));
        Assert.Equal(MediaSetupPresenter.CheckpointReviewState.NotNeeded, Read("3d", new(), out _));
        Assert.Equal(MediaSetupPresenter.CheckpointReviewState.NotNeeded, Read("speech", new(), out _));
    }

    [Fact]
    public void Guided_action_wait_belongs_to_the_card_and_never_restores_a_stale_offer_after_an_uncertain_response()
    {
        const string relative = "src/PaRuX.App/Views/MediaSetupCard.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int action = view.IndexOf("private async Task ButtonClickedAsync", StringComparison.Ordinal);
        Assert.True(action >= 0);
        string handler = view[action..];
        Assert.Contains("CreateLinkedTokenSource(lifetime.Token, approvalToken)", handler);
        Assert.Contains("ReferenceEquals(_setupChange, request)", handler);
        Assert.Contains("ReferenceEquals(lifetime, _pollCts)", handler);
        Assert.DoesNotContain("Apply(next ?? shown)", handler);
        Assert.Contains("_status = null;", handler);
        Assert.Contains("request.Token", handler);
    }

    private static MediaSetupStatus Pending(string type = "image", string id = "image-checkpoint") => new()
    {
        CheckpointOffer = Offer, CheckpointOfferName = Filename, CheckpointOfferSource = "discovered",
        CheckpointReview = new(Offer, type, Filename, "publisher/model", Revision, Bytes, BytesDigest, License, "discovered"),
        DiscoveryLastSuccessUtc = Now.AddHours(-2),
        Steps = [new() { Id = id, State = "pending", SizeBytes = Bytes, License = License }]
    };

    private static MediaSetupPresenter.CheckpointReviewState Read(string type, MediaSetupStatus status,
        out MediaSetupCheckpointReview? review) => MediaSetupPresenter.ReadCheckpointReview(type, status, out review, Now);
}
