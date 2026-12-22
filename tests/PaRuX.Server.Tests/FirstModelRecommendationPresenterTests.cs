using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class FirstModelRecommendationPresenterTests
{
    [Theory]
    [InlineData(true, "PortableVerifyOnly")]
    [InlineData(false, "PortableRuntimeComponents")]
    [InlineData(null, "PortableRuntimeComponents")]
    public void Portable_starter_keeps_runtime_observation_separate_from_pinned_model_presence(
        bool? bundledCpuExecutable, string expected)
    {
        var advice = new FirstModelAdvice
        {
            OfflineMode = true,
            BundledPortableStarterModel = "fixture.gguf",
            BundledPortableStarterCpuExecutablePresent = bundledCpuExecutable
        };
        var handoff = new FirstModelRecommendationPresenter.DisplayedHandoff(advice, null, false, DateTime.UtcNow);
        Assert.Equal(expected, handoff.Action.ToString());
        Assert.True(handoff.Matches(advice, null, false, DateTime.UtcNow));
        Assert.False(handoff.Matches(new FirstModelAdvice(), null, false, DateTime.UtcNow));
        Assert.False(handoff.Matches(advice, null, true, DateTime.UtcNow));
        advice.BundledPortableStarterCpuExecutablePresent = bundledCpuExecutable != true;
        Assert.False(handoff.Matches(advice, null, false, DateTime.UtcNow));
    }

    [Theory]
    [InlineData("offline-no-hint", true)]
    [InlineData("offline-cached-publisher-hint", true)]
    [InlineData("offline-installed", true)]
    [InlineData("online-installed", true)]
    [InlineData("online-catalogue", false)]
    [InlineData("unknown-advice", false)]
    [InlineData("corporate-no-hint", false)]
    [InlineData("corporate-installed", true)]
    [InlineData("bundled-portable", false)]
    public void Only_existing_install_or_confirmed_non_corporate_offline_mode_opens_local_picker(string kind, bool expected)
    {
        var advice = kind == "unknown-advice" ? null : new FirstModelAdvice
        {
            OfflineMode = !kind.StartsWith("online", StringComparison.Ordinal),
            BundledPortableStarterModel = kind == "bundled-portable" ? "fixture.gguf" : null
        };
        var choice = kind.EndsWith("-installed", StringComparison.Ordinal)
            ? new FirstModelCandidate { IsInstalled = true }
            : kind.EndsWith("-hint", StringComparison.Ordinal) || kind == "online-catalogue"
                ? new FirstModelCandidate { IsInstalled = false } : null;
        Assert.Equal(expected, FirstModelRecommendationPresenter.UseLocalChatPicker(
            advice, choice, kind.StartsWith("corporate", StringComparison.Ordinal)));
    }


    private const long Gb = 1024L * 1024 * 1024;

    private static readonly DateTime DiscoveryClock = new(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("cached")]
    [InlineData("stale")]
    public void Offline_chat_keeps_the_exact_saved_utc_date_even_after_the_freshness_window(string freshness)
    {
        var advice = new FirstModelAdvice
        {
            DiscoveryFirst = true, OfflineMode = true, CatalogFreshness = freshness,
            DiscoveryLastSuccessUtc = new DateTime(2026, 10, 8, 6, 13, 51, DateTimeKind.Utc)
        };

        string english = FirstModelRecommendationPresenter.NoModelDescription(advice, italian: false, DiscoveryClock);
        string italian = FirstModelRecommendationPresenter.NoModelDescription(advice, italian: true, DiscoveryClock);
        Assert.Contains("Saved model discovery updated on 2026-10-08 06:13:51 UTC.", english);
        Assert.Contains("Ricerca modelli salvata, aggiornata il 2026-10-08 06:13:51 UTC.", italian);
        Assert.DoesNotContain("fresh", english, StringComparison.OrdinalIgnoreCase);
        Assert.Null(FirstModelRecommendationPresenter.PickRecommended(advice));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Offline_chat_does_not_label_an_exact_only_check_as_broad(bool broadVerified)
    {
        var advice = new FirstModelAdvice
        {
            DiscoveryFirst = true, OfflineMode = true, CatalogFreshness = "cached",
            DiscoveryLastSuccessUtc = DiscoveryClock,
            DiscoveryLastBroadSuccessUtc = broadVerified ? DiscoveryClock.AddDays(-2) : null
        };
        string? text = FirstModelRecommendationPresenter.SavedDiscoveryDate(advice, italian: false, DiscoveryClock);
        Assert.Equal(broadVerified
            ? "Broad model discovery updated on 2026-12-08 00:00:00 UTC."
            : "Saved model discovery updated on 2026-12-10 00:00:00 UTC. This may be a single-repository check.", text);
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("future")]
    [InlineData("local")]
    [InlineData("unspecified")]
    [InlineData("default")]
    [InlineData("unknown freshness")]
    [InlineData("curated")]
    [InlineData("bad clock")]
    public void Offline_chat_never_invents_a_date_for_incompatible_discovery_evidence(string problem)
    {
        DateTime clock = problem == "bad clock" ? DateTime.SpecifyKind(DiscoveryClock, DateTimeKind.Unspecified) : DiscoveryClock;
        DateTime? timestamp = problem switch
        {
            "absent" => null,
            "future" => DiscoveryClock.AddTicks(1),
            "local" => DateTime.SpecifyKind(DiscoveryClock, DateTimeKind.Local),
            "unspecified" => DateTime.SpecifyKind(DiscoveryClock, DateTimeKind.Unspecified),
            "default" => DateTime.SpecifyKind(default, DateTimeKind.Utc),
            _ => DiscoveryClock
        };
        var advice = new FirstModelAdvice
        {
            DiscoveryFirst = true, OfflineMode = true, DiscoveryLastSuccessUtc = timestamp,
            CatalogFreshness = problem switch
            {
                "unknown freshness" => "unknown",
                "curated" => "curated_only",
                _ => "cached"
            }
        };
        Assert.Null(FirstModelRecommendationPresenter.SavedDiscoveryDate(advice, italian: false, clock));
        string displayed = FirstModelRecommendationPresenter.NoModelDescription(advice, italian: false, clock);
        Assert.Contains("No verified date is available", displayed);
        Assert.DoesNotContain("UTC", displayed);
    }

    [Fact]
    public void Discovery_date_equal_to_observation_clock_is_historical_and_legacy_advice_is_neutral()
    {
        var advice = new FirstModelAdvice
        {
            DiscoveryFirst = true, CatalogFreshness = "live", DiscoveryLastSuccessUtc = DiscoveryClock
        };
        Assert.Equal("Saved model discovery updated on 2026-12-10 00:00:00 UTC. This may be a single-repository check.",
            FirstModelRecommendationPresenter.SavedDiscoveryDate(advice, italian: false, DiscoveryClock));
        Assert.DoesNotContain("updated on", FirstModelRecommendationPresenter.NoModelDescription(advice, italian: false, DiscoveryClock));

        advice.DiscoveryFirst = false;
        advice.OfflineMode = true;
        Assert.Null(FirstModelRecommendationPresenter.SavedDiscoveryDate(advice, italian: false, DiscoveryClock));
        Assert.DoesNotContain("No verified date", FirstModelRecommendationPresenter.NoModelDescription(advice, italian: false, DiscoveryClock));
    }


    [Theory]
    [InlineData(true, "live", "already on this PC", "già presenti sul PC")]
    [InlineData(false, "stale", "no recent discovery", "ricerca recente")]
    [InlineData(false, "live", "no Standard Chat options", "opzioni per la Chat standard")]
    public void Discovery_starter_explains_the_observed_offline_or_catalog_state(
        bool offline, string freshness, string english, string italian)
    {
        var advice = new FirstModelAdvice
        {
            DiscoveryFirst = true, OfflineMode = offline, CatalogFreshness = freshness,
            DiscoveryLastSuccessUtc = DiscoveryClock
        };
        Assert.Contains(english, FirstModelRecommendationPresenter.NoModelDescription(advice, italian: false, DiscoveryClock));
        Assert.Contains(italian, FirstModelRecommendationPresenter.NoModelDescription(advice, italian: true, DiscoveryClock));
    }

    [Theory]
    [InlineData("memory", "estimated memory", "memoria stimata")]
    [InlineData("storage", "free space or model quota", "spazio libero o la quota")]
    [InlineData("runtime", "runtime update", "modifica del motore")]
    [InlineData("licence", "licence or access", "licenza o l'accesso")]
    [InlineData("mixed", "all recommendation checks", "tutte le verifiche")]
    public void Starter_explanation_attributes_a_specific_blocker_only_when_the_observed_standard_cohort_agrees(
        string blocker, string english, string italian)
    {
        FirstModelCandidate first = Hint("fixture/standard-a", "discovered");
        FirstModelCandidate second = Hint("fixture/standard-b", "discovered");
        FirstModelCandidate unrelated = Hint("fixture/unrelated", "discovered");
        unrelated.Model.ContentProfileId = ModelContentProfileIds.Uncensored;
        if (blocker == "memory") first.Suitability = second.Suitability = "TooLarge";
        if (blocker == "storage") { first.DiskStatus = "not_enough_space"; second.DiskStatus = "quota_exceeded"; }
        if (blocker == "runtime") { first.RuntimeRequirementState = "NeedsRuntimeUpdate"; second.RuntimeRequirementState = "NeedsUserAction"; }
        if (blocker == "licence") { first.LicenseStatus = "gated"; second.LicenseStatus = "review_required"; }
        if (blocker == "mixed") { first.Suitability = "TooLarge"; second.DiskStatus = "not_enough_space"; }
        var advice = new FirstModelAdvice
        {
            DiscoveryFirst = true, CatalogFreshness = "live", DiscoveryLastSuccessUtc = DiscoveryClock,
            Candidates = [first, second, unrelated]
        };
        Assert.Contains(english, FirstModelRecommendationPresenter.NoModelDescription(advice, italian: false, DiscoveryClock));
        Assert.Contains(italian, FirstModelRecommendationPresenter.NoModelDescription(advice, italian: true, DiscoveryClock));
        Assert.Null(FirstModelRecommendationPresenter.PickRecommended(advice));
        Assert.Equal("Get a model", FirstModelRecommendationPresenter.GetModelButtonText(advice, italian: false));
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("future")]
    [InlineData("unspecified")]
    [InlineData("default")]
    [InlineData("invalid-now")]
    [InlineData("exact-budget")]
    public void Starter_blocker_explanation_rechecks_the_live_catalogue_clock(string scenario)
    {
        FirstModelCandidate candidate = Hint("fixture/standard", "discovered");
        candidate.Suitability = "TooLarge";
        DateTime observed = scenario switch
        {
            "expired" => DiscoveryClock.AddHours(-24).AddTicks(-1),
            "future" => DiscoveryClock.AddTicks(1),
            "unspecified" => DateTime.SpecifyKind(DiscoveryClock, DateTimeKind.Unspecified),
            "default" => default,
            "exact-budget" => DiscoveryClock.AddHours(-24),
            _ => DiscoveryClock
        };
        DateTime now = scenario == "invalid-now"
            ? DateTime.SpecifyKind(DiscoveryClock, DateTimeKind.Unspecified) : DiscoveryClock;
        var advice = new FirstModelAdvice
        {
            DiscoveryFirst = true, CatalogFreshness = "live", DiscoveryLastSuccessUtc = observed,
            Candidates = [candidate]
        };
        string english = FirstModelRecommendationPresenter.NoModelDescription(advice, italian: false, now);
        string italian = FirstModelRecommendationPresenter.NoModelDescription(advice, italian: true, now);
        if (scenario == "exact-budget")
        {
            Assert.Contains("estimated memory", english);
            Assert.Contains("memoria stimata", italian);
        }
        else
        {
            Assert.Contains("no recent discovery", english);
            Assert.Contains("ricerca recente", italian);
            Assert.DoesNotContain("estimated memory", english);
            Assert.DoesNotContain("memoria stimata", italian);
        }
    }

    [Fact]
    public void Missing_legacy_or_recommended_advice_does_not_invent_a_discovery_refusal()
    {
        FirstModelAdvice legacy = Advice("Unknown");
        Assert.Null(FirstModelRecommendationPresenter.NoRecommendationReason(null, italian: false));
        Assert.Null(FirstModelRecommendationPresenter.NoRecommendationReason(legacy, italian: false));

        FirstModelAdvice ready = Advice("FitsOnGpu");
        ready.DiscoveryFirst = true;
        ready.OfflineMode = true;
        ready.Candidates[0].IsInstalled = true;
        Assert.NotNull(FirstModelRecommendationPresenter.PickRecommended(ready));
        Assert.Null(FirstModelRecommendationPresenter.NoRecommendationReason(ready, italian: true));

        ready.RecommendedId = null;
        ready.BundledPortableStarterModel = "fixture.gguf";
        Assert.Null(FirstModelRecommendationPresenter.NoRecommendationReason(ready, italian: true));
    }


    private static FirstModelAdvice Advice(string suitability, int rank = 3, string? runtimeState = null, long vram = 16 * Gb, long ram = 32 * Gb)
    {
        var candidate = new FirstModelCandidate
        {
            Model = new RecommendedModel { Id = "m1", Title = "Starter 8B", CapabilityIds = [ModelCapabilityIds.GeneralChat] },
            Suitability = suitability,
            Reason = "raw core reason",
            Rank = rank,
            RuntimeRequirementState = runtimeState
        };
        return new FirstModelAdvice { RecommendedId = "m1", Candidates = new() { candidate }, VramBytes = vram, RamBytes = ram };
    }

    private static readonly DateTime HintNow = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(true, false, 1)]
    [InlineData(false, true, 1)]
    [InlineData(true, true, 1)]
    public void Discovery_is_primary_and_seed_is_a_first_offline_example_only(bool offline, bool discovered, int count)
    {
        FirstModelAdvice advice = Advice("FitsOnGpu");
        advice.OfflineMode = offline;
        if (discovered)
            advice.DiscoveryLastSuccessUtc = HintNow.AddMinutes(-1);
        advice.CatalogFreshness = offline ? "cached" : "live";
        FirstModelCandidate seed = Hint("fixture/seed", "curated");
        FirstModelCandidate live = Hint("fixture/live", "discovered");
        advice.Candidates = [seed, live];

        FirstModelCandidate[] result = FirstModelRecommendationPresenter.PickDiscoveryHints(advice, HintNow);
        Assert.Equal(count, result.Length);
        if (count > 0) Assert.Same(discovered ? live : seed, result[0]);
    }

    [Fact]
    public void Ineligible_cached_models_do_not_make_seeds_reappear()
    {
        FirstModelCandidate gated = Hint("fixture/gated", "discovered");
        gated.Model.IsGated = true;
        FirstModelCandidate unlicensed = Hint("fixture/unlicensed", "discovered");
        unlicensed.LicenseStatus = "undeclared";
        FirstModelCandidate illFit = Hint("fixture/large", "discovered");
        illFit.Suitability = "TooLarge";
        FirstModelCandidate blocked = Hint("fixture/blocked", "discovered");
        blocked.BackendAvailability = "unavailable";
        FirstModelCandidate unlisted = Hint("fixture/unlisted", "discovered");
        unlisted.Model.SizeBasis = "catalog-estimate";
        FirstModelCandidate noDisk = Hint("fixture/no-disk", "discovered");
        noDisk.DiskStatus = "quota_exceeded";
        var advice = new FirstModelAdvice
        {
            OfflineMode = true, DiscoveryLastSuccessUtc = HintNow.AddDays(-14),
            Candidates = [Hint("fixture/seed", "curated"), gated, unlicensed, illFit, blocked, unlisted, noDisk]
        };

        Assert.Empty(FirstModelRecommendationPresenter.PickDiscoveryHints(advice, HintNow));
    }

    [Fact]
    public void Duplicate_quantizations_keep_the_best_core_rank_for_the_repository()
    {
        FirstModelCandidate weak = Hint("fixture/repo", "discovered");
        FirstModelCandidate strong = Hint("fixture/REPO", "discovered");
        strong.Rank = weak.Rank + 1;
        var advice = new FirstModelAdvice { DiscoveryLastSuccessUtc = HintNow, CatalogFreshness = "live", Candidates = [weak, strong] };
        Assert.Same(strong, Assert.Single(FirstModelRecommendationPresenter.PickDiscoveryHints(advice, HintNow)));
    }

    [Theory]
    [InlineData("failed-catalogue")]
    [InlineData("old-catalogue")]
    [InlineData("future-catalogue")]
    [InlineData("old-publisher")]
    [InlineData("publisher-after-catalogue")]
    [InlineData("invalid-publisher-clock")]
    [InlineData("no-public-proof")]
    [InlineData("no-pin-inventory")]
    [InlineData("contradicted-part-size")]
    [InlineData("unverified-part-hash")]
    [InlineData("same-windows-destination")]
    public void Online_starter_hints_require_current_rows_not_just_a_recent_catalogue_date(string kind)
    {
        FirstModelCandidate recent = Hint("fixture/recent", "discovered");
        FirstModelCandidate uncertain = Hint("fixture/uncertain", "discovered");
        uncertain.Rank++;
        var advice = new FirstModelAdvice
        {
            DiscoveryLastSuccessUtc = HintNow.AddMinutes(-2), CatalogFreshness = "live", Candidates = [uncertain, recent]
        };
        bool allWithdrawn = true;
        switch (kind)
        {
            case "failed-catalogue": advice.CatalogFreshness = "stale"; break;
            case "old-catalogue": advice.DiscoveryLastSuccessUtc = HintNow.AddHours(-25); break;
            case "future-catalogue": advice.DiscoveryLastSuccessUtc = HintNow.AddTicks(1); break;
            default:
                allWithdrawn = false;
                switch (kind)
                {
                    case "old-publisher": uncertain.Model.ProviderObservedUtc = HintNow.AddHours(-25); break;
                    case "publisher-after-catalogue": uncertain.Model.ProviderObservedUtc = HintNow; break;
                    case "invalid-publisher-clock": uncertain.Model.ProviderObservedUtc = DateTime.SpecifyKind(HintNow.AddMinutes(-5), DateTimeKind.Unspecified); break;
                    case "no-public-proof": uncertain.Model.PublicUngatedVerified = false; break;
                    case "no-pin-inventory": uncertain.Model.ProviderFiles.Clear(); break;
                    case "contradicted-part-size": uncertain.Model.ProviderFiles[0].SizeBytes++; break;
                    case "unverified-part-hash": uncertain.Model.ProviderFiles[0].Sha256 = ""; break;
                    case "same-windows-destination":
                        uncertain.Model.ProviderFiles[0].SizeBytes = Gb / 2;
                        uncertain.Model.ProviderFiles.Add(new()
                        {
                            Path = "other/MODEL.GGUF", SizeBytes = Gb / 2, Sha256 = new string('b', 64)
                        });
                        break;
                }
                break;
        }
        var hints = FirstModelRecommendationPresenter.PickDiscoveryHints(advice, HintNow);
        if (allWithdrawn) Assert.Empty(hints);
        else Assert.Same(recent, Assert.Single(hints));
    }

    [Fact]
    public void An_unverified_runtime_cannot_be_promoted_by_a_stale_positive_rank_or_handoff()
    {
        FirstModelCandidate candidate = Hint("fixture/stale-rank", "discovered");
        candidate.Model.Id = "stale-rank";
        candidate.RuntimeRequirementState = "Unverified";
        var advice = new FirstModelAdvice
        {
            DiscoveryFirst = true, CatalogFreshness = "live", DiscoveryLastSuccessUtc = HintNow.AddMinutes(-5),
            Candidates = [candidate], RecommendedId = candidate.Model.Id
        };
        Assert.False(FirstModelStarterEligibility.CanRecommend(candidate));
        Assert.Empty(FirstModelRecommendationPresenter.PickDiscoveryHints(advice, HintNow));
        Assert.Empty(AutoSetupModelPicker.RankedCandidates(advice, new DateTimeOffset(HintNow)));
        var handoff = new FirstModelRecommendationPresenter.DisplayedHandoff(advice, candidate, corporate: false, HintNow);
        Assert.Equal(FirstModelRecommendationPresenter.FirstModelHandoff.Browse, handoff.Action);
        Assert.Same(candidate, FirstModelRecommendationPresenter.ResolveSelection(advice, candidate.Model.Id).Candidate);
    }

    [Fact]
    public void Current_distinct_parts_are_both_browsable_and_eligible_for_guided_review()
    {
        FirstModelCandidate model = Hint("fixture/split", "discovered");
        model.Model.ProviderFiles =
        [
            new() { Path = "quant/model-00001-of-00002.gguf", SizeBytes = Gb / 2, Sha256 = new string('a', 64) },
            new() { Path = "quant/model-00002-of-00002.gguf", SizeBytes = Gb / 2, Sha256 = new string('b', 64) }
        ];
        var advice = new FirstModelAdvice
        {
            DiscoveryFirst = true, CatalogFreshness = "live", DiscoveryLastSuccessUtc = HintNow.AddMinutes(-5),
            Candidates = [model]
        };
        Assert.Same(model, Assert.Single(FirstModelRecommendationPresenter.PickDiscoveryHints(advice, HintNow)));
        Assert.Same(model, Assert.Single(AutoSetupModelPicker.RankedCandidates(advice, new DateTimeOffset(HintNow))));
    }

    [Theory]
    [InlineData("quant/model-00002-of-00002.gguf", null)]
    [InlineData("quant/model.gguf", "quant/other.gguf")]
    [InlineData("quant/model-00001-of-00002.gguf", "other/model-00002-of-00002.gguf")]
    [InlineData("quant/model-00001-of-00002.gguf", "quant/other-00002-of-00002.gguf")]
    [InlineData("quant/model-00001-of-00003.gguf", "quant/model-00003-of-00003.gguf")]
    public void Exact_byte_totals_do_not_make_incomplete_or_unrelated_parts_a_guided_offer(string first, string? second)
    {
        FirstModelCandidate model = Hint("fixture/incomplete", "discovered");
        model.Model.ProviderFiles =
            [new() { Path = first, SizeBytes = second is null ? Gb : Gb / 2, Sha256 = new string('a', 64) }];
        if (second is not null)
            model.Model.ProviderFiles.Add(new() { Path = second, SizeBytes = Gb / 2, Sha256 = new string('b', 64) });
        var advice = new FirstModelAdvice
        {
            DiscoveryFirst = true, CatalogFreshness = "live", DiscoveryLastSuccessUtc = HintNow.AddMinutes(-5),
            Candidates = [model]
        };
        Assert.Empty(FirstModelRecommendationPresenter.PickDiscoveryHints(advice, HintNow));
        Assert.Empty(AutoSetupModelPicker.RankedCandidates(advice, new DateTimeOffset(HintNow)));
        var handoff = new FirstModelRecommendationPresenter.DisplayedHandoff(advice, model, corporate: false, HintNow);
        Assert.Equal(FirstModelRecommendationPresenter.FirstModelHandoff.Browse, handoff.Action);
    }

    [Fact]
    public void Offline_keeps_dated_cached_browsing_without_promoting_a_seed()
    {
        FirstModelCandidate cached = Hint("fixture/old", "discovered");
        cached.Model.ProviderObservedUtc = HintNow.AddDays(-30);
        var advice = new FirstModelAdvice
        {
            OfflineMode = true, DiscoveryLastSuccessUtc = HintNow.AddDays(-30), CatalogFreshness = "cached",
            Candidates = [Hint("fixture/seed", "curated"), cached]
        };
        Assert.Same(cached, Assert.Single(FirstModelRecommendationPresenter.PickDiscoveryHints(advice, HintNow)));
        advice.DiscoveryLastSuccessUtc = HintNow.AddDays(1);
        Assert.Empty(FirstModelRecommendationPresenter.PickDiscoveryHints(advice, HintNow));
    }

    [Theory]
    [InlineData(false, "Open Model Hub", "Saved model discovery updated on ")]
    [InlineData(true, "Apri il Model Hub", "Ricerca modelli salvata, aggiornata il ")]
    public void Offline_cached_best_fit_remains_browsable_but_is_not_selected_or_offered_as_a_download(
        bool italian, string action, string dated)
    {
        FirstModelCandidate cached = Hint("fixture/cached", "discovered");
        cached.Model.Id = "cached";
        cached.Model.Title = "Saved Candidate";
        cached.Model.ProviderObservedUtc = HintNow.AddDays(-2);
        var advice = new FirstModelAdvice
        {
            DiscoveryFirst = true, OfflineMode = true, CatalogFreshness = "cached",
            DiscoveryLastSuccessUtc = cached.Model.ProviderObservedUtc,
            RecommendedId = cached.Model.Id, Candidates = [cached]
        };

        Assert.Null(FirstModelRecommendationPresenter.PickRecommended(advice));
        Assert.Equal((null, false), FirstModelRecommendationPresenter.ResolveSelection(advice, explicitlySelectedId: null));
        Assert.Equal((null, false), FirstModelRecommendationPresenter.ResolveReviewedSelection(advice, reviewed: null));
        var handoff = new FirstModelRecommendationPresenter.DisplayedHandoff(advice, null, corporate: false, HintNow);
        Assert.Equal(FirstModelRecommendationPresenter.FirstModelHandoff.LocalPicker, handoff.Action);
        Assert.Equal(action, FirstModelRecommendationPresenter.GetModelButtonText(advice, italian));
        Assert.DoesNotContain(cached.Model.Title, FirstModelRecommendationPresenter.NoModelDescription(advice, italian, HintNow));
        Assert.Contains(dated, FirstModelRecommendationPresenter.OfflineDiscoveryDate(advice, italian, HintNow));
        Assert.Same(cached, Assert.Single(FirstModelRecommendationPresenter.PickDiscoveryHints(advice, HintNow)));
        Assert.Equal(StartChatOfferPresentation.SavedDiscovery,
            FirstModelRecommendationPresenter.ClassifyStartChatOffer(advice, cached.Model, HintNow));
        Assert.Equal((cached, true), FirstModelRecommendationPresenter.ResolveSelection(advice, cached.Model.Id));

        cached.IsInstalled = true;
        Assert.Same(cached, FirstModelRecommendationPresenter.PickRecommended(advice));
        Assert.Equal((cached, false), FirstModelRecommendationPresenter.ResolveSelection(advice, explicitlySelectedId: null));
    }

    [Fact]
    public void Empty_chat_and_onboarding_consume_the_same_presented_default_and_existing_browse_actions()
    {
        const string chat = "src/PaRuX.App/Views/ChatView.SimpleMode.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, chat))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, chat));
        Assert.Contains("FirstModelRecommendationPresenter.GetModelButtonText(advice, ChatItalian)", view);
        Assert.Contains("FirstModelRecommendationPresenter.NoModelDescription(advice, ChatItalian)", view);
        Assert.Contains("HomeSetup_Click(object sender, RoutedEventArgs e) => App.MainWin?.ShowModelHub()", view);

        string onboarding = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/OnboardingView.FirstModel.cs"));
        Assert.Contains("FirstModelRecommendationPresenter.ResolveReviewedSelection(advice, _explicitlySelectedFirstModel)", onboarding);
        Assert.Contains("new FirstModelRecommendationPresenter.DisplayedHandoff(advice, selected,", onboarding);
    }

    [Fact]
    public void Guided_start_and_onboarding_consume_the_discovery_first_owner_endpoint()
    {
        const string program = "src/PaRuX.Server/Program.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, program))) root = root.Parent;
        Assert.NotNull(root);
        string server = File.ReadAllText(Path.Combine(root.FullName, program));
        int begin = server.IndexOf("app.MapGet(\"/api/v1/models/recommended/for-this-pc\"", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int end = server.IndexOf("}).RequireDesktopOwner();", begin, StringComparison.Ordinal);
        Assert.True(end > begin);
        string endpoint = server[begin..end];
        Assert.Contains("discoveryCatalog = discovery.GetCatalog()", endpoint);
        Assert.Contains("FirstModelAdvice firstAdvice = FirstModelAdvisor.Advise", endpoint);
        Assert.Contains("DiscoveryCatalog = discoveryCatalog", endpoint);
        Assert.Contains("DiscoveryFirst = true", endpoint);
        Assert.Contains("return Results.Ok(firstAdvice)", endpoint);
        string Read(string relative) => File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App", relative));
        Assert.Contains("SendAsync<FirstModelAdvice>(HttpMethod.Get, \"/api/v1/models/recommended/for-this-pc\"", Read("Services/ModelDownloadClient.cs"));
        Assert.Contains("ModelDownloadClient.Current.GetAdviceForThisPcAsync", Read("Views/OnboardingView.FirstModel.cs"));
        Assert.Contains("ModelDownloadClient.Current.GetAdviceForThisPcAsync", Read("Views/ModelHubView.Start.cs"));
    }

    [Fact]
    public void Start_distinguishes_a_current_exact_review_from_saved_discovery_and_an_offline_example()
    {
        FirstModelCandidate live = Hint("fixture/live", "discovered");
        FirstModelCandidate seed = Hint("fixture/seed", "curated");
        live.Model.Id = "live";
        seed.Model.Id = "seed";
        var advice = new FirstModelAdvice
        {
            DiscoveryFirst = true, CatalogFreshness = "live", DiscoveryLastSuccessUtc = HintNow,
            Candidates = [live, seed]
        };

        Assert.Equal(StartChatOfferPresentation.Current,
            FirstModelRecommendationPresenter.ClassifyStartChatOffer(advice, live.Model, HintNow));
        Assert.Null(FirstModelRecommendationPresenter.ClassifyStartChatOffer(advice, seed.Model, HintNow));
        Assert.Null(FirstModelRecommendationPresenter.ClassifyStartChatOffer(advice, live.Model, HintNow.AddDays(2)));
        advice.OfflineMode = true;
        advice.CatalogFreshness = "stale";
        Assert.Equal(StartChatOfferPresentation.SavedDiscovery,
            FirstModelRecommendationPresenter.ClassifyStartChatOffer(advice, live.Model, HintNow.AddDays(2)));
        Assert.Null(FirstModelRecommendationPresenter.ClassifyStartChatOffer(advice, seed.Model, HintNow.AddDays(2)));
        // Offline Core intentionally does not bind publisher parts into a
        // download plan. The still-dated observation may remain a hint only.
        live.Model.ProviderFiles.Clear();
        live.Model.ProviderRevision = null;
        Assert.Equal(StartChatOfferPresentation.SavedDiscovery,
            FirstModelRecommendationPresenter.ClassifyStartChatOffer(advice, live.Model, HintNow.AddDays(2)));
        live.Model.ProviderObservedUtc = HintNow.AddTicks(1);
        Assert.Null(FirstModelRecommendationPresenter.ClassifyStartChatOffer(advice, live.Model, HintNow.AddDays(2)));
        live.Model.ProviderObservedUtc = HintNow.AddMinutes(-5);
        advice.CatalogFreshness = "unknown";
        Assert.Null(FirstModelRecommendationPresenter.ClassifyStartChatOffer(advice, live.Model, HintNow));
        advice.DiscoveryLastSuccessUtc = null;
        Assert.Equal(StartChatOfferPresentation.OfflineExample,
            FirstModelRecommendationPresenter.ClassifyStartChatOffer(advice, seed.Model, HintNow));
        Assert.Null(FirstModelRecommendationPresenter.ClassifyStartChatOffer(advice, live.Model, HintNow));
    }

    private static FirstModelCandidate Hint(string repo, string source) => new()
    {
        Rank = 100, Suitability = "FitsOnGpu", LicenseStatus = "permissive",
        Model = new RecommendedModel
        {
            HuggingFaceRepoId = repo, SourceKind = source, SizeBasis = "exact_hf_listing", RequiredBackend = "text",
            PublicUngatedVerified = true, ProviderObservedUtc = HintNow.AddMinutes(-5), EstimatedSizeBytes = Gb,
            ProviderRevision = new string('a', 40),
            ProviderFiles = [new() { Path = "quant/model.gguf", SizeBytes = Gb, Sha256 = new string('b', 64) }],
            ContentProfileId = ModelContentProfileIds.Standard, CapabilityIds = [ModelCapabilityIds.GeneralChat]
        }
    };

    [Theory]
    [InlineData("fresh", true)]
    [InlineData("installed", true)]
    [InlineData("legacy", true)]
    [InlineData("old-file", false)]
    [InlineData("old-catalogue", false)]
    [InlineData("cached", false)]
    [InlineData("no-pin", false)]
    [InlineData("unverified-access", false)]
    [InlineData("missing-backend", false)]
    [InlineData("disk-full", false)]
    [InlineData("quota-exceeded", false)]
    [InlineData("installable-backend", true)]
    public void Empty_chat_recommends_only_an_eligible_live_discovery_or_local_candidate(string scenario, bool recommended)
    {
        FirstModelCandidate candidate = Hint("fixture/starter", "discovered");
        candidate.Model.Id = "starter";
        candidate.Model.Title = "Fixture starter";
        var advice = new FirstModelAdvice
        {
            DiscoveryFirst = scenario != "legacy", CatalogFreshness = scenario == "cached" ? "cached" : "live",
            DiscoveryLastSuccessUtc = scenario == "old-catalogue" ? HintNow.AddHours(-25) : HintNow,
            RecommendedId = candidate.Model.Id, Candidates = [candidate], VramBytes = 16 * Gb
        };
        switch (scenario)
        {
            case "installed":
                candidate.IsInstalled = advice.OfflineMode = true;
                candidate.Model.ProviderFiles = [];
                break;
            case "legacy":
            case "no-pin":
                candidate.Model.ProviderFiles = [];
                break;
            case "old-file":
                candidate.Model.ProviderObservedUtc = HintNow.AddHours(-25);
                break;
            case "unverified-access":
                candidate.Model.PublicUngatedVerified = false;
                break;
            case "missing-backend":
                candidate.BackendAvailability = "unavailable";
                break;
            case "disk-full":
                candidate.DiskStatus = "not_enough_space";
                break;
            case "quota-exceeded":
                candidate.DiskStatus = "quota_exceeded";
                break;
            case "installable-backend":
                candidate.BackendAvailability = "installable";
                break;
        }

        string description = FirstModelRecommendationPresenter.NoModelDescription(advice, false, HintNow);
        Assert.Equal(recommended, description.Contains(scenario == "installed" ? "Already on this PC" : "Fits your 16 GB", StringComparison.Ordinal));
        var selected = FirstModelRecommendationPresenter.ResolveSelection(advice, candidate.Model.Id);
        Assert.True(selected.IsExplicit);
        Assert.Same(candidate, selected.Candidate);
    }

    [Fact]
    public void Recommended_candidate_is_preselected_with_a_plain_reason_in_both_languages()
    {
        FirstModelAdvice advice = Advice("FitsOnGpu");
        FirstModelCandidate? pick = FirstModelRecommendationPresenter.PickRecommended(advice);
        Assert.NotNull(pick);
        Assert.Equal("Recommended for your PC: Starter 8B. Fits your 16 GB graphics card (hardware-fit estimate).",
            FirstModelRecommendationPresenter.Headline(pick!, advice, italian: false));
        Assert.Equal("Consigliato per il tuo PC: Starter 8B. Entra nella tua scheda video da 16 GB (stima di compatibilità).",
            FirstModelRecommendationPresenter.Headline(pick!, advice, italian: true));
    }

    [Theory]
    [InlineData("TooLarge", 3, null)]
    [InlineData("FitsOnGpu", 0, null)]
    [InlineData("FitsOnGpu", 3, "NeedsRuntimeUpdate")]
    public void Nothing_is_preselected_when_the_pick_cannot_run_here(string suitability, int rank, string? runtimeState)
    {
        Assert.Null(FirstModelRecommendationPresenter.PickRecommended(Advice(suitability, rank, runtimeState)));
    }

    [Fact]
    public void Cpu_only_and_split_reasons_say_replies_are_slower_and_unknown_hardware_falls_back_to_the_core_reason()
    {
        FirstModelAdvice cpu = Advice("CpuOnly", vram: 0);
        Assert.Contains("without GPU acceleration", FirstModelRecommendationPresenter.Reason(cpu.Candidates[0], cpu, italian: false));
        Assert.Contains("senza accelerazione GPU", FirstModelRecommendationPresenter.Reason(cpu.Candidates[0], cpu, italian: true));
        FirstModelAdvice unknown = Advice("FitsOnGpu", vram: 0, ram: 0);
        Assert.Equal("raw core reason", FirstModelRecommendationPresenter.Reason(unknown.Candidates[0], unknown, italian: false));
    }

    [Theory]
    [InlineData(ModelContentProfileIds.Uncensored, ModelCapabilityIds.GeneralChat, "FitsOnGpu")]
    [InlineData(ModelContentProfileIds.Standard, ModelCapabilityIds.Coding, "FitsOnGpu")]
    [InlineData(ModelContentProfileIds.Standard, ModelCapabilityIds.GeneralChat, "Unknown")]
    [InlineData("unknown-profile", ModelCapabilityIds.GeneralChat, "FitsOnGpu")]
    public void Stale_recommended_id_cannot_preselect_an_ineligible_candidate(string profile, string capability, string fit)
    {
        FirstModelAdvice advice = Advice(fit);
        advice.Candidates[0].Model.ContentProfileId = profile;
        advice.Candidates[0].Model.CapabilityIds = [capability];
        Assert.Null(FirstModelRecommendationPresenter.PickRecommended(advice));
        Assert.DoesNotContain("Starter 8B", FirstModelRecommendationPresenter.GetModelButtonText(advice, italian: false));
        Assert.Contains("No general-chat starter is recommended", FirstModelRecommendationPresenter.NoModelDescription(advice, italian: false));
        Assert.Contains("Nessun modello di partenza consigliato", FirstModelRecommendationPresenter.NoModelDescription(advice, italian: true));
    }

    [Theory]
    [InlineData("FitsOnGpu")]
    [InlineData("SplitWithRam")]
    [InlineData("CpuOnly")]
    public void A_confirmed_fit_estimate_remains_eligible_on_all_supported_backends(string fit)
    {
        FirstModelAdvice advice = Advice(fit);
        Assert.Same(advice.Candidates[0], FirstModelRecommendationPresenter.PickRecommended(advice));
    }

    [Fact]
    public void Automatic_pick_tracks_new_hardware_advice_or_becomes_empty()
    {
        FirstModelAdvice advice = Advice("FitsOnGpu");
        var first = advice.Candidates[0];
        var next = new FirstModelCandidate
        {
            Model = new RecommendedModel { Id = "m2", Title = "Smaller model", CapabilityIds = [ModelCapabilityIds.GeneralChat] },
            Suitability = "CpuOnly",
            Rank = 100
        };

        Assert.Equal((first, false), FirstModelRecommendationPresenter.ResolveSelection(advice, explicitlySelectedId: null));
        advice.Candidates.Add(next);
        advice.RecommendedId = next.Model.Id;
        Assert.Equal((next, false), FirstModelRecommendationPresenter.ResolveSelection(advice, explicitlySelectedId: null));

        // Old core sends a stale recommendation even though its current fit is no longer valid.
        next.Suitability = "TooLarge";
        Assert.Equal((null, false), FirstModelRecommendationPresenter.ResolveSelection(advice, explicitlySelectedId: null));
        Assert.Equal((null, false), FirstModelRecommendationPresenter.ResolveSelection(null, explicitlySelectedId: null));
    }

    [Fact]
    public void Explicit_choice_uses_latest_evidence_even_if_no_longer_eligible_for_automatic_selection()
    {
        FirstModelAdvice earlier = Advice("FitsOnGpu");
        FirstModelCandidate old = earlier.Candidates[0];
        FirstModelAdvice current = Advice("TooLarge", rank: 0);
        FirstModelCandidate refreshed = current.Candidates[0];
        refreshed.Reason = "No longer fits in the current budget.";
        current.RecommendedId = null;

        var manual = FirstModelRecommendationPresenter.ResolveSelection(current, old.Model.Id);
        Assert.True(manual.IsExplicit);
        Assert.Same(refreshed, manual.Candidate);
        Assert.NotSame(old, manual.Candidate);
        Assert.Contains("No longer fits", manual.Candidate!.Reason);
    }

    [Fact]
    public void An_explicit_choice_removed_from_the_shortlist_returns_to_the_current_default()
    {
        FirstModelAdvice updated = Advice("CpuOnly");
        Assert.Equal((updated.Candidates[0], false), FirstModelRecommendationPresenter.ResolveSelection(updated, "missing-model"));
        updated.RecommendedId = null;
        Assert.Equal((null, false), FirstModelRecommendationPresenter.ResolveSelection(updated, "missing-model"));
    }

    [Theory]
    [InlineData(false, "Already on this PC. No download is needed.", "Verify local Chat", "Use for Chat")]
    [InlineData(true, "Già presente su questo PC. Non serve scaricarlo.", "Verifica la Chat locale", "Usa per Chat")]
    public void Installed_model_without_a_repository_is_reported_as_present_not_verified(
        bool italian, string presence, string verify, string manualSettings)
    {
        var local = new FirstModelCandidate
        {
            Model = new RecommendedModel { Id = "managed-starter", Title = "Local model", HuggingFaceRepoId = string.Empty },
            IsInstalled = true,
            IsCurrentlyAssigned = true,
            AssignedRole = "standard"
        };
        var advice = new FirstModelAdvice { Candidates = new() { local } };
        Assert.Equal(presence, FirstModelRecommendationPresenter.Reason(local, advice, italian));
        string guidance = FirstModelRecommendationPresenter.InstalledChatGuidance(italian);
        Assert.Contains(verify, guidance);
        Assert.Contains(manualSettings, guidance);
    }
}
