using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class FirstModelRecommendationPresenterTests
{
    private const long Gb = 1024L * 1024 * 1024;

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
            DiscoveryLastSuccessUtc = DateTime.UnixEpoch
        };
        Assert.Contains(english, FirstModelRecommendationPresenter.NoRecommendationReason(advice, italian: false));
        Assert.Contains(italian, FirstModelRecommendationPresenter.NoRecommendationReason(advice, italian: true));
        Assert.Contains(english, FirstModelRecommendationPresenter.NoModelDescription(advice, italian: false));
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
            DiscoveryFirst = true, CatalogFreshness = "live", DiscoveryLastSuccessUtc = DateTime.UnixEpoch,
            Candidates = [first, second, unrelated]
        };
        Assert.Contains(english, FirstModelRecommendationPresenter.NoRecommendationReason(advice, italian: false));
        Assert.Contains(italian, FirstModelRecommendationPresenter.NoRecommendationReason(advice, italian: true));
        Assert.Null(FirstModelRecommendationPresenter.PickRecommended(advice));
        Assert.Equal("Get a model", FirstModelRecommendationPresenter.GetModelButtonText(advice, italian: false));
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
            advice.DiscoveryLastSuccessUtc = DateTime.UnixEpoch;
        FirstModelCandidate seed = Hint("fixture/seed", "curated");
        FirstModelCandidate live = Hint("fixture/live", "discovered");
        advice.Candidates = [seed, live];

        FirstModelCandidate[] result = FirstModelRecommendationPresenter.PickDiscoveryHints(advice);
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
            OfflineMode = true, DiscoveryLastSuccessUtc = DateTime.UnixEpoch,
            Candidates = [Hint("fixture/seed", "curated"), gated, unlicensed, illFit, blocked, unlisted, noDisk]
        };

        Assert.Empty(FirstModelRecommendationPresenter.PickDiscoveryHints(advice));
    }

    [Fact]
    public void Duplicate_quantizations_keep_the_best_core_rank_for_the_repository()
    {
        FirstModelCandidate weak = Hint("fixture/repo", "discovered");
        FirstModelCandidate strong = Hint("fixture/REPO", "discovered");
        strong.Rank = weak.Rank + 1;
        var advice = new FirstModelAdvice { DiscoveryLastSuccessUtc = DateTime.UnixEpoch, Candidates = [weak, strong] };
        Assert.Same(strong, Assert.Single(FirstModelRecommendationPresenter.PickDiscoveryHints(advice)));
    }

    private static FirstModelCandidate Hint(string repo, string source) => new()
    {
        Rank = 100, Suitability = "FitsOnGpu", LicenseStatus = "permissive",
        Model = new RecommendedModel
        {
            HuggingFaceRepoId = repo, SourceKind = source, SizeBasis = "exact_hf_listing", RequiredBackend = "text",
            ContentProfileId = ModelContentProfileIds.Standard, CapabilityIds = [ModelCapabilityIds.GeneralChat]
        }
    };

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
