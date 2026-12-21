using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManagedModelOfferDismissalTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly ManagedAiAssetIdentity Asset = new(ManagedAiAssetKind.Model, "publisher/model", "Fixture", "exact.gguf");
    private static readonly string InstalledRevision = new('c', 40);
    private static readonly string InstalledDigest = new('d', 64);

    [Fact]
    public void One_exact_dismissal_persists_without_touching_other_offers_and_new_revision_can_reappear()
    {
        using var fixture = new Fixture();
        var original = fixture.Offer();
        var other = Asset with { VariantId = "other.gguf" };
        fixture.Offer(other);
        var displayed = fixture.Review(Asset);
        Assert.NotEqual(original.ModelPlanReceipt, displayed.Scope.ReviewId);
        Assert.Null(fixture.Service.Dismiss(displayed.Scope with { ProposedRevision = new string('b', 40) }));
        Assert.Null(fixture.Service.Dismiss(displayed.Scope with { FileName = other.VariantId! }));
        var result = fixture.Service.Dismiss(displayed.Scope);
        Assert.Equal(new ManagedModelOfferDismissalReceipt(displayed.Scope, "dismissed"), result);
        Assert.Null(fixture.Service.Dismiss(displayed.Scope));
        var durable = new ManagedAiUpdateStore(fixture.StateFile);
        var dismissed = Assert.IsType<ManagedAiUpdateRecord>(durable.Find(Asset));
        Assert.Equal(ManagedAiUpdateState.Dismissed, dismissed.State);
        Assert.True(dismissed.NotificationAcknowledged);
        Assert.NotEqual(original.ModelPlanReceipt, dismissed.ModelPlanReceipt);
        Assert.Equal(original.SourceUri, dismissed.SourceUri);
        Assert.Equal(ManagedAiUpdateState.Available, durable.Find(other)!.State);
        Assert.Equal(ManagedAiUpdateState.Dismissed, fixture.Offer().State);
        Assert.DoesNotContain(durable.List(), row => row.Asset == Asset);
        var newer = fixture.Offer(revision: 'b');
        Assert.Equal(ManagedAiUpdateState.Available, newer.State);
        Assert.False(newer.NotificationAcknowledged);
        Assert.Null(fixture.Service.Dismiss(displayed.Scope));
    }

    [Fact]
    public void The_same_immutable_observation_keeps_its_review_while_the_process_window_is_bounded()
    {
        using var fixture = new Fixture();
        var original = fixture.Offer();
        var firstReview = fixture.Review(Asset);
        Assert.Equal(original.ModelPlanReceipt, fixture.Offer().ModelPlanReceipt);
        Assert.NotNull(fixture.Service.Dismiss(firstReview.Scope));

        // Issue three bounded view batches. No replaced plan can be targeted,
        // and the oldest ephemeral review is retired when the process cache fills.
        var offered = Enumerable.Range(0, 68).Select(index =>
            fixture.Offer(Asset with { VariantId = $"file-{index}.gguf" })).ToArray();
        ManagedModelOfferDismissalReview Oldest()
        {
            var list = fixture.Service.ReviewList(offered);
            Assert.Equal(68, list.Count);
            Assert.Equal(64, list.Count(item => item["dismissalReview"] is not null));
            return list[0]["dismissalReview"]!.Deserialize<ManagedModelOfferDismissalReview>(Wire)!;
        }
        var old = Oldest();
        fixture.Clock.Now += TimeSpan.FromSeconds(1);
        _ = Oldest();
        fixture.Clock.Now += TimeSpan.FromSeconds(1);
        var recent = Oldest();
        Assert.Null(fixture.Service.Dismiss(old.Scope));
        Assert.NotNull(fixture.Service.Dismiss(recent.Scope));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void The_elapsed_deadline_does_not_depend_on_wall_clock_progress(bool expired, bool rewound)
    {
        using var fixture = new Fixture();
        fixture.Offer();
        var shown = fixture.Review(Asset);
        if (rewound)
        {
            fixture.Clock.Now += TimeSpan.FromSeconds(110);
            fixture.Clock.Elapsed = TimeSpan.FromSeconds(110);
            // The resulting UTC is still plausible for this witness, but
            // independently elapsed time controls whether it remains usable.
            fixture.Clock.Now -= TimeSpan.FromSeconds(100);
        }

        fixture.Clock.Elapsed = ManagedModelOfferDismissalService.ReviewLifetime
            - (expired ? TimeSpan.Zero : TimeSpan.FromTicks(1));
        byte[] before = File.ReadAllBytes(fixture.StateFile);
        var receipt = fixture.Service.Dismiss(shown.Scope);
        if (expired)
        {
            Assert.Null(receipt);
            Assert.Equal(before, File.ReadAllBytes(fixture.StateFile));
        }
        else
        {
            Assert.NotNull(receipt);
            Assert.Equal(ManagedAiUpdateState.Dismissed, new ManagedAiUpdateStore(fixture.StateFile).Find(Asset)!.State);
        }
    }

    [Fact]
    public void Listing_prunes_monotonically_expired_witnesses_even_with_frozen_utc()
    {
        using var fixture = new Fixture();
        fixture.Offer();
        var old = fixture.Review(Asset);
        var field = typeof(ManagedModelOfferDismissalService)
            .GetField("_pending", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var pending = Assert.IsAssignableFrom<System.Collections.IDictionary>(field.GetValue(fixture.Service));
        Assert.True(pending.Contains(old.Scope.ReviewId));

        fixture.Clock.Elapsed = ManagedModelOfferDismissalService.ReviewLifetime;
        var current = fixture.Review(Asset);
        Assert.False(pending.Contains(old.Scope.ReviewId));
        Assert.True(pending.Contains(current.Scope.ReviewId));
        Assert.NotNull(fixture.Service.Dismiss(current.Scope));
    }

    [Theory]
    [InlineData("changed-revision")]
    [InlineData("same-revision-corrected-digest")]
    [InlineData("changed-installed-basis")]
    [InlineData("aba")]
    [InlineData("user-managed")]
    [InlineData("new-operation")]
    [InlineData("generation-restored-after-transition")]
    [InlineData("expired")]
    [InlineData("clock-rollback")]
    [InlineData("peer-restart")]
    [InlineData("cancelled")]
    public void Retired_scope_cannot_dismiss_an_offer_after_a_changed_plan_or_operation(string scenario)
    {
        using var fixture = new Fixture();
        fixture.Offer();
        var shown = fixture.Review(Asset);
        ManagedModelOfferDismissalService service = fixture.Service;
        using var cancel = new CancellationTokenSource();
        switch (scenario)
        {
            case "changed-revision": fixture.Offer(revision: 'b'); break;
            case "same-revision-corrected-digest": fixture.Offer(digest: 'f'); break;
            case "changed-installed-basis": fixture.Offer(installed: new string('f', 40)); break;
            case "aba": fixture.Offer(revision: 'b'); fixture.Offer(); break;
            case "user-managed": fixture.Offer(userManaged: true); break;
            case "new-operation":
                fixture.Store.Transition(Asset, ManagedAiUpdateState.Downloading);
                break;
            case "generation-restored-after-transition":
                foreach (var state in new[] { ManagedAiUpdateState.Downloading, ManagedAiUpdateState.Staged,
                    ManagedAiUpdateState.Verifying, ManagedAiUpdateState.ReadyToPromote, ManagedAiUpdateState.Installed,
                    ManagedAiUpdateState.Available })
                    fixture.Store.Transition(Asset, state);
                break;
            case "expired": fixture.Clock.Now += ManagedModelOfferDismissalService.ReviewLifetime; break;
            case "clock-rollback": fixture.Clock.Now = Now.AddTicks(-1); break;
            case "peer-restart": service = new(new ManagedAiUpdateStore(fixture.StateFile), fixture.Clock); break;
            case "cancelled": cancel.Cancel(); break;
        }
        byte[] before = File.ReadAllBytes(fixture.StateFile);
        Assert.Null(service.Dismiss(shown.Scope, cancel.Token));
        Assert.Equal(before, File.ReadAllBytes(fixture.StateFile));
    }

    [Theory]
    [InlineData("user-managed")]
    [InlineData("split")]
    [InlineData("wrong-host")]
    [InlineData("missing-basis")]
    [InlineData("old-core-generation")]
    [InlineData("ambiguous")]
    [InlineData("not-available")]
    public void Offers_without_exact_managed_single_update_evidence_have_no_dismissal_witness(string scenario)
    {
        using var fixture = new Fixture();
        var asset = scenario == "split" ? Asset with { VariantId = "exact-00001-of-00002.gguf" } : Asset;
        var offer = fixture.Offer(asset, userManaged: scenario == "user-managed");
        switch (scenario)
        {
            case "wrong-host": offer.SourceUri = offer.SourceUri!.Replace("huggingface.co", "publisher.invalid"); break;
            case "missing-basis": offer.InstalledVersion = null; break;
            case "old-core-generation": offer.ModelPlanReceipt = null; break;
            case "not-available": offer.State = ManagedAiUpdateState.Downloading; break;
        }
        var result = fixture.Service.ReviewList(scenario == "ambiguous" ? [offer, offer] : [offer]);
        Assert.All(result, row =>
        {
            Assert.Null(row["dismissalReview"]);
            Assert.Null(row["modelPlanReceipt"]);
        });
    }

    [Fact]
    public async Task Competing_explicit_dismissals_allow_exactly_one_success()
    {
        using var fixture = new Fixture();
        fixture.Offer();
        var first = fixture.Review(Asset);
        var second = fixture.Review(Asset);
        Assert.NotEqual(first.Scope.ReviewId, second.Scope.ReviewId);
        var results = await Task.WhenAll(Task.Run(() => fixture.Service.Dismiss(first.Scope)),
            Task.Run(() => fixture.Service.Dismiss(second.Scope)));
        Assert.Single(results.Where(reply => reply is not null));
    }

    [Theory]
    [InlineData("owner-positive", true)]
    [InlineData("expired", false)]
    [InlineData("wrong-peer-input", false)]
    [InlineData("wrong-pin", false)]
    [InlineData("unverified-installed", false)]
    [InlineData("mismatched-stamp", false)]
    [InlineData("changed-size", false)]
    [InlineData("legacy", false)]
    [InlineData("extra-long-window", false)]
    public void The_desktop_card_requires_the_exact_current_witness_and_verified_installed_observation(string scenario,
        bool eligible)
    {
        using var fixture = new Fixture();
        fixture.Offer();
        var row = Assert.Single(fixture.Service.ReviewList(fixture.Store.List()));
        var review = row["dismissalReview"]!.AsObject();
        switch (scenario)
        {
            case "wrong-peer-input": review["scope"]!.AsObject()["reviewId"] = Guid.Empty; break;
            case "wrong-pin": review["scope"]!.AsObject()["proposedSha256"] = new string('f', 64); break;
            case "legacy": row.Remove("dismissalReview"); break;
            case "extra-long-window": review["expiresUtc"] = JsonValue.Create(Now.AddMinutes(3)); break;
        }
        var model = Installed();
        if (scenario == "unverified-installed") model.Provenance!.IntegrityStatus = "unverified";
        if (scenario == "mismatched-stamp") model.LastWriteTimeUtc = Now.AddTicks(-1);
        if (scenario == "changed-size") model.SizeBytes++;
        using var doc = JsonDocument.Parse(row.ToJsonString());
        var item = Assert.Single(SavedManagedModelOffers.Select([doc.RootElement], [model],
            scenario == "expired" ? Now.AddMinutes(2) : Now));
        Assert.Equal(eligible, item.DismissalReview is not null);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("duplicate", false)]
    [InlineData("alias", false)]
    [InlineData("missing", false)]
    [InlineData("extra", false)]
    [InlineData("too-large", false)]
    [InlineData("truncated", false)]
    public async Task Exact_wire_request_rejects_ambiguous_or_unbounded_bodies(string scenario, bool accepted)
    {
        using var fixture = new Fixture();
        fixture.Offer();
        var scope = fixture.Review(Asset).Scope;
        string input = JsonSerializer.Serialize(scope, Wire);
        input = scenario switch
        {
            "duplicate" => input[..^1] + ",\"fileName\":\"exact.gguf\"}",
            "alias" => input.Replace("\"fileName\"", "\"FileName\""),
            "missing" => """{"fileName":"exact.gguf"}""",
            "extra" => input[..^1] + ",\"force\":true}",
            "too-large" => input + new string(' ', 4097),
            "truncated" => input[..^1],
            _ => input
        };
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(input));
        var parsed = await ManagedModelOfferDismissalService.ReadRequestAsync(body, CancellationToken.None);
        Assert.Equal(accepted ? scope : null, parsed);
    }

    private static ManagedModelInfo Installed() => new()
    {
        FileName = Asset.VariantId!, RepoId = Asset.AssetId, SizeBytes = 12, LastWriteTimeUtc = Now,
        Provenance = new()
        {
            RepoId = Asset.AssetId, RepoFilePath = "published/exact.gguf", Revision = InstalledRevision,
            ComputedSha256 = InstalledDigest, ExpectedSha256 = InstalledDigest,
            FileLastWriteUtc = Now, SizeBytes = 12, IntegrityStatus = "verified"
        }
    };

    private sealed class ReviewClock : TimeProvider
    {
        internal DateTime Now = ManagedModelOfferDismissalTests.Now;
        internal TimeSpan Elapsed;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-model-dismiss-fixture-");
        public string StateFile => Path.Combine(_root.FullName, "updates.json");
        internal ManagedAiUpdateStore Store { get; }
        internal ManagedModelOfferDismissalService Service { get; }
        internal ReviewClock Clock { get; } = new();

        internal Fixture()
        {
            Store = new ManagedAiUpdateStore(StateFile);
            Service = new ManagedModelOfferDismissalService(Store, Clock);
        }

        internal ManagedAiUpdateRecord Offer(ManagedAiAssetIdentity? asset = null, char revision = 'a',
            char digest = 'b', bool userManaged = false, string? installed = null)
        {
            asset ??= Asset;
            string proposed = new(revision, 40);
            return Store.UpsertAvailable(asset, installed ?? InstalledRevision, proposed, proposed,
                $"https://huggingface.co/{asset.AssetId}/resolve/{proposed}/published/{asset.VariantId}",
                new string(digest, 64), userManaged);
        }

        internal ManagedModelOfferDismissalReview Review(ManagedAiAssetIdentity asset)
        {
            var row = Assert.Single(Store.List().Where(row => row.Asset == asset));
            var json = Assert.Single(Service.ReviewList([row]));
            Assert.Null(json["modelPlanReceipt"]);
            return json["dismissalReview"]!.Deserialize<ManagedModelOfferDismissalReview>(Wire)!;
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
