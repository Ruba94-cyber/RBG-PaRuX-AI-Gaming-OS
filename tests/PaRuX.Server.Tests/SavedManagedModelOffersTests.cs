using System.Linq;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SavedManagedModelOffersTests
{
    private static readonly string Revision = new('a', 40);
    private static readonly string Hash = new('b', 64);
    private static readonly string Source = "https://huggingface.co/owner/repo/resolve/" + Revision + "/sub/model.gguf";

    private static ManagedModelInfo Installed(string leaf = "model.gguf") => new()
    {
        FileName = leaf, RepoId = "owner/repo", SizeBytes = 12,
        Provenance = new() { RepoId = "owner/repo", RepoFilePath = "sub/model.gguf", Revision = new('c', 40), ComputedSha256 = new('d', 64) }
    };

    private static string Row => JsonSerializer.Serialize(new
    {
        asset = new { kind = 3, assetId = "owner/repo", variantId = "model.gguf" },
        state = 0, userManaged = false, availableVersion = Revision, sourceRevision = Revision,
        sourceUri = Source, expectedSha256 = Hash, message = "do not render arbitrary diagnostics"
    });

    private static JsonElement Parse(string input)
    {
        using JsonDocument document = JsonDocument.Parse(input);
        return document.RootElement.Clone();
    }

    [Fact]
    public void Available_offer_projects_only_exact_saved_publisher_evidence()
    {
        var item = Assert.Single(SavedManagedModelOffers.Select([Parse(Row)], [Installed()]));
        Assert.Equal(new SavedManagedModelOffer("model.gguf", "owner/repo", Revision, Hash, new string('c', 40), new string('d', 64), 12), item);
    }

    [Theory]
    [InlineData(false, "Installed (saved inventory): ", "Proposed revision (saved discovery): ")]
    [InlineData(true, "Installato (inventario salvato): ", "Revisione proposta (ricerca salvata): ")]
    public void Review_distinguishes_the_saved_installed_pin_and_the_proposed_pin(
        bool italian, string installed, string proposed)
    {
        var item = Assert.Single(SavedManagedModelOffers.Select([Parse(Row)], [Installed()]));
        string expected = installed + new string('c', 40) + " · 12 bytes\nSHA-256: " + new string('d', 64)
            + "\n" + proposed + Revision + "\nSHA-256: " + Hash;
        string details = SavedManagedModelOffers.DescribeRevisions(item, italian);
        Assert.Equal(expected, details);
        Assert.DoesNotContain("sub/", details);
        Assert.DoesNotContain(Source, details);
    }

    [Fact]
    public void The_saved_listing_reads_both_pins_and_only_the_explicit_version_action_may_dismiss()
    {
        const string relative = "src/PaRuX.App/Views/UpdateManagerView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = view.IndexOf("private void AddSavedModelOffers(", StringComparison.Ordinal);
        int end = view.IndexOf("private static string? Backend(", begin, StringComparison.Ordinal);
        string section = view[begin..end];
        Assert.Contains("SavedManagedModelOffers.DescribeRevisions(offer, UiText.IsItalian)", section);
        Assert.Contains("Nothing will download or install.", section);
        Assert.DoesNotContain("HttpMethod.Post", section);
        Assert.DoesNotContain("EnsureRunning", section);
        Assert.DoesNotContain("/api/v1/updates/dismiss", section);
        Assert.DoesNotContain("/api/v1/updates/models/install", section);
        int confirm = section.IndexOf("private async Task<string> ConfirmExactModelDismissalAsync", StringComparison.Ordinal);
        Assert.True(confirm >= 0);
        string listing = section[..confirm];
        Assert.Contains("method: System.Net.Http.HttpMethod.Get", listing);
        Assert.DoesNotContain("ManagedModelOfferDismissal.DismissRoute", listing);
        string action = section[confirm..];
        Assert.Contains("DefaultButton = ContentDialogButton.Close", action);
        Assert.Contains("confirm.PrimaryButtonClick", action);
        Assert.Contains("ManagedModelOfferDismissal.DismissRoute", action);
        Assert.Contains("reply.Scope == scope", action);
    }

    [Fact]
    public void Review_pages_reach_every_exact_matching_file_without_reordering()
    {
        string[] names = Enumerable.Range(1, 45).Select(i => $"model-{i:00}.gguf").ToArray();
        JsonElement[] rows = names.Select(leaf => Parse(Row.Replace("model.gguf", leaf))).ToArray();
        ManagedModelInfo[] inventory = names.Select(leaf =>
        {
            ManagedModelInfo model = Installed(leaf);
            model.Provenance!.RepoFilePath = "sub/" + leaf;
            return model;
        }).ToArray();

        // A duplicated row on a later page is excluded before positions are assigned.
        var offers = SavedManagedModelOffers.Select(rows.Concat([rows[27]]), inventory);
        var page0 = SavedManagedModelOffers.Page(offers, 0);
        var page1 = SavedManagedModelOffers.Page(offers, 1);
        var page2 = SavedManagedModelOffers.Page(offers, 2);
        Assert.Equal(20, page0.Count);
        Assert.Equal(20, page1.Count);
        Assert.Equal(4, page2.Count);
        Assert.Equal(names.Where((_, i) => i != 27),
            page0.Concat(page1).Concat(page2).Select(offer => offer.FileName));
        Assert.Empty(SavedManagedModelOffers.Page(offers, -1));
        Assert.Empty(SavedManagedModelOffers.Page(offers, 3));
        Assert.Empty(SavedManagedModelOffers.Page(offers, int.MaxValue));
        Assert.Empty(SavedManagedModelOffers.Page([], 0));
    }

    [Fact]
    public void Actual_core_web_serialization_produces_an_exact_read_only_offer()
    {
        var record = new ManagedAiUpdateRecord
        {
            Asset = new(ManagedAiAssetKind.Model, "owner/repo", "Cosmetic alias", "model.gguf"),
            State = ManagedAiUpdateState.Available,
            InstalledVersion = "artifact:" + new string('d', 12),
            AvailableVersion = Revision, SourceRevision = Revision, SourceUri = Source,
            ExpectedSha256 = Hash, DiscoveredUtc = new DateTime(2026, 12, 12, 17, 18, 19, DateTimeKind.Utc)
        };
        var body = JsonSerializer.SerializeToElement(record, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var item = Assert.Single(SavedManagedModelOffers.Select([body], [Installed()]));
        Assert.Equal("model.gguf", item.FileName);
        Assert.Equal(Hash, item.Sha256);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 17, 18, 19, TimeSpan.Zero), item.DiscoveredUtc);

    }

    [Theory]
    [InlineData("""{"discoveredUtc":"2026-12-12T17:18:19Z"}""", true)]
    [InlineData("""{"discoveredUtc":"2026-12-12T17:18:19"}""", false)]
    [InlineData("""{"discoveredUtc":"2026-12-12T18:18:19+01:00"}""", false)]
    [InlineData("""{"discoveredUtc":"2026-12-15T17:18:19Z"}""", false)]
    [InlineData("""{"discoveredUtc":"1970-01-01T00:00:00Z"}""", false)]
    [InlineData("""{"DiscoveredUtc":"2026-12-12T17:18:19Z"}""", false)]
    [InlineData("""{"discoveredUtc":"2026-12-12T17:18:19Z","DiscoveredUtc":null}""", false)]
    [InlineData("""{"discoveredUtc":123}""", false)]
    public void Readable_saved_offer_does_not_invent_an_age(string fields, bool known)
    {
        var item = Assert.Single(SavedManagedModelOffers.Select(
            [Parse(Row[..^1] + "," + fields[1..])], [Installed()],
            nowUtc: new DateTimeOffset(2026, 12, 14, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal(known, item.DiscoveredUtc.HasValue);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("revision", true)]
    [InlineData("artifact", true)]
    [InlineData("other-revision", false)]
    [InlineData("other-artifact", false)]
    [InlineData("upper-artifact", false)]
    [InlineData("malformed", false)]
    [InlineData("number", false)]
    public void Saved_offer_requires_the_actual_producer_basis_when_supplied(string? basis, bool matches)
    {
        object? recorded = basis switch
        {
            null => null,
            "revision" => new string('c', 40),
            "artifact" => "artifact:" + new string('d', 12),
            "other-revision" => new string('e', 40),
            "other-artifact" => "artifact:" + new string('e', 12),
            "upper-artifact" => "artifact:" + new string('D', 12),
            "number" => 12,
            _ => "picked-from-local-filename"
        };
        var row = Parse(Row[..^1] + ",\"installedVersion\":" + JsonSerializer.Serialize(recorded) + "}");
        var result = SavedManagedModelOffers.Select([row], [Installed()]);
        Assert.Equal(matches, result.Count == 1);
    }

    [Fact]
    public void Conflicting_or_aliased_installed_basis_may_not_make_a_saved_offer_current()
    {
        string known = JsonSerializer.Serialize(new string('c', 40));
        var duplicate = Parse(Row[..^1] + ",\"installedVersion\":" + known + ",\"InstalledVersion\":null}");
        var alias = Parse(Row[..^1] + ",\"InstalledVersion\":" + known + "}");
        Assert.Empty(SavedManagedModelOffers.Select([duplicate], [Installed()]));
        Assert.Empty(SavedManagedModelOffers.Select([alias], [Installed()]));
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("hash")]
    public void An_incomplete_installed_pin_cannot_be_substituted(string missing)
    {
        var installed = Installed();
        if (missing == "revision") installed.Provenance!.Revision = null;
        else installed.Provenance!.ComputedSha256 = null;
        Assert.Empty(SavedManagedModelOffers.Select([Parse(Row)], [installed]));
    }

    [Theory]
    [InlineData("\"kind\":3", "\"kind\":4")]
    [InlineData("\"state\":0", "\"state\":2")]
    [InlineData("\"userManaged\":false", "\"userManaged\":true")]
    [InlineData("\"userManaged\":false", "\"ignored\":false")]
    [InlineData("\"sourceUri\":", "\"SourceUri\":null,\"sourceUri\":")]
    [InlineData("\"kind\":3", "\"kind\":3,\"Kind\":4")]
    [InlineData("huggingface.co", "mirror.invalid")]
    [InlineData("/sub/model.gguf", "/other/model.gguf")]
    [InlineData("/sub/model.gguf", "/sub/model.gguf?download=true")]
    [InlineData("\"availableVersion\":", "\"ignored\":")]
    [InlineData("\"sourceRevision\":", "\"ignored\":")]
    [InlineData("\"expectedSha256\":", "\"ignored\":")]
    public void No_offer_from_nonmodel_unbound_or_contradictory_evidence(string find, string replace) =>
        Assert.Empty(SavedManagedModelOffers.Select([Parse(Row.Replace(find, replace, StringComparison.Ordinal))], [Installed()]));

    [Fact]
    public void Missing_wrong_duplicate_and_current_inventory_cannot_be_substituted()
    {
        var rows = new[] { Parse(Row) };
        Assert.Empty(SavedManagedModelOffers.Select(rows, []));
        Assert.Empty(SavedManagedModelOffers.Select(rows, [Installed("Model.gguf")]));
        Assert.Empty(SavedManagedModelOffers.Select(rows, [Installed(), Installed("MODEL.gguf")]));
        Assert.Empty(SavedManagedModelOffers.Select([rows[0], rows[0]], [Installed()]));
        var replaced = Installed();
        replaced.Provenance!.RepoFilePath = "another/model.gguf";
        Assert.Empty(SavedManagedModelOffers.Select(rows, [replaced]));
        var alreadyCurrent = Installed();
        alreadyCurrent.Provenance!.ComputedSha256 = Hash;
        Assert.Empty(SavedManagedModelOffers.Select(rows, [alreadyCurrent]));
    }

    [Fact]
    public void Windows_review_click_only_reads_saved_offers_and_the_same_current_core_inventory()
    {
        const string relative = "src/PaRuX.App/Views/UpdateManagerView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("private void AddSavedModelOffers", StringComparison.Ordinal);
        int end = view.IndexOf("private async Task<string> ConfirmExactModelDismissalAsync", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string review = view[start..end];
        Assert.Contains("review.Click +=", review, StringComparison.Ordinal);
        Assert.Equal(2, review.Split("System.Net.Http.HttpMethod.Get", StringSplitOptions.None).Length - 1);
        Assert.Equal(3, review.Split("TryReadReviewedCoreIdentity() != reviewedCore", StringSplitOptions.None).Length - 1);
        Assert.Contains("reviewedCore, ManagedModelOfferDismissal.ReviewedListRoute, null, lifetime.Token", review, StringComparison.Ordinal);
        Assert.Equal("/api/v1/updates?includeModelDismissalReview=true", ManagedModelOfferDismissal.ReviewedListRoute);
        Assert.Contains("reviewedCore, \"/api/v1/models/library\", null, lifetime.Token", review, StringComparison.Ordinal);
        Assert.DoesNotContain("EnsureRunning", review, StringComparison.Ordinal);
        Assert.DoesNotContain("updates/check", review, StringComparison.Ordinal);
        Assert.DoesNotContain("updates/models/install", review, StringComparison.Ordinal);
    }
}
