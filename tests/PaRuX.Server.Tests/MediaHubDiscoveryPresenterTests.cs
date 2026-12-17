using PaRuX.Contracts;
using PaRuX.Services;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Model Hub presenter pieces for discovered (Hugging Face) media models.</summary>
public sealed class MediaHubDiscoveryPresenterTests
{
    private static MediaCatalogueEntryDto E(string id, string lane, bool best, bool discovered = true) => new()
    {
        VariantId = id, Title = id, CapabilityId = "image.generate", Lane = lane, Discovered = discovered, IsBestProposed = best,
        Support = "supported", FitClass = "fits", SizeBasis = "exact_listing", SizeBytes = 8L << 30, License = "apache-2.0",
        Downloads = 12345, Likes = 7, Downloadable = true, DownloadUrl = "https://huggingface.co/a/b/resolve/" + new string('a', 40) + "/x.safetensors",
        Repository = "a/b", FileName = id + ".safetensors", LaneEvidence = lane == "uncensored" ? "repository tag \"uncensored\"" : string.Empty
    };

    private static MediaCatalogueResponse Resp(string status, params MediaCatalogueEntryDto[] entries)
    {
        var cap = new MediaCatalogueCapabilityDto { CapabilityId = "image.generate", Label = "Image generation" };
        cap.Entries.AddRange(entries);
        return new MediaCatalogueResponse { DiscoveryStatus = status, Capabilities = { cap } };
    }

    [Fact]
    public void Discovered_cards_are_listed_apart_best_first_with_badge_and_label_per_lane()
    {
        var m = MediaHubPresenter.Build(Resp("ok", E("curated", "standard", false, discovered: false), E("d1", "standard", false), E("d2", "standard", true), E("u1", "uncensored", true)), "standard").Single();
        Assert.Equal(new[] { "d2", "d1" }, m.DiscoveredCards.Select(c => c.VariantId));
        Assert.Equal("Best for this PC", m.DiscoveredCards[0].Badge);
        Assert.Equal(string.Empty, m.DiscoveredCards[1].Badge);
        Assert.Contains("discovered, not curated", m.DiscoveredCards[0].Subtitle);
        Assert.Contains("12,345 downloads", m.DiscoveredCards[0].Subtitle);
        Assert.Equal(MediaHubAction.Download, m.DiscoveredCards[0].Action);
        Assert.NotNull(MediaHubPresenter.ToDownload(m.DiscoveredCards[0].Entry)); // same consent + pinned download lane
        Assert.DoesNotContain(m.Alternatives, c => c.Entry.Discovered);

        var u = MediaHubPresenter.Build(Resp("ok", E("u1", "uncensored", true)), "uncensored").Single();
        Assert.Contains("lane evidence", u.DiscoveredCards[0].Subtitle);
    }

    [Fact]
    public void Empty_messages_and_status_lines_are_honest()
    {
        var never = MediaHubPresenter.Build(Resp("never_refreshed"), "standard").Single();
        Assert.Contains("Refresh from Hugging Face", never.DiscoveredMessage);
        var after = MediaHubPresenter.Build(Resp("ok"), "uncensored").Single();
        Assert.Contains("saved discovery results", after.DiscoveredMessage);
        Assert.Contains("never downloads", MediaHubPresenter.DiscoveryStatusLine(new MediaCatalogueResponse()));
        Assert.StartsWith("Offline", MediaHubPresenter.DiscoveryStatusLine(new MediaCatalogueResponse { DiscoveryStatus = "offline_cached" }));
        Assert.Contains("No new catalogue was verified", MediaHubPresenter.RefreshResultLine(new MediaDiscoveryRefreshResultDto { Outcome = "offline_cached" }));
        Assert.Contains("3 model(s)", MediaHubPresenter.RefreshResultLine(new MediaDiscoveryRefreshResultDto { Outcome = "ok", CandidateCount = 3 }));
    }
    [Theory]
    [InlineData("cooldown", "No new check", "Nessuna nuova verifica")]
    [InlineData("offline_cached", "No new catalogue was verified", "Nessun nuovo catalogo verificato")]
    [InlineData("failed_cached", "No new catalogue was verified", "Nessun nuovo catalogo verificato")]
    [InlineData("partial", "was incomplete", "Ricerca incompleta")]
    [InlineData("unknown", "did not complete", "Ricerca non completata")]
    public void Refresh_receipts_do_not_turn_failed_or_skipped_attempts_into_current_catalogues(
        string outcome, string english, string italian)
    {
        var receipt = new MediaDiscoveryRefreshResultDto { Outcome = outcome, Message = "unverified report" };
        string copy = MediaHubPresenter.RefreshResultLine(receipt);
        Assert.Contains(english, copy);
        Assert.Contains(italian, MediaHubPresenter.RefreshResultLine(receipt, italian: true));
        Assert.DoesNotContain("current", copy);
        Assert.DoesNotContain("is kept", copy);
        Assert.DoesNotContain(receipt.Message, copy);
    }

    [Fact]
    public void Media_refresh_receipt_remains_separate_from_displayed_catalogue_and_global_reload_status()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.MediaCatalogue.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("ModelHub_MediaDiscoveryStatus", view);
        Assert.Contains("ModelHub_MediaDiscoveryReceipt", view);
        Assert.Contains("discoveryRow.Children.Add(refreshLine);", view);
        Assert.Contains("discoveryRow.Children.Add(receiptLine);", view);
        int start = view.IndexOf("private async Task RefreshMediaDiscoveryAsync", StringComparison.Ordinal);
        int end = view.IndexOf("private async Task SearchMediaDiscoveryAsync", start, StringComparison.Ordinal);
        string handler = view[start..end];
        Assert.Contains("visit == _mediaSelectionEpoch && lane == _mediaLane", handler);
        Assert.Contains("ReferenceEquals(_mediaDiscoveryReceiptLine, receiptLine)", handler);
        Assert.Contains("if (Visibility != Visibility.Visible) retired = true;", handler);
        Assert.Contains("This does not confirm the displayed list was reloaded.", handler);
        int completion = handler.IndexOf("if (!OwnsSource()) return;", StringComparison.Ordinal);
        int separateReceipt = handler.IndexOf("SetReceipt(receiptLine, outcome);", StringComparison.Ordinal);
        int reload = handler.IndexOf("await refresh;", StringComparison.Ordinal);
        int publish = handler.IndexOf("SetReceipt(currentReceipt, outcome);", StringComparison.Ordinal);
        Assert.True(completion >= 0 && separateReceipt > completion && reload > separateReceipt && publish > reload);
        Assert.Contains("OwnsVisit() && expectedRefresh == _refreshGeneration", handler[reload..publish]);
        Assert.DoesNotContain("_status.Text", handler);
        Assert.DoesNotContain("_mediaCatalogue", handler);
        Assert.DoesNotContain("ex.Message", handler);
        Assert.Contains("button.IsEnabled = true; // Restore only the button disabled by this request.", handler);
        Assert.Contains("UnregisterPropertyChangedCallback(VisibilityProperty, visibilityCallback);", handler);
    }

    [Theory]
    [InlineData(true, 23, "ok")]
    [InlineData(true, 24, "ok")]
    [InlineData(true, 25, "stale_cached")]
    [InlineData(false, 1, "offline_cached")]
    [InlineData(false, -1, "offline_unavailable")]
    [InlineData(true, -1, "unavailable")]
    public void The_visible_discovery_snapshot_reflects_current_network_policy_and_age(
        bool networkAllowed, int ageHours, string expected)
    {
        var now = new DateTime(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc);
        DateTime seen = now.AddHours(-ageHours);
        var shown = MediaDiscoveryLive.DescribeSnapshot((seen, seen, null, "ok"), now, networkAllowed);

        Assert.Equal(expected, shown.Status);
        Assert.Equal(ageHours < 0 ? (DateTime?)null : seen, shown.LastSuccess);
    }

    [Theory]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Unspecified)]
    public void Ambiguous_media_cache_dates_cannot_authorize_guided_offers(DateTimeKind kind)
    {
        DateTime now = new(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc);
        DateTime ambiguous = DateTime.SpecifyKind(now.AddMinutes(-1), kind);
        var status = (ambiguous, now, (string?)null, "ok");
        Assert.False(MediaDiscoveryLive.IsCurrentDiscovery(status, now));
        Assert.False(MediaDiscoveryLive.IsDiscoveryUsable(status, now, () => true));
        Assert.Equal(("unavailable", (DateTime?)null), MediaDiscoveryLive.DescribeSnapshot(status, now, true));
    }

    [Fact]
    public void Media_offer_freshness_agrees_with_the_visible_boundary()
    {
        DateTime now = new(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc);
        var fresh = (now.AddHours(-24), now, (string?)null, "ok");
        Assert.True(MediaDiscoveryLive.IsCurrentDiscovery(fresh, now));
        Assert.False(MediaDiscoveryLive.IsCurrentDiscovery(fresh, now.AddTicks(1)));
        Assert.False(MediaDiscoveryLive.IsCurrentDiscovery(fresh, DateTime.SpecifyKind(now, DateTimeKind.Unspecified)));
        Assert.Equal("stale_cached", MediaDiscoveryLive.DescribeSnapshot(fresh, now.AddTicks(1), true).Status);
    }

    [Theory]
    [InlineData(false, "offline_unavailable")]
    [InlineData(true, "unavailable")]
    public void A_failed_first_attempt_does_not_claim_there_is_a_saved_catalogue(bool networkAllowed, string expected)
    {
        var now = new DateTime(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc);
        var shown = MediaDiscoveryLive.DescribeSnapshot((null, now, "offline", "offline_cached"), now, networkAllowed);
        Assert.Equal(expected, shown.Status);
        Assert.Null(shown.LastSuccess);

        var response = Resp(shown.Status, E("unwitnessed", "standard", false));
        var capability = MediaHubPresenter.Build(response, "standard").Single();
        Assert.Empty(capability.DiscoveredCards);
        Assert.Contains("No successful", capability.DiscoveredMessage);
        Assert.DoesNotContain("earlier refresh", MediaHubPresenter.DiscoveryStatusLine(response));
    }

    [Theory]
    [InlineData("offline_cached")]
    [InlineData("stale_cached")]
    public void Visible_historical_cards_are_dated_and_cannot_look_bundled_or_downloadable(string status)
    {
        var historical = E("previous", "standard", false);
        historical.Downloadable = false;
        historical.DownloadUrl = string.Empty;
        var response = Resp(status, historical);
        DateTime date = new(2026, 1, 2, 12, 0, 0, DateTimeKind.Utc);
        response.DiscoveryLastSuccessUtc = date;

        var card = Assert.Single(MediaHubPresenter.Build(response, "standard").Single().DiscoveredCards);
        Assert.Equal(MediaHubAction.None, card.Action);
        Assert.Contains("Listing only", card.ActionLabel);
        Assert.Null(MediaHubPresenter.ToDownload(card.Entry));
        string when = date.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Contains(when, MediaHubPresenter.DiscoveryStatusLine(response));
        Assert.Contains(when, MediaHubPresenter.DiscoveryStatusLine(response, italian: true));
    }
}
