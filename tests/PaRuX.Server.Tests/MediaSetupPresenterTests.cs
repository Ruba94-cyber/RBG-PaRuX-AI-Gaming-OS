using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>What the Create "Set up image generation" card shows for each server state. Pure.</summary>
public sealed class MediaSetupPresenterTests
{
    private static MediaSetupStatus Status(string state, bool ready = false, string message = "", string? error = null,
        long done = 0, long total = 0, params (string Id, string Title, string State, long Size, string License)[] steps) => new()
    {
        State = state, Ready = ready, Message = message, Error = error, BytesDownloaded = done, TotalBytes = total,
        Steps = steps.Select(s => new MediaSetupStepDto { Id = s.Id, Title = s.Title, State = s.State, SizeBytes = s.Size, License = s.License }).ToList()
    };

    [Theory]
    [InlineData(false, "unavailable")]
    [InlineData(true, "non disponibile")]
    public void Unavailable_image_setup_never_shows_stale_ready_and_remains_replaceable(bool italian, string marker)
    {
        string unavailable = CreateSetupStatusLine.ForMode("Image", true, italian, statusUnavailable: true);
        Assert.Contains(marker, unavailable);
        Assert.True(CreateSetupStatusLine.MayReplace(unavailable));
        Assert.False(CreateSetupStatusLine.MayReplace("An image job failed."));
        Assert.Empty(CreateSetupStatusLine.ForMode("Video", true, italian, statusUnavailable: true));
        Assert.Equal(CreateSetupStatusLine.For(true, italian), CreateSetupStatusLine.ForMode("Image", true, italian));
    }

    [Theory]
    [InlineData("image", "idle", false, true)]
    [InlineData("edit", "blocked", false, true)]
    [InlineData("video", "failed", false, true)]
    [InlineData("music", "idle", false, true)]
    [InlineData("cutout", "blocked", false, true)]
    [InlineData("cutout", "completed", true, false)]
    [InlineData("speech", "idle", false, false)]
    [InlineData("image", "running", false, false)]
    [InlineData("image", "queued", false, false)]
    [InlineData("image", "completed", true, false)]
    public void Catalogue_refresh_is_independent_of_setup_but_unavailable_during_an_active_plan(
        string type, string state, bool ready, bool expected) =>
        Assert.Equal(expected, MediaSetupPresenter.CanRefreshCatalogue(type, Status(state, ready)));

    [Theory]
    [InlineData("3d", "blocked", true, false, false, true)]
    [InlineData("3d", "idle", true, false, false, true)]
    [InlineData("3d", "failed", true, false, false, true)]
    [InlineData("3d", "cancelled", true, false, false, true)]
    [InlineData("3d", "blocked", false, false, false, false)]
    [InlineData("3d", "idle", false, false, false, false)]
    [InlineData("3d", "idle", true, false, true, false)]
    [InlineData("3d", "idle", true, true, false, false)]
    [InlineData("3d", "running", true, false, false, false)]
    [InlineData("3d", "queued", true, false, false, false)]
    [InlineData("3d", "waiting", true, false, false, false)]
    [InlineData("3d", "completed", true, false, false, false)]
    [InlineData("image", "idle", true, false, false, false)]
    [InlineData("speech", "idle", true, false, false, false)]
    public void Local_depth_pack_location_requires_the_explicit_missing_inventory_capability(
        string type, string state, bool available, bool ready, bool inventory, bool expected)
    {
        MediaSetupStatus status = Status(state, ready);
        status.LocalDepthPackImportAvailable = available;
        status.InventoryReady = inventory;
        Assert.Equal(expected, MediaSetupPresenter.CanLocateLocalDepthPack(type, status));
    }

    [Theory]
    [InlineData(false, "without downloading", "changing the originals", "Verify files", "not started", "not confirmed", "status is unavailable")]
    [InlineData(true, "senza scaricare", "modificare gli originali", "Verifica file", "non è stato avviato", "non confermata", "non è disponibile")]
    public void Local_depth_location_discloses_exact_files_and_separates_copying_from_setup_verification(
        bool italian, string localOnly, string unchanged, string verify, string noStart, string notConfirmed, string unavailable)
    {
        string instructions = MediaSetupPresenter.LocalDepthPackInstructions(italian);
        Assert.Contains("config.json,", instructions);
        Assert.Contains("preprocessor_config.json", instructions);
        Assert.Contains("model.safetensors", instructions);
        Assert.Contains(localOnly, instructions);
        Assert.Contains(unchanged, instructions);
        string success = MediaSetupPresenter.LocalDepthPackImportFeedback(copied: true, statusAvailable: true, italian: italian);
        Assert.Contains(verify, success);
        Assert.Contains(noStart, success);
        Assert.Contains(notConfirmed, MediaSetupPresenter.LocalDepthPackImportFeedback(copied: false, statusAvailable: false, italian: italian));
        Assert.Contains(unavailable, MediaSetupPresenter.LocalDepthPackImportFeedback(copied: true, statusAvailable: false, italian: italian));
    }

    [Theory]
    [InlineData("ok", "Catalogue refreshed")]
    [InlineData("cooldown", "recent check")]
    [InlineData("offline_cached", "last known catalogue was kept")]
    [InlineData("failed_cached", "did not refresh")]
    [InlineData("skipped_gaming", "Gaming mode")]
    [InlineData("cancelled_internet_off", "Internet is disabled")]
    [InlineData("busy", "in progress")]
    [InlineData("other", "not confirmed")]
    public void Catalogue_refresh_feedback_does_not_invent_a_success(string outcome, string expected) =>
        Assert.Contains(expected, MediaSetupPresenter.DiscoveryRefreshFeedback(outcome));

    [Fact]
    public void Music_without_a_runtime_exposes_a_separate_offline_file_action_and_receipt()
    {
        var music = new MediaSetupStatus { LocalMusicCheckpointVerificationAvailable = true };
        Assert.True(MediaSetupPresenter.CanVerifyMusicCheckpointBeforeRuntime("music", music));
        Assert.False(MediaSetupPresenter.CanVerifyMusicCheckpointBeforeRuntime("image", music));
        Assert.False(MediaSetupPresenter.CanVerifyMusicCheckpointBeforeRuntime("music", new MediaSetupStatus()));
        Assert.Equal("/api/v1/media/setup/verify?type=music",
            MediaSetupPresenter.GuidedActionPath("music", "unused-offer", verifyOnly: true));
        Assert.Null(MediaSetupPresenter.LocalMusicCheckpointNote("music", music));

        music.LocalMusicCheckpointVerifiedUtc = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        Assert.False(MediaSetupPresenter.CanVerifyMusicCheckpointBeforeRuntime("music", music));
        Assert.Contains("The engine is not ready yet.", MediaSetupPresenter.LocalMusicCheckpointNote("music", music));
        Assert.Contains("Il motore non è ancora pronto.", MediaSetupPresenter.LocalMusicCheckpointNote("music", music, italian: true));
        music.InventoryReady = true;
        Assert.False(MediaSetupPresenter.CanVerifyMusicCheckpointBeforeRuntime("music", music));
        Assert.Null(MediaSetupPresenter.LocalMusicCheckpointNote("music", music));
    }

    [Fact]
    public void Historical_discovery_is_labelled_non_downloadable_and_an_empty_cache_is_not_invented()
    {
        var status = Status("idle");
        Assert.Equal("No successful online discovery is saved.", MediaSetupPresenter.DiscoveryCatalogueNote(status));
        status.DiscoveryLastSuccessUtc = new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);
        status.HistoricalCheckpointName = "old-model.safetensors";
        Assert.Contains("old-model.safetensors", MediaSetupPresenter.DiscoveryCatalogueNote(status));
        Assert.Contains("Historical result, not available to download", MediaSetupPresenter.DiscoveryCatalogueNote(status));
        Assert.Contains("non scaricabile", MediaSetupPresenter.DiscoveryCatalogueNote(status, italian: true));
        Assert.DoesNotContain(", observed ", MediaSetupPresenter.DiscoveryCatalogueNote(status));
        status.HistoricalCheckpointObservedUtc = status.DiscoveryLastSuccessUtc.Value.AddDays(-1);
        string bothDates = MediaSetupPresenter.DiscoveryCatalogueNote(status);
        Assert.Contains("Last successful discovery: " + status.DiscoveryLastSuccessUtc.Value.ToLocalTime().ToString("g"), bothDates);
        Assert.Contains(", observed " + status.HistoricalCheckpointObservedUtc.Value.ToLocalTime().ToString("g"), bothDates);
    }

    [Fact]
    public void Ready_hides_the_card()
    {
        Assert.False(MediaSetupPresenter.Present(Status("completed", ready: true)).Visible);
    }

    [Theory]
    [InlineData("idle", false, "Verify files")]
    [InlineData("failed", true, "Verifica file")]
    public void Complete_inventory_keeps_a_download_free_verify_button(string state, bool italian, string action)
    {
        MediaSetupStatus status = Status(state, message: "Synthetic previous outcome");
        status.InventoryReady = true;
        MediaSetupCardModel card = MediaSetupPresenter.Present(status, italian: italian);
        Assert.True(card.Visible);
        Assert.True(card.ButtonEnabled);
        Assert.Equal(action, card.ButtonLabel);
        Assert.Contains(italian ? "senza scaricare" : "without downloading", card.Detail);
        if (state == "failed") Assert.Contains("Synthetic previous outcome", card.Detail);
    }

    [Fact]
    public void Verification_uses_a_distinct_route_that_cannot_turn_into_legacy_setup()
    {
        Assert.Equal("/api/v1/media/setup/verify?type=image",
            MediaSetupPresenter.GuidedActionPath("image", "ignored-download-offer", verifyOnly: true));
        Assert.Equal("/api/v1/media/setup/start?discover=true&type=image&checkpointOffer=reviewed",
            MediaSetupPresenter.GuidedActionPath("image", "reviewed", verifyOnly: false));
    }

    [Fact]
    public void Idle_lists_what_is_needed_with_sizes_and_offers_the_setup_button()
    {
        MediaSetupCardModel card = MediaSetupPresenter.Present(Status("idle", steps: new[]
        {
            ("comfyui", "Image engine (ComfyUI)", "pending", 2_018_444_114L, "GPL-3.0"),
            ("assistant-model", "Prompt assistant model", "done", 0L, "Apache-2.0"),
            ("image-checkpoint", "Image model", "pending", 12_309_866_400L, "Apache-2.0")
        }));

        Assert.True(card.Visible);
        Assert.Equal("Set up image generation", card.ButtonLabel);
        Assert.True(card.ButtonEnabled);
        Assert.Contains("Image engine (ComfyUI)", card.Detail);
        Assert.Contains("Image model", card.Detail);
        Assert.DoesNotContain("Prompt assistant model", card.Detail);
        Assert.Contains("13.3 GB", card.Detail); // total of pending downloads, 1024-based
        Assert.Contains("Licences: GPL-3.0 (Image engine (ComfyUI)), Apache-2.0 (Image model)", card.Detail);
    }

    [Fact]
    public void Running_shows_progress_and_a_cancel_button()
    {
        MediaSetupCardModel card = MediaSetupPresenter.Present(Status("running", message: "Downloading Image model.", done: 500, total: 1000));

        Assert.True(card.ShowProgress);
        Assert.Equal(0.5, card.Progress, 3);
        Assert.Equal("Cancel setup", card.ButtonLabel);
        Assert.Contains("Downloading Image model.", card.Detail);
    }

    [Fact]
    public void Running_without_a_known_total_shows_indeterminate_progress()
    {
        MediaSetupCardModel card = MediaSetupPresenter.Present(Status("running", message: "Installing ComfyUI (extracting)."));

        Assert.True(card.ShowProgress);
        Assert.True(card.Indeterminate);
    }

    [Fact]
    public void Failure_names_the_reason_and_offers_retry()
    {
        MediaSetupCardModel card = MediaSetupPresenter.Present(Status("failed", message: "Image model could not be downloaded", error: "HTTP 503 from huggingface.co"));

        Assert.Equal("Try again", card.ButtonLabel);
        Assert.Contains("HTTP 503 from huggingface.co", card.Detail);
        Assert.Contains("stopped", card.Headline, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Cancelled_offers_resume_and_blocked_has_no_button_action()
    {
        Assert.Equal("Resume setup", MediaSetupPresenter.Present(Status("cancelled", message: "cancelled")).ButtonLabel);

        MediaSetupCardModel blocked = MediaSetupPresenter.Present(Status("blocked", message: "No supported image model fits this PC."));
        Assert.False(blocked.ButtonEnabled);
        Assert.Contains("No supported image model fits this PC.", blocked.Detail);
    }
    [Fact]
    public void Reopened_setup_poll_does_not_wait_for_retired_refresh_or_picker()
    {
        const string relative = "src/PaRuX.App/Views/MediaSetupCard.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string stop = view.Split("public void StopPolling()", StringSplitOptions.None)[1]
            .Split("private async Task PollAsync(", StringSplitOptions.None)[0];
        int detach = stop.IndexOf("_pollCts = _discoveryCts = _locateDepthPackCts = null;", StringComparison.Ordinal);
        int cancel = stop.IndexOf("poll?.Cancel();", StringComparison.Ordinal);
        Assert.True(detach >= 0 && cancel > detach);
        Assert.Contains("_progress.Visibility = Visibility.Collapsed;", stop);
        string refresh = view.Split("private async Task RefreshCatalogueAsync()", StringSplitOptions.None)[1]
            .Split("private async Task LocateDepthPackAsync()", StringSplitOptions.None)[0];
        Assert.Contains("CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token)", refresh);
        Assert.Contains("ReferenceEquals(_discoveryCts, cts) && ReferenceEquals(_pollCts, lifetime)", refresh);
        int refreshed = refresh.IndexOf("RefreshDiscoveryAsync(cts.Token)", StringComparison.Ordinal);
        int owned = refresh.IndexOf("if (!OwnsRefresh()) return;", refreshed, StringComparison.Ordinal);
        int status = refresh.IndexOf("GetGuidedAsync(_type, cts.Token)", refreshed, StringComparison.Ordinal);
        Assert.True(refreshed >= 0 && owned > refreshed && status > owned);
        Assert.Contains("if (OwnsRefresh())", refresh);
        string locate = view.Split("private async Task LocateDepthPackAsync()", StringSplitOptions.None)[1]
            .Split("private async Task ConfirmExactCheckpointAsync(", StringSplitOptions.None)[0]
            .Replace("\r\n", "\n");
        Assert.Contains("IsSameView() => ReferenceEquals(_locateDepthPackCts, cts)", locate);
        Assert.Contains("if (IsSameView())\n                {\n                    _locateDepthPackCts = null;", locate);
    }

}
