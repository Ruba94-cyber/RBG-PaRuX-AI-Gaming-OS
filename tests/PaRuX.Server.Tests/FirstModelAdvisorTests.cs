using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// The first thing a new user needs is an answer to "which model do I download?", and the cost of
/// getting it wrong is concrete: a 16 GB download that swaps to disk, and a conclusion that local AI
/// is slow. So these tests pin the direction the arithmetic errs in, not just that it produces a
/// number - a machine that cannot run something must be told so before the download, and a first
/// suggestion must be a model somebody can actually hold a conversation with.
/// </summary>
[Collection("OverheadBenchmarkSerial")]
public sealed class FirstModelAdvisorTests
{
    private const long Gb = 1024L * 1024 * 1024;

    [Theory]
    // 4 GB of weights on a 16 GB card: fits with room for the KV cache and compute buffers.
    [InlineData(4, 16, 32, ModelSuitability.FitsOnGpu)]
    // 16 GB of weights on a 16 GB card does NOT fit - overhead is real, and this is the single most
    // common way a first download disappoints someone.
    [InlineData(16, 16, 32, ModelSuitability.SplitWithRam)]
    // No GPU, plenty of RAM: runs on the processor.
    [InlineData(4, 0, 32, ModelSuitability.CpuOnly)]
    // No GPU and not enough RAM either.
    [InlineData(30, 0, 16, ModelSuitability.TooLarge)]
    // Bigger than video memory and system RAM together.
    [InlineData(60, 8, 16, ModelSuitability.TooLarge)]
    public void A_model_is_classified_against_the_memory_that_will_actually_hold_it(
        int modelGb, int vramGb, int ramGb, ModelSuitability expected)
    {
        Assert.Equal(expected, FirstModelAdvisor.Classify(modelGb * Gb, vramGb * Gb, ramGb * Gb));
    }

    [Fact]
    public void Overhead_is_counted_so_a_model_the_size_of_the_card_is_not_promised_as_fitting()
    {
        // 12 GB of weights needs ~15 GB in practice. On a 16 GB card that fits; on a 14 GB one it
        // does not, and saying otherwise is the promise that breaks first.
        Assert.Equal(ModelSuitability.FitsOnGpu, FirstModelAdvisor.Classify(12 * Gb, 16 * Gb, 32 * Gb));
        Assert.NotEqual(ModelSuitability.FitsOnGpu, FirstModelAdvisor.Classify(12 * Gb, 14 * Gb, 32 * Gb));
    }

    [Fact]
    public void System_ram_is_not_counted_to_the_last_byte()
    {
        // 30 GB of weights on a 32 GB machine is not "fits in RAM": Windows, the browser and the
        // app itself are also in there.
        Assert.Equal(ModelSuitability.TooLarge, FirstModelAdvisor.Classify(30 * Gb, 0, 32 * Gb));
    }

    [Fact]
    public void A_zero_sized_model_is_unknown_rather_than_a_perfect_fit()
    {
        Assert.Equal(ModelSuitability.Unknown, FirstModelAdvisor.Classify(0, 16 * Gb, 32 * Gb));
    }

    [Fact]
    public void Reported_memory_sizes_do_not_wrap_around_the_fit_decision()
    {
        Assert.Equal(ModelSuitability.TooLarge,
            FirstModelAdvisor.Classify(long.MaxValue, 16 * Gb, 32 * Gb));
        Assert.Equal(ModelSuitability.SplitWithRam,
            FirstModelAdvisor.Classify(long.MaxValue / 2, long.MaxValue / 2, long.MaxValue));
    }

    // ---- the advice a person is shown ----

    [Fact]
    public void Plain_first_model_classification_matches_conservative_eight_gib_runtime_budget()
    {
        Assert.Equal(ModelSuitability.CpuOnly,
            FirstModelAdvisor.Classify(2 * Gb, 0, 8 * Gb));
        Assert.Equal(ModelSuitability.TooLarge,
            FirstModelAdvisor.Classify(4 * Gb, 0, 8 * Gb));
    }

    [Fact]
    public void Production_cpu_only_eight_gib_advice_does_not_offer_four_gib_weights_as_a_fit()
    {
        var machine = new RuntimeManagerStatus { RamTotalBytes = 8 * Gb };
        var inventory = new GpuInventoryStatus { Available = true, Source = "test-no-gpu" };
        var localModels = new List<ManagedModelInfo>
        {
            new() { FileName = "synthetic-small.gguf", FilePath = "synthetic-small.gguf", SizeBytes = 2 * Gb },
            new() { FileName = "synthetic-large.gguf", FilePath = "synthetic-large.gguf", SizeBytes = 4 * Gb }
        };

        FirstModelAdvice advice = FirstModelAdvisor.Advise(machine, inventory, localModels);

        Assert.False(advice.GpuDetected);
        Assert.Contains(advice.Candidates, item => item.Model.Id == "local:synthetic-small"
            && item.Suitability == nameof(ModelSuitability.CpuOnly));
        Assert.Contains(advice.Candidates, item => item.Model.Id == "local:synthetic-large"
            && item.Suitability == nameof(ModelSuitability.TooLarge));
    }

    [Fact]
    public void A_strong_gpu_gets_a_flagship_recommendation_that_names_the_hardware()
    {
        FirstModelAdvice advice = FirstModelAdvisor.Advise(16 * Gb, 32 * Gb, "NVIDIA GeForce RTX 5080");

        Assert.NotNull(advice.RecommendedId);
        // Measured on this exact class of PC (RTX 5080 16 GB): Qwen4-35B-A3B UD-IQ2_M runs fully on the GPU at 139 tokens/s; the 27B stays a
        // fitting alternative. The advice still says "fit estimate, not a task-quality winner".
        Assert.Equal("qwen4-35b-a3b", advice.RecommendedId);
        Assert.Contains(advice.Candidates, c => c.Model.Id == "qwen3-8-27b" && c.Suitability == nameof(ModelSuitability.FitsOnGpu));
        Assert.True(advice.GpuDetected);
        Assert.Contains("RTX 5080", advice.HardwareSummary, StringComparison.Ordinal);
        Assert.Contains("RTX 5080", advice.Headline, StringComparison.Ordinal);

        FirstModelCandidate best = advice.Candidates.First();
        Assert.Equal(advice.RecommendedId, best.Model.Id);
        Assert.Equal(nameof(ModelSuitability.FitsOnGpu), best.Suitability);
        Assert.Contains("UD-IQ2_M", best.Model.QuantHint, StringComparison.Ordinal);
        Assert.Contains("fit estimate, not a task-quality winner", advice.Headline, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(120d)]
    [InlineData(double.PositiveInfinity)]
    public void Historical_path_speed_cannot_rank_a_larger_installed_starter_as_the_fast_pick(double history)
    {
        var localModels = new[]
        {
            new ManagedModelInfo { FileName = "fixture-normal.gguf", FilePath = "fixture-normal.gguf", SizeBytes = 6 * Gb },
            new ManagedModelInfo { FileName = "fixture-replaced.gguf", FilePath = "fixture-replaced.gguf",
                SizeBytes = 4 * Gb, LastBenchmarkTokensPerSecond = history },
            new ManagedModelInfo { FileName = "fixture-small.gguf", FilePath = "fixture-small.gguf", SizeBytes = 2 * Gb }
        };
        FirstModelAdvice advice = FirstModelAdvisor.Advise(16 * Gb, 32 * Gb, "Fixture discrete GPU",
            localModels, catalog: []);
        Assert.All(advice.Candidates, candidate => Assert.Equal("FitsOnGpu", candidate.Suitability));
        FirstModelTierAlternative fast = Assert.Single(advice.Alternatives, candidate => candidate.Tier == "fast");
        Assert.Equal("local:fixture-small", fast.CandidateId);
        Assert.False(fast.HasMeasuredEvidence);
        FirstModelCandidate replaced = Assert.Single(advice.Candidates, c => c.Model.Id == "local:fixture-replaced");
        Assert.False(replaced.HasComparableBenchmark);
        Assert.Null(replaced.MeasuredTokensPerSecond);
        Assert.Equal(history, localModels[1].LastBenchmarkTokensPerSecond); // source history remains intact.
    }

    [Fact]
    public void A_laptop_with_no_gpu_is_pointed_at_something_it_can_actually_run()
    {
        FirstModelAdvice advice = FirstModelAdvisor.Advise(0, 16 * Gb, string.Empty);

        Assert.NotNull(advice.RecommendedId);
        Assert.False(advice.GpuDetected);
        Assert.Contains("processor", advice.HardwareSummary, StringComparison.OrdinalIgnoreCase);

        FirstModelCandidate best = advice.Candidates.First(c => c.Model.Id == advice.RecommendedId);
        Assert.NotEqual(nameof(ModelSuitability.TooLarge), best.Suitability);
        // Small enough to be sane on a CPU: the flagship is not the answer here.
        Assert.True(best.Model.EstimatedSizeBytes < 8 * Gb,
            "Recommended " + best.Model.Title + " to a machine with no GPU.");
    }

    [Fact]
    public void An_uncensored_build_is_never_the_first_thing_suggested()
    {
        // It is a deliberate later choice. Leading with it on first run is a product deciding
        // something about its user that its user has not said.
        foreach (long vram in new[] { 0, 8 * Gb, 16 * Gb, 24 * Gb })
        {
            FirstModelAdvice advice = FirstModelAdvisor.Advise(vram, 32 * Gb, "GPU");
            RecommendedModel recommended = advice.Candidates.First(c => c.Model.Id == advice.RecommendedId).Model;
            Assert.DoesNotContain("uncensored", recommended.Category, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void A_general_chat_model_outranks_a_specialist_at_the_same_fit()
    {
        // Handing somebody a coding-only model as their first download teaches them that local AI
        // cannot hold a conversation.
        FirstModelAdvice advice = FirstModelAdvisor.Advise(24 * Gb, 64 * Gb, "GPU");
        RecommendedModel recommended = advice.Candidates.First(c => c.Model.Id == advice.RecommendedId).Model;

        Assert.DoesNotContain("Coding", recommended.Category, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Models_this_machine_cannot_run_are_still_listed_so_the_limit_is_visible()
    {
        FirstModelAdvice advice = FirstModelAdvisor.Advise(4 * Gb, 8 * Gb, "GPU");

        Assert.Equal(RecommendedModelsService.List.Count, advice.Candidates.Count);
        Assert.Contains(advice.Candidates, c => c.Suitability == nameof(ModelSuitability.TooLarge));
        // And they sort last, so the list still opens on something usable.
        Assert.NotEqual(nameof(ModelSuitability.TooLarge), advice.Candidates.First().Suitability);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public void Discovery_first_setup_shows_seeds_only_as_first_offline_examples(bool offline, int exampleCount)
    {
        FirstModelAdvice advice = DiscoveryFirstAdvice(offline, null);
        Assert.True(advice.DiscoveryFirst);
        Assert.Equal(exampleCount, advice.Candidates.Count);
        Assert.Null(advice.RecommendedId);
        Assert.Empty(advice.Alternatives);
    }

    [Theory]
    [InlineData(0L, false)]
    [InlineData(2L, true)]
    [InlineData(64L, false)]
    public void Offline_discovery_remains_browsable_without_recommending_noninstalled_rows(
        long installedSizeGib, bool canRecommendLocal)
    {
        ModelDiscoveryCandidate file = PublishedRow("fixture/llama-8b", 'a');
        ManagedModelInfo[] local = installedSizeGib == 0 ? [] : [new()
        {
            FileName = "local-4b.gguf", FilePath = "local-4b.gguf", SizeBytes = installedSizeGib * Gb
        }];
        FirstModelAdvice advice = DiscoveryFirstAdvice(true, PublishedCatalog(file), local);

        FirstModelCandidate saved = Assert.Single(advice.Candidates, c => !c.IsInstalled);
        Assert.Equal("cached", advice.CatalogFreshness);
        Assert.Equal(PublishedDate, advice.DiscoveryLastSuccessUtc);
        Assert.Empty(saved.Model.ProviderFiles);
        Assert.Same(saved, Assert.Single(
            PaRuX.Services.FirstModelRecommendationPresenter.PickDiscoveryHints(advice, PublishedDate)));
        Assert.Null(saved.RecommendedTier);
        Assert.All(advice.Alternatives, row => Assert.True(row.IsInstalled));
        if (canRecommendLocal)
        {
            Assert.Equal(Assert.Single(advice.Candidates, c => c.IsInstalled).Model.Id, advice.RecommendedId);
            Assert.Single(advice.Alternatives);
        }
        else
        {
            Assert.Null(advice.RecommendedId);
            Assert.Empty(advice.Alternatives);
            Assert.Contains("offline", advice.Headline, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_current_publisher_pin_is_used_even_when_a_legacy_seed_names_the_same_repository()
    {
        ModelDiscoveryCandidate file = PublishedRow("fixture/llama-8b", 'a');
        FirstModelAdvice advice = DiscoveryFirstAdvice(false, PublishedCatalog(file));
        FirstModelCandidate candidate = Assert.Single(advice.Candidates);
        Assert.Equal("discovered", candidate.Model.SourceKind);
        Assert.Equal("Q4_K_M", candidate.Model.ChosenQuant);
        Assert.Equal(candidate.Model.Id, advice.RecommendedId);
        Assert.Equal(file.Revision, candidate.Model.ProviderRevision);
        RecommendedModelPublisherFile pin = Assert.Single(candidate.Model.ProviderFiles);
        Assert.Equal(file.RepoFilePath, pin.Path);
        Assert.Equal(file.DeclaredSizeBytes, pin.SizeBytes);
        Assert.Equal(file.DeclaredSha256, pin.Sha256);
    }

    [Theory]
    [InlineData("fresh", "live", true)]
    [InlineData("expiry-edge", "live", true)]
    [InlineData("failed", "stale", false)]
    [InlineData("exact-success-after-broad-failure", "stale", false)]
    [InlineData("old", "stale", false)]
    [InlineData("future", "stale", false)]
    [InlineData("missing", "curated_only", false)]
    [InlineData("unknown-timezone", "stale", false)]
    public void Fresh_text_row_does_not_override_an_unavailable_online_catalogue(
        string scenario, string freshness, bool allowed)
    {
        ModelDiscoveryCandidate file = PublishedRow("fixture/llama-8b", 'a');
        ModelDiscoveryCatalog catalog = PublishedCatalog(file);
        switch (scenario)
        {
            case "expiry-edge": catalog.LastBroadSuccessUtc = catalog.LastSuccessUtc = file.LastSeenUtc = PublishedDate.AddHours(-24); break;
            case "failed": catalog.LastErrorCode = "timeout"; break;
            case "exact-success-after-broad-failure":
                catalog.LastBroadSuccessUtc = PublishedDate.AddHours(-2);
                catalog.BroadRefreshFailed = true;
                break;
            case "old": catalog.LastSuccessUtc = PublishedDate.AddHours(-24).AddTicks(-1); break;
            case "future": catalog.LastSuccessUtc = PublishedDate.AddTicks(1); break;
            case "missing": catalog.LastSuccessUtc = null; break;
            case "unknown-timezone": catalog.LastSuccessUtc = DateTime.SpecifyKind(PublishedDate, DateTimeKind.Unspecified); break;
        }

        FirstModelAdvice advice = DiscoveryFirstAdvice(false, catalog);
        Assert.Equal(freshness, advice.CatalogFreshness);
        if (scenario is "missing" or "old")
        {
            // The existing inventory rule already excludes observations after (or without) a batch.
            Assert.Empty(advice.Candidates);
            Assert.Null(advice.RecommendedId);
            Assert.Empty(advice.Alternatives);
            return;
        }

        FirstModelCandidate candidate = Assert.Single(advice.Candidates); // still browsable.
        Assert.Equal(file.LastSeenUtc, candidate.Model.ProviderObservedUtc);
        Assert.Equal(allowed ? candidate.Model.Id : null, advice.RecommendedId);
        Assert.Equal(allowed, advice.Alternatives.Any(row => row.CandidateId == candidate.Model.Id));
    }

    [Theory]
    [InlineData("exact-only", false)]
    [InlineData("older-broad-new-exact", false)]
    [InlineData("invalid-broad-zone", false)]
    [InlineData("broad-after-latest", false)]
    [InlineData("fresh-broad-plus-exact", true)]
    public void Default_guided_advice_cannot_substitute_exact_metadata_for_broad_coverage(string scenario, bool allowed)
    {
        ModelDiscoveryCandidate file = PublishedRow("fixture/llama-8b", 'a');
        var catalog = PublishedCatalog(file);
        catalog.LastBroadSuccessUtc = scenario switch
        {
            "exact-only" => null,
            "older-broad-new-exact" => PublishedDate.AddHours(-25),
            "invalid-broad-zone" => DateTime.SpecifyKind(PublishedDate.AddHours(-1), DateTimeKind.Unspecified),
            "broad-after-latest" => PublishedDate.AddTicks(1),
            _ => PublishedDate.AddMinutes(-12)
        };

        FirstModelAdvice online = DiscoveryFirstAdvice(false, catalog);
        Assert.Equal(PublishedDate, online.DiscoveryLastSuccessUtc);
        Assert.Equal(allowed ? "live" : "stale", online.CatalogFreshness);
        FirstModelCandidate candidate = Assert.Single(online.Candidates);
        Assert.Equal(PublishedDate, candidate.Model.ProviderObservedUtc);
        Assert.Equal(allowed ? candidate.Model.Id : null, online.RecommendedId);
        Assert.Equal(allowed, online.Alternatives.Any(row => row.CandidateId == candidate.Model.Id));
        Assert.Equal(allowed, PaRuX.Services.FirstModelRecommendationPresenter.PickDiscoveryHints(online, PublishedDate)
            .Any(row => row.Model.Id == candidate.Model.Id));

        Assert.Equal(allowed, PaRuX.Services.AutoSetupModelPicker.RankedCandidates(online, new(PublishedDate))
            .Any(row => row.Model.Id == candidate.Model.Id));
        // The exact observed file stays browseable, and its own stamp, pins
        // and offline history do not claim that a broad search occurred.
        Assert.Equal(file.Revision, candidate.Model.ProviderRevision);
        Assert.Single(candidate.Model.ProviderFiles);
        FirstModelAdvice offline = DiscoveryFirstAdvice(true, catalog);
        Assert.Equal("cached", offline.CatalogFreshness);
        Assert.Equal(PublishedDate, offline.DiscoveryLastSuccessUtc);
        Assert.Null(offline.RecommendedId);
        Assert.Single(offline.Candidates);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unavailable_online_catalogue_does_not_hide_the_installed_local_fallback(bool exactSuccessAfterBroadFailure)
    {
        ModelDiscoveryCatalog catalog = PublishedCatalog(PublishedRow("fixture/llama-8b", 'a'));
        if (exactSuccessAfterBroadFailure)
        {
            catalog.LastBroadSuccessUtc = PublishedDate.AddHours(-2);
            catalog.BroadRefreshFailed = true;
        }
        else catalog.LastErrorCode = "timeout";
        FirstModelAdvice advice = DiscoveryFirstAdvice(false, catalog, [new ManagedModelInfo
        {
            FileName = "local-4b.gguf", FilePath = "local-4b.gguf", SizeBytes = 2 * Gb
        }]);
        FirstModelCandidate installed = Assert.Single(advice.Candidates, c => c.IsInstalled);
        Assert.Equal(installed.Model.Id, advice.RecommendedId);
        Assert.All(advice.Alternatives, row => Assert.True(row.IsInstalled));
    }

    [Fact]
    public void An_unusable_older_filename_cannot_hide_a_distinct_live_file_at_the_same_quantization()
    {
        ModelDiscoveryCandidate file = PublishedRow("fixture/llama-8b", 'a');
        FirstModelAdvice advice = DiscoveryFirstAdvice(false, PublishedCatalog(file), [new ManagedModelInfo
        {
            RepoId = file.RepoId, FileName = "llama-8b-old.Q4_K_M.gguf", FilePath = "llama-8b-old.Q4_K_M.gguf",
            SizeBytes = 64 * Gb, Quantization = "Q4_K_M"
        }]);

        Assert.Equal("TooLarge", Assert.Single(advice.Candidates, c => c.IsInstalled).Suitability);
        FirstModelCandidate recommendation = Assert.Single(advice.Candidates, c => !c.IsInstalled);
        Assert.Equal(recommendation.Model.Id, advice.RecommendedId);
        Assert.Equal("Q4_K_M", recommendation.Model.ChosenQuant);
        Assert.Equal(file.Revision, recommendation.Model.ProviderRevision);
        var selected = Assert.Single(recommendation.Model.ProviderFiles);
        Assert.Equal(file.RepoFilePath, selected.Path);
        Assert.Equal(file.DeclaredSha256, selected.Sha256);
    }

    [Theory]
    [InlineData("ordinary")]
    [InlineData("split-part")]
    [InlineData("projector")]
    public void An_occupied_managed_name_is_never_offered_as_a_new_guided_download(string collision)
    {
        ModelDiscoveryCandidate first = PublishedRow("fixture/llama-8b", 'a');
        var installed = new ManagedModelInfo
        {
            RepoId = "fixture/older-distinct-repository", FileName = "existing.Q8_0.gguf",
            FilePath = "existing.Q8_0.gguf", SizeBytes = 64 * Gb, Quantization = "Q8_0"
        };
        var publisherFiles = new List<ModelDiscoveryCandidate> { first };
        if (collision == "split-part")
        {
            first.RepoFilePath = "split/llama-8b-Q4_K_M-00001-of-00002.gguf";
            var last = PublishedRow(first.RepoId, 'a');
            last.Key = new string('b', 64);
            last.RepoFilePath = "split/llama-8b-Q4_K_M-00002-of-00002.gguf";
            publisherFiles.Add(last);
            installed.SplitSet = new ManagedModelSplitInfo
            {
                Complete = true, PartCount = 2,
                PartFileNames = ["existing.Q8_0.gguf", "LLAMA-8B-Q4_K_M-00002-OF-00002.GGUF"]
            };
        }
        else if (collision == "projector")
        {
            installed.ProjectorFileName = first.RepoFilePath.ToUpperInvariant();
        }
        else
        {
            installed.FileName = first.RepoFilePath.ToUpperInvariant();
        }
        var control = DiscoveryFirstAdvice(false, PublishedCatalog(publisherFiles.ToArray()));
        Assert.Equal(publisherFiles.Count, Assert.Single(control.Candidates).Model.ProviderFiles.Count);
        Assert.NotNull(control.RecommendedId);

        FirstModelAdvice advice = DiscoveryFirstAdvice(false, PublishedCatalog(publisherFiles.ToArray()), [installed]);
        Assert.True(Assert.Single(advice.Candidates).IsInstalled);
        Assert.Null(advice.RecommendedId);
    }

    [Fact]
    public void A_small_below_floor_file_is_visible_but_never_preselected_for_setup()
    {
        ModelDiscoveryCandidate file = PublishedRow("fixture/llama-8b", 'a');
        file.RepoFilePath = "llama-8b.Q2_K.gguf";
        file.DeclaredSizeBytes = Gb;
        FirstModelAdvice advice = DiscoveryFirstAdvice(false, PublishedCatalog(file));
        FirstModelCandidate candidate = Assert.Single(advice.Candidates);
        Assert.Equal("Q2_K", candidate.Model.ChosenQuant);
        Assert.Equal(0, candidate.Rank);
        Assert.Null(advice.RecommendedId);
    }

    [Fact]
    public void Public_signals_break_fit_ties_but_never_turn_an_oversized_model_into_a_pick()
    {
        ModelDiscoveryCandidate popular = PublishedRow("fixture/llama-popular-8b", 'a');
        popular.PublisherDownloads = 999_999;
        popular.PublisherUpdatedUtc = PublishedDate;
        ModelDiscoveryCandidate trending = PublishedRow("fixture/llama-trending-8b", 'b');
        trending.DiscoveryCohorts = ["trending"];
        trending.PublisherUpdatedUtc = PublishedDate.AddDays(-1);
        ModelDiscoveryCandidate bigger = PublishedRow("fixture/llama-oversized-8b", 'c');
        bigger.DiscoveryCohorts = ["trending"];
        bigger.PublisherUpdatedUtc = PublishedDate;
        bigger.DeclaredSizeBytes = 100 * Gb;
        ModelDiscoveryCandidate old = PublishedRow("fixture/llama-old-trending-8b", 'd');
        old.DiscoveryCohorts = ["trending"];
        old.PublisherUpdatedUtc = PublishedDate.AddYears(-1);

        var catalog = PublishedCatalog(popular, trending, bigger, old);
        catalog.LastBroadSuccessUtc = trending.LastSeenUtc;
        catalog.UnavailableBroadCohorts = [];
        catalog.IncompleteBroadRepositoryCohorts = [];
        foreach (var row in new[] { trending, bigger, old })
        {
            row.TrendingFeedPosition = 1;
            row.TrendingFeedRevision = row.Revision;
        }
        FirstModelAdvice advice = DiscoveryFirstAdvice(false, catalog);
        Assert.Equal(new[] { trending.RepoId, old.RepoId, popular.RepoId, bigger.RepoId },
            advice.Candidates.Select(c => c.Model.HuggingFaceRepoId));
        FirstModelCandidate first = advice.Candidates[0];
        Assert.Equal(first.Model.Id, advice.RecommendedId);
        Assert.False(first.HasComparableBenchmark);
        Assert.False(first.HasComparableQualityEvidence);

        // A stored unbound or differently bound label still leaves the exact
        // fitting file available; it cannot win the Trending tie.
        trending.TrendingFeedRevision = new string('e', 40);
        old.TrendingFeedRevision = null;
        var unbound = DiscoveryFirstAdvice(false, catalog);
        Assert.Equal(popular.RepoId, unbound.Candidates[0].Model.HuggingFaceRepoId);
        Assert.All(unbound.Candidates.Where(c => c.Model.HuggingFaceRepoId is not null
            && (c.Model.HuggingFaceRepoId == trending.RepoId || c.Model.HuggingFaceRepoId == old.RepoId)),
            c => Assert.False(c.Model.PublisherTrending));
    }

    [Fact]
    public void Incomplete_or_ambiguous_newest_pins_do_not_fall_back_to_old_files_or_seeds()
    {
        var old = PublishedRow("fixture/llama-8b", 'a');
        old.LastSeenUtc = PublishedDate.AddDays(-1);
        var newest = PublishedRow(old.RepoId, 'b');
        newest.DeclaredSha256 = null;
        var ambiguousA = PublishedRow("fixture/llama-4b", 'c');
        var ambiguousB = PublishedRow(ambiguousA.RepoId, 'd');
        var unlicensed = PublishedRow("fixture/llama-7b", 'e');
        unlicensed.DeclaredLicense = null;
        var uncensored = PublishedRow("fixture/llama-3b-uncensored", 'f');

        FirstModelAdvice advice = DiscoveryFirstAdvice(true,
            PublishedCatalog(old, newest, ambiguousA, ambiguousB, unlicensed, uncensored));
        Assert.Empty(advice.Candidates);
        Assert.Null(advice.RecommendedId);
        Assert.Equal(PublishedDate, advice.DiscoveryLastSuccessUtc);
        Assert.Equal("cached", advice.CatalogFreshness);
    }

    [Theory]
    [InlineData(true, 0, true)]
    [InlineData(true, 1440, true)]
    [InlineData(true, 1441, false)]
    [InlineData(true, -1, false)]
    [InlineData(false, 0, false)]
    public void Discovery_first_online_requires_recent_row_level_public_ungated_proof(
        bool publicProof, int ageMinutes, bool recommended)
    {
        ModelDiscoveryCandidate file = PublishedRow("fixture/llama-8b", 'a');
        file.PublicUngatedVerified = publicProof;
        file.LastSeenUtc = PublishedDate.AddMinutes(-ageMinutes);
        ModelDiscoveryCatalog catalog = PublishedCatalog(file);
        // A refresh of a different repository can move the catalogue clock without refreshing this row.
        catalog.LastSuccessUtc = PublishedDate;

        FirstModelAdvice advice = DiscoveryFirstAdvice(false, catalog);

        if (ageMinutes < 0)
        {
            Assert.Empty(advice.Candidates);
            Assert.Null(advice.RecommendedId);
            return;
        }

        FirstModelCandidate candidate = Assert.Single(advice.Candidates);
        Assert.Equal(publicProof, candidate.Model.PublicUngatedVerified);
        Assert.Equal(publicProof ? file.LastSeenUtc : (DateTime?)null, candidate.Model.ProviderObservedUtc);
        Assert.Equal(recommended ? candidate.Model.Id : null, advice.RecommendedId);
    }

    [Fact]
    public void Discovery_first_binds_every_part_in_the_exact_selected_quantisation_only()
    {
        ModelDiscoveryCandidate part1 = PublishedRow("fixture/llama-8b", 'a');
        part1.RepoFilePath = "Q4_K_M/llama-8b-00001-of-00002.gguf";
        part1.DeclaredSizeBytes = Gb;
        ModelDiscoveryCandidate part2 = PublishedRow(part1.RepoId, 'a');
        part2.Key = new string('b', 64);
        part2.RepoFilePath = "Q4_K_M/llama-8b-00002-of-00002.gguf";
        part2.DeclaredSha256 = new string('b', 64);
        // This valid variant remains listed, but is too big to become the chosen one on this PC.
        ModelDiscoveryCandidate other = PublishedRow(part1.RepoId, 'a');
        other.Key = new string('c', 64);
        other.RepoFilePath = "llama-8b.Q8_0.gguf";
        other.DeclaredSizeBytes = 100 * Gb;

        FirstModelAdvice advice = DiscoveryFirstAdvice(false, PublishedCatalog(part2, other, part1));

        FirstModelCandidate candidate = Assert.Single(advice.Candidates);
        Assert.Equal(candidate.Model.Id, advice.RecommendedId);
        Assert.Equal("Q4_K_M", candidate.Model.ChosenQuant);
        Assert.Equal(part1.Revision, candidate.Model.ProviderRevision);
        Assert.Equal(new[] { part1.RepoFilePath, part2.RepoFilePath }, candidate.Model.ProviderFiles.Select(pin => pin.Path));
        Assert.Equal(new[] { Gb, 2 * Gb }, candidate.Model.ProviderFiles.Select(pin => pin.SizeBytes));
        Assert.Equal(new[] { part1.DeclaredSha256, part2.DeclaredSha256 }, candidate.Model.ProviderFiles.Select(pin => pin.Sha256));
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, true, true)]
    [InlineData(false, false, true, false)]
    [InlineData(true, true, false, false)]
    public void Guided_setup_requires_public_proof_only_from_all_exact_selected_parts(
        bool firstVerified, bool split, bool secondVerified, bool offered)
    {
        ModelDiscoveryCandidate selected = PublishedRow("fixture/llama-8b", 'a');
        selected.PublicUngatedVerified = firstVerified;
        selected.DeclaredSizeBytes = Gb;
        ModelDiscoveryCandidate unselected = PublishedRow(selected.RepoId, 'a');
        unselected.Key = new string('b', 64);
        unselected.RepoFilePath = "llama-8b.Q8_0.gguf";
        unselected.DeclaredSizeBytes = 100 * Gb;
        unselected.DeclaredSha256 = new string('b', 64);
        // Positive split case proves that every selected part is public; the
        // unrelated bigger quant may remain browseable without access proof.
        unselected.PublicUngatedVerified = !offered;
        var rows = new List<ModelDiscoveryCandidate> { selected, unselected };
        if (split)
        {
            selected.RepoFilePath = "Q4_K_M/llama-8b-00001-of-00002.gguf";
            ModelDiscoveryCandidate secondPart = PublishedRow(selected.RepoId, 'a');
            secondPart.Key = new string('c', 64);
            secondPart.RepoFilePath = "Q4_K_M/llama-8b-00002-of-00002.gguf";
            secondPart.DeclaredSha256 = new string('c', 64);
            secondPart.PublicUngatedVerified = secondVerified;
            rows.Add(secondPart);
        }

        FirstModelAdvice advice = DiscoveryFirstAdvice(false, PublishedCatalog(rows.ToArray()));
        FirstModelCandidate candidate = Assert.Single(advice.Candidates);
        Assert.Equal("Q4_K_M", candidate.Model.ChosenQuant);
        if (!offered)
        {
            Assert.Null(advice.RecommendedId);
            Assert.Null(candidate.Model.ProviderRevision);
            Assert.Empty(candidate.Model.ProviderFiles);
            return;
        }

        Assert.Equal(candidate.Model.Id, advice.RecommendedId);
        Assert.True(candidate.Model.PublicUngatedVerified);
        Assert.Equal(selected.LastSeenUtc, candidate.Model.ProviderObservedUtc);
        Assert.Equal(selected.Revision, candidate.Model.ProviderRevision);
        Assert.Equal(split ? 2 : 1, candidate.Model.ProviderFiles.Count);
        Assert.Equal(selected.RepoFilePath, candidate.Model.ProviderFiles[0].Path);
        Assert.DoesNotContain(candidate.Model.ProviderFiles, part => part.Path == unselected.RepoFilePath);
    }

    [Theory]
    [InlineData("zero-live-RAM", "IQ4_XS", "FitsOnGpu", true)]
    [InlineData("low-live-RAM", "IQ4_XS", "FitsOnGpu", true)]
    [InlineData("unknown-live-RAM", "IQ4_XS", "FitsOnGpu", true)]
    [InlineData("incomplete-full-set", "Q4_K_M", "SplitWithRam", true)]
    [InlineData("incomplete-and-zero-RAM", "Q4_K_M", "TooLarge", false)]
    [InlineData("below-floor", "Q4_K_M", "SplitWithRam", true)]
    [InlineData("storage-blocked", "IQ4_XS", "FitsOnGpu", false)]
    [InlineData("higher-variant-also-fits", "Q4_K_M", "FitsOnGpu", true)]
    public void Guided_quant_uses_the_same_conservative_full_file_fit_before_rank(
        string scenario, string quant, string suitability, bool recommended)
    {
        const string repo = "fixture/llama-8b";
        string alternateQuant = scenario == "below-floor" ? "IQ3_S" : "IQ4_XS";
        long higherTotal = scenario == "higher-variant-also-fits" ? 12 * Gb : 13 * Gb + Gb / 4;
        var higher = Parts("Q4_K_M", higherTotal, 'a', 'b');
        var alternate = Parts(alternateQuant, 11 * Gb, 'c', 'd');
        ModelDiscoveryCandidate[] Parts(string chosen, long total, char first, char second) =>
            new[] { first, second }.Select((digest, index) =>
            {
                var row = PublishedRow(repo, 'f');
                row.RepoFilePath = $"llama-8b.{chosen}-{index + 1:D5}-of-00002.gguf";
                row.DeclaredSizeBytes = total / 2;
                row.DeclaredSha256 = new string(digest, 64);
                row.Key = ModelDiscoveryIdentity.Key(repo, row.Revision, row.RepoFilePath);
                row.PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(repo, row.Revision, row.RepoFilePath);
                return row;
            }).ToArray();

        var rows = higher.Concat(scenario.StartsWith("incomplete", StringComparison.Ordinal)
            ? alternate.Take(1) : alternate).ToArray();
        long? liveRam = scenario switch
        {
            "zero-live-RAM" or "incomplete-and-zero-RAM" => 0,
            "unknown-live-RAM" => null,
            _ => 2 * Gb
        };
        FirstModelAdvice advice = FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            DiscoveryFirst = true, DiscoveryCatalog = PublishedCatalog(rows), Clock = new FixedAdviceClock(),
            Status = new RuntimeManagerStatus
            {
                RamTotalBytes = 32 * Gb, RamAvailableBytes = liveRam,
                Backends = [new RuntimeBackendStatus { Backend = "text-cuda", Installed = true }]
            },
            Inventory = new GpuInventoryStatus
            {
                Available = true, Source = "fixture",
                Adapters = [new GpuAdapterStatus { Name = "Synthetic dedicated adapter", VendorId = 0x10de, DedicatedVideoMemoryBytes = 16 * Gb }]
            },
            StorageBudget = scenario == "storage-blocked" ? new AiStorageBudgetStatus
            {
                LimitBytes = 100 * Gb, DestinationFreeBytes = 10 * Gb, QuotaHeadroomBytes = 100 * Gb
            } : null,
            Catalog = []
        });

        var candidate = Assert.Single(advice.Candidates);
        Assert.Equal(quant, candidate.Model.ChosenQuant);
        Assert.Equal(suitability, candidate.Suitability);
        Assert.Equal(recommended ? candidate.Model.Id : null, advice.RecommendedId);
        Assert.Equal(recommended,
            PaRuX.Services.FirstModelRecommendationPresenter.PickDiscoveryHints(advice, PublishedDate).Contains(candidate));
        Assert.Equal(recommended,
            PaRuX.Services.AutoSetupModelPicker.RankedCandidates(advice, new(PublishedDate)).Contains(candidate));
        Assert.False(candidate.HasComparableBenchmark);
        if (scenario == "incomplete-and-zero-RAM")
            Assert.Empty(candidate.Model.ProviderFiles);
        else
        {
            var expected = quant == "Q4_K_M" ? higher : alternate;
            Assert.Equal(expected.Select(part => part.RepoFilePath), candidate.Model.ProviderFiles.Select(part => part.Path));
            Assert.Equal(expected.Select(part => part.DeclaredSha256), candidate.Model.ProviderFiles.Select(part => part.Sha256));
            Assert.Equal(expected[0].Revision, candidate.Model.ProviderRevision);
        }
        if (scenario == "storage-blocked") Assert.Equal("not_enough_space", candidate.DiskStatus);
    }

    [Theory]
    [InlineData("llama-8b.Q4_K_M.gguf", "mit", false)]
    [InlineData("llama-8b-reranker.Q4_K_M.gguf", "apache-2.0", false)]
    [InlineData("llama-8b.Q4_K_M.gguf", "Apache-2.0 ", true)]
    public void Fitting_publisher_file_cannot_borrow_the_representative_files_policy_claims(
        string selectedFile, string? declaredLicense, bool recommendable)
    {
        ModelDiscoveryCandidate selected = PublishedRow("fixture/llama-8b", 'a');
        selected.RepoFilePath = selectedFile;
        selected.DeclaredLicense = declaredLicense;
        ModelDiscoveryCandidate larger = PublishedRow(selected.RepoId, 'a');
        larger.Key = new string('b', 64);
        larger.RepoFilePath = "llama-8b.Q8_0.gguf";
        larger.DeclaredSizeBytes = 100 * Gb;
        larger.DeclaredSha256 = new string('b', 64);

        FirstModelAdvice advice = DiscoveryFirstAdvice(false, PublishedCatalog(larger, selected));

        FirstModelCandidate candidate = Assert.Single(advice.Candidates);
        Assert.Equal("Q4_K_M", candidate.Model.ChosenQuant);
        if (!recommendable)
        {
            Assert.Null(advice.RecommendedId);
            Assert.False(FirstModelStarterEligibility.CanRecommend(candidate));
            Assert.Empty(PaRuX.Services.FirstModelRecommendationPresenter.PickDiscoveryHints(advice, PublishedDate));
            Assert.Contains("review it manually", candidate.Reason);
            Assert.Null(candidate.Model.ProviderRevision);
            Assert.Empty(candidate.Model.ProviderFiles);
        }
        else
        {
            Assert.True(FirstModelStarterEligibility.CanRecommend(candidate));
            Assert.Same(candidate, Assert.Single(
                PaRuX.Services.FirstModelRecommendationPresenter.PickDiscoveryHints(advice, PublishedDate)));
            Assert.Equal(candidate.Model.Id, advice.RecommendedId);
            Assert.Equal(selected.Revision, candidate.Model.ProviderRevision);
            Assert.Equal(selectedFile, Assert.Single(candidate.Model.ProviderFiles).Path);
        }
    }

    [Theory]
    [InlineData("llama", "flint", true)]
    [InlineData("flint", "llama", false)]
    [InlineData(null, "flint", true)]
    public void Guided_runtime_fit_describes_the_selected_file_not_its_larger_sibling(
        string? chosenArchitecture, string siblingArchitecture, bool recommended)
    {
        ModelDiscoveryCandidate selected = PublishedRow("fixture/llama-8b", 'a');
        selected.DeclaredArchitecture = chosenArchitecture;
        ModelDiscoveryCandidate larger = PublishedRow(selected.RepoId, 'a');
        larger.Key = new string('b', 64);
        larger.RepoFilePath = "llama-8b.Q8_0.gguf";
        larger.DeclaredSizeBytes = 100 * Gb;
        larger.DeclaredSha256 = new string('b', 64);
        larger.DeclaredArchitecture = siblingArchitecture;

        FirstModelAdvice advice = DiscoveryFirstAdvice(false, PublishedCatalog(larger, selected));
        FirstModelCandidate candidate = Assert.Single(advice.Candidates);
        Assert.Equal("Q4_K_M", candidate.Model.ChosenQuant);
        Assert.Equal(chosenArchitecture, candidate.Model.Architecture);
        Assert.Equal(selected.RepoFilePath, Assert.Single(candidate.Model.ProviderFiles).Path);
        Assert.Equal(recommended ? candidate.Model.Id : null, advice.RecommendedId);
        Assert.Equal(recommended ? null : "NeedsUserAction", candidate.RuntimeRequirementState);
    }

    [Theory]
    [InlineData("absent", "b13035", "Unverified", false)]
    [InlineData("auxiliary-only", "b13035", "Unverified", false)]
    [InlineData("uninspectable", "b13035", "Unverified", false)]
    [InlineData("uninspectable", "b10549", "NeedsRuntimeUpdate", false)]
    [InlineData("canonical", "b10549", "Satisfied", true)]
    [InlineData("multi", "b13035", "Unverified", false)]
    [InlineData("novel-multi", "b13035", "Unverified", false)]
    [InlineData("novel-uninspectable", "b13035", "Unverified", false)]
    [InlineData("novel-canonical", "b13035", "Satisfied", true)]
    [InlineData("novel-no-runtime", "b13035", null, true)]
    [InlineData("legacy-multi", "b13035", null, true)]
    [InlineData("legacy-uninspectable", "b13035", null, true)]
    public void Guided_start_and_onboarding_consume_the_same_exact_runtime_observation(
        string fixture, string nominalBuild, string? expectedState, bool eligible)
    {
        string root = Path.Combine(Path.GetTempPath(), "parux-advice-runtime-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            void WriteFixture(string name, string token, int padding = 70_000)
            {
                using var held = File.Create(Path.Combine(root, name));
                held.Write(new byte[padding]);
                held.Write(System.Text.Encoding.ASCII.GetBytes("\0" + token + "\0"));
            }
            string? architecture = fixture.StartsWith("novel-", StringComparison.Ordinal) ? "fixturefuture"
                : fixture.StartsWith("legacy-", StringComparison.Ordinal) ? null : "flint";
            bool readable = !fixture.EndsWith("uninspectable", StringComparison.Ordinal);
            WriteFixture("llama-server.exe", "server", readable ? 70_000 : 0);
            if (readable) WriteFixture("llama.dll", fixture.EndsWith("canonical", StringComparison.Ordinal)
                ? architecture! : "another-architecture");
            if (fixture == "auxiliary-only") WriteFixture("llama-addon.dll", "flint");

            var packages = new List<ComponentStatus>
            {
                new() { Id = "llama-server-cuda", Detected = true,
                    Path = Path.Combine(root, "llama-server.exe"), Ownership = ComponentOwnership.PARUX_MANAGED }
            };
            if (fixture.EndsWith("multi", StringComparison.Ordinal))
                packages.Add(new() { Id = "llama-server-vulkan", Detected = true,
                    Path = Path.Combine(root, "other", "llama-server.exe"), Ownership = ComponentOwnership.PARUX_MANAGED });

            if (fixture == "novel-no-runtime") packages.Clear();
            var offer = PublishedRow("fixture/llama-8b", 'a');
            offer.DeclaredArchitecture = architecture;
            FirstModelAdvice advice = DiscoveryFirstAdvice(false, PublishedCatalog(offer),
                runtime: InstalledRuntimeResolver.ResolveForStarter(packages, _ => nominalBuild));
            FirstModelCandidate candidate = Assert.Single(advice.Candidates);
            Assert.Equal(expectedState, candidate.RuntimeRequirementState);
            Assert.Equal(eligible, advice.RecommendedId == candidate.Model.Id);
            Assert.Equal(eligible, FirstModelStarterEligibility.CanRecommend(candidate));
            Assert.Equal(eligible, PaRuX.Services.FirstModelRecommendationPresenter.PickDiscoveryHints(advice, PublishedDate).Contains(candidate));
            Assert.Equal(eligible, PaRuX.Services.AutoSetupModelPicker.RankedCandidates(advice, new(PublishedDate)).Contains(candidate));
            Assert.Equal(offer.RepoFilePath, Assert.Single(candidate.Model.ProviderFiles).Path);
            Assert.Same(candidate, PaRuX.Services.FirstModelRecommendationPresenter.ResolveSelection(advice, candidate.Model.Id).Candidate);

            if (expectedState == "Unverified")
            {
                Assert.Equal("runtime_unverified", candidate.BackendAvailability);
                Assert.DoesNotContain("update", candidate.RuntimeRequirementMessage!, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("not verified", PaRuX.Services.FirstModelRecommendationPresenter.NoModelDescription(advice, false, PublishedDate)!,
                    StringComparison.OrdinalIgnoreCase);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("LLAMA", "llama ", true, "llama")]
    [InlineData(null, null, true, null)]
    [InlineData("llama", "flint", false, null)]
    [InlineData("llama", null, false, null)]
    [InlineData(null, "llama", false, null)]
    public void Guided_split_requires_consistent_architecture_evidence_in_the_exact_parts(
        string? firstArchitecture, string? secondArchitecture, bool recommended, string? presented)
    {
        ModelDiscoveryCandidate part1 = PublishedRow("fixture/llama-8b", 'a');
        part1.RepoFilePath = "Q4_K_M/llama-8b-00001-of-00002.gguf";
        part1.DeclaredArchitecture = firstArchitecture;
        ModelDiscoveryCandidate part2 = PublishedRow(part1.RepoId, 'a');
        part2.Key = new string('b', 64);
        part2.RepoFilePath = "Q4_K_M/llama-8b-00002-of-00002.gguf";
        part2.DeclaredSha256 = new string('b', 64);
        part2.DeclaredArchitecture = secondArchitecture;

        FirstModelAdvice advice = DiscoveryFirstAdvice(false, PublishedCatalog(part1, part2));
        FirstModelCandidate candidate = Assert.Single(advice.Candidates);
        Assert.Equal(presented, candidate.Model.Architecture);
        Assert.Equal(recommended ? candidate.Model.Id : null, advice.RecommendedId);
        Assert.Equal(recommended ? 2 : 0, candidate.Model.ProviderFiles.Count);
        if (!recommended) Assert.Contains("architecture information", candidate.Reason);
    }

    [Fact]
    public void A_split_starter_cannot_inherit_its_license_for_a_disputed_part()
    {
        ModelDiscoveryCandidate part1 = PublishedRow("fixture/llama-8b", 'a');
        part1.RepoFilePath = "Q4_K_M/llama-8b-00001-of-00002.gguf";
        ModelDiscoveryCandidate part2 = PublishedRow(part1.RepoId, 'a');
        part2.Key = new string('b', 64);
        part2.RepoFilePath = "Q4_K_M/llama-8b-00002-of-00002.gguf";
        part2.DeclaredSha256 = new string('b', 64);
        part2.DeclaredLicense = "mit";

        FirstModelAdvice advice = DiscoveryFirstAdvice(false, PublishedCatalog(part1, part2));

        Assert.Null(advice.RecommendedId);
        Assert.Empty(Assert.Single(advice.Candidates).Model.ProviderFiles);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_ambiguous_quantisation_set_name_across_directories_is_browseable_but_has_no_exact_pick(bool secondVerified)
    {
        ModelDiscoveryCandidate first = PublishedRow("fixture/llama-8b", 'a');
        first.RepoFilePath = "one/llama-8b.Q4_K_M.gguf";
        ModelDiscoveryCandidate second = PublishedRow(first.RepoId, 'a');
        second.Key = new string('b', 64);
        second.RepoFilePath = "two/llama-8b.Q4_K_M.gguf";
        second.DeclaredSha256 = new string('b', 64);
        second.PublicUngatedVerified = secondVerified;

        FirstModelAdvice advice = DiscoveryFirstAdvice(false, PublishedCatalog(first, second));

        FirstModelCandidate candidate = Assert.Single(advice.Candidates);
        Assert.Equal(2, candidate.Model.QuantVariants.Count);
        Assert.Equal(secondVerified, candidate.Model.PublicUngatedVerified);
        Assert.Null(candidate.Model.ProviderRevision);
        Assert.Empty(candidate.Model.ProviderFiles);
        Assert.Null(advice.RecommendedId);
    }

    [Theory]
    [InlineData("digest", true)]
    [InlineData("licence", true)]
    [InlineData("lane", true)]
    [InlineData("repo-alias", true)]
    [InlineData("other-directory", true)]
    [InlineData("older", false)]
    [InlineData("stale", false)]
    public void Saved_raw_roster_checks_flat_managed_destinations_before_admitting_exact_pins(
        string competingEvidence, bool ambiguous)
    {
        var directory = Directory.CreateTempSubdirectory("parux-text-roster-alias-");
        try
        {
            var first = PublishedRow("fixture/llama-8b", 'a');
            first.RepoFilePath = "weights/" + first.RepoFilePath;
            var alias = PublishedRow(first.RepoId, 'a');
            alias.RepoFilePath = first.RepoFilePath.ToUpperInvariant();
            var independent = PublishedRow(first.RepoId, 'a');
            independent.RepoFilePath = "weights/llama-8b.Q5_K_M.gguf";
            independent.DeclaredSha256 = new string('b', 64);
            independent.PublicUngatedVerified = true;

            switch (competingEvidence)
            {
                case "digest": alias.DeclaredSha256 = null; break;
                case "licence": alias.DeclaredLicense = null; break;
                case "lane": alias.DeclaredTags = ["abliterated"]; break;
                case "repo-alias":
                    alias.RepoId = first.RepoId.ToUpperInvariant();
                    alias.RepoFilePath = first.RepoFilePath;
                    alias.DeclaredSha256 = null;
                    break;
                case "other-directory":
                    alias.RepoFilePath = "another/" + first.RepoFilePath.Split('/')[^1];
                    alias.DeclaredSha256 = null;
                    break;
                case "older": alias.FirstSeenUtc = alias.LastSeenUtc = PublishedDate.AddHours(-1); break;
                case "stale": alias.Disposition = "stale"; break;
            }

            foreach (var row in new[] { first, alias, independent })
            {
                row.Key = ModelDiscoveryIdentity.Key(row.RepoId, row.Revision, row.RepoFilePath);
                row.PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(row.RepoId, row.Revision, row.RepoFilePath);
            }
            var store = new ModelDiscoveryCatalogStore(directory.FullName);
            store.Save(PublishedCatalog(first, alias));

            FirstModelAdvice advice = DiscoveryFirstAdvice(false, store.Load());
            FirstModelCandidate listed = Assert.Single(advice.Candidates);
            Assert.Equal("live", advice.CatalogFreshness);
            Assert.Equal(PublishedDate, advice.DiscoveryLastSuccessUtc);
            Assert.Contains(listed.Model.QuantVariants, variant => variant.Label == "Q4_K_M");
            if (ambiguous)
            {
                Assert.Null(advice.RecommendedId);
                Assert.Empty(listed.Model.ProviderFiles);
                Assert.Empty(advice.Alternatives);
            }
            else
            {
                Assert.Equal(listed.Model.Id, advice.RecommendedId);
                Assert.Equal(first.RepoFilePath, Assert.Single(listed.Model.ProviderFiles).Path);
            }

            FirstModelAdvice cached = DiscoveryFirstAdvice(true, store.Load());
            Assert.Equal("cached", cached.CatalogFreshness);
            Assert.Equal(PublishedDate, cached.DiscoveryLastSuccessUtc);
            var cachedModel = Assert.Single(cached.Candidates).Model;
            Assert.Contains(cachedModel.QuantVariants, variant => variant.Label == "Q4_K_M");
            Assert.Empty(cachedModel.ProviderFiles);

            if (ambiguous)
            {
                store.Save(PublishedCatalog(first, alias, independent));
                var recovered = DiscoveryFirstAdvice(false, store.Load());
                var only = Assert.Single(recovered.Candidates);
                Assert.Equal(only.Model.Id, recovered.RecommendedId);
                Assert.Equal(independent.RepoFilePath, Assert.Single(only.Model.ProviderFiles).Path);
                Assert.Contains(only.Model.QuantVariants, variant => variant.Label == "Q4_K_M");
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("case-alias", false)]
    [InlineData("other-directory", false)]
    [InlineData("distinct-destination", true)]
    [InlineData("other-repository", true)]
    [InlineData("prior-observation", true)]
    [InlineData("future-observation", true)]
    [InlineData("same-time-contradictory-revision", false)]
    [InlineData("latest-ignored-revision", false)]
    [InlineData("stale-revision", true)]
    [InlineData("ignored-only", false)]
    [InlineData("ignored-newer-with-installed", true)]
    public void Current_ignored_publisher_evidence_only_prevents_ambiguous_starter_recommendations(
        string scenario, bool recommends)
    {
        var root = Directory.CreateTempSubdirectory("parux-ignored-publisher-");
        try
        {
            var active = PublishedRow("fixture/llama-8b", 'a');
            active.RepoFilePath = "first/" + active.RepoFilePath;
            var excluded = PublishedRow(active.RepoId,
                scenario is "same-time-contradictory-revision" or "latest-ignored-revision" or "stale-revision"
                    or "ignored-newer-with-installed" ? 'b' : 'a');
            excluded.RepoFilePath = scenario switch
            {
                "case-alias" => active.RepoFilePath.ToUpperInvariant(),
                "distinct-destination" => "other/llama-8b.Q5_K_M.gguf",
                _ => "other/" + active.RepoFilePath.Split('/')[^1]
            };
            excluded.Disposition = scenario == "stale-revision" ? "stale" : "ignored";
            excluded.IgnoredUtc = excluded.Disposition == "ignored" ? PublishedDate : null;
            if (scenario == "other-repository") excluded.RepoId = "fixture/other-8b";
            if (scenario == "prior-observation") excluded.FirstSeenUtc = excluded.LastSeenUtc = PublishedDate.AddHours(-1);
            if (scenario == "future-observation") excluded.FirstSeenUtc = excluded.LastSeenUtc = PublishedDate.AddHours(1);
            if (scenario is "latest-ignored-revision" or "ignored-newer-with-installed")
                active.FirstSeenUtc = active.LastSeenUtc = PublishedDate.AddHours(-1);
            foreach (var row in new[] { active, excluded })
            {
                row.Key = ModelDiscoveryIdentity.Key(row.RepoId, row.Revision, row.RepoFilePath);
                row.PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(row.RepoId, row.Revision, row.RepoFilePath);
            }
            var store = new ModelDiscoveryCatalogStore(root.FullName);
            store.Save(scenario == "ignored-only" ? PublishedCatalog(excluded) : PublishedCatalog(active, excluded));

            ManagedModelInfo[]? installed = scenario == "ignored-newer-with-installed"
                ? [new() { FileName = "local-8b.Q4_K_M.gguf", FilePath = "local-8b.Q4_K_M.gguf",
                    RepoId = active.RepoId, SizeBytes = 2 * Gb, LastWriteTimeUtc = PublishedDate.AddDays(-1) }] : null;
            FirstModelAdvice online = DiscoveryFirstAdvice(false, store.Load(), installed);
            Assert.Equal(recommends, online.RecommendedId is not null);
            var proposed = online.Candidates.SelectMany(candidate => candidate.Model.ProviderFiles).ToArray();
            Assert.DoesNotContain(proposed, file => file.Path == excluded.RepoFilePath);
            if (installed is not null)
            {
                Assert.Single(online.Candidates);
                Assert.True(Assert.Single(online.Candidates).IsInstalled);
                Assert.Empty(proposed);
            }
            else if (recommends)
                Assert.Equal(active.RepoFilePath, Assert.Single(proposed).Path);
            else Assert.Empty(proposed);

            var cached = DiscoveryFirstAdvice(true, store.Load(), installed);
            Assert.Empty(cached.Candidates.SelectMany(candidate => candidate.Model.ProviderFiles));
            if (installed is null) Assert.Null(cached.RecommendedId);
            Assert.Equal(excluded.Disposition, store.Load().Candidates.Single(candidate => candidate.Key == excluded.Key).Disposition);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Missing_or_unpinned_split_parts_cannot_produce_a_recommendation()
    {
        ModelDiscoveryCandidate first = PublishedRow("fixture/llama-8b", 'a');
        first.RepoFilePath = "Q4_K_M/llama-8b-00001-of-00002.gguf";
        ModelDiscoveryCandidate second = PublishedRow(first.RepoId, 'a');
        second.Key = new string('b', 64);
        second.RepoFilePath = "Q4_K_M/llama-8b-00002-of-00002.gguf";
        second.DeclaredSha256 = null;

        Assert.Null(DiscoveryFirstAdvice(false, PublishedCatalog(first)).RecommendedId);
        Assert.Null(DiscoveryFirstAdvice(false, PublishedCatalog(first, second)).RecommendedId);
    }

    [Theory]
    [InlineData(true, false, "Q4_K_M")]
    [InlineData(false, false, null)]
    [InlineData(true, true, "Q5_K_M")]
    public void Guided_setup_ranks_only_exact_publisher_pins_without_hiding_advisory_variants(
        bool q4Verified, bool q5Verified, string? expectedQuant)
    {
        ModelDiscoveryCandidate q4 = PublishedRow("fixture/llama-8b", 'a');
        q4.PublicUngatedVerified = q4Verified;
        ModelDiscoveryCandidate q5 = PublishedRow(q4.RepoId, 'a');
        q5.Key = new string('b', 64);
        q5.RepoFilePath = "llama-8b.Q5_K_M.gguf";
        q5.DeclaredSizeBytes = 3 * Gb;
        q5.DeclaredSha256 = new string('b', 64);
        q5.PublicUngatedVerified = q5Verified;
        ModelDiscoveryCatalog catalog = PublishedCatalog(q4, q5);
        FirstModelAdvice advice = DiscoveryFirstAdvice(false, catalog);
        FirstModelCandidate candidate = Assert.Single(advice.Candidates);
        Assert.Equal(2, candidate.Model.QuantVariants.Count);

        if (expectedQuant is null)
        {
            Assert.False(candidate.Model.PublicUngatedVerified);
            Assert.Null(candidate.Model.ProviderObservedUtc);
            Assert.Empty(candidate.Model.ProviderFiles);
            Assert.Null(advice.RecommendedId);
        }
        else
        {
            ModelDiscoveryCandidate selected = expectedQuant == "Q4_K_M" ? q4 : q5;
            Assert.Equal(candidate.Model.Id, advice.RecommendedId);
            Assert.Equal(expectedQuant, candidate.Model.ChosenQuant);
            Assert.Equal(selected.Revision, candidate.Model.ProviderRevision);
            Assert.Equal(selected.LastSeenUtc, candidate.Model.ProviderObservedUtc);
            Assert.True(candidate.Model.PublicUngatedVerified);
            var pin = Assert.Single(candidate.Model.ProviderFiles);
            Assert.Equal(selected.RepoFilePath, pin.Path);
            Assert.Equal(selected.DeclaredSha256, pin.Sha256);
            Assert.Equal(selected.DeclaredSizeBytes, pin.SizeBytes);
        }
        FirstModelAdvice cached = DiscoveryFirstAdvice(true, catalog);
        Assert.Null(cached.RecommendedId);
        Assert.Empty(cached.Alternatives);
        Assert.Equal(2, Assert.Single(cached.Candidates).Model.QuantVariants.Count);
    }

    [Fact]
    public void A_legacy_catalog_row_without_the_additive_flag_does_not_claim_public_access()
    {
        ModelDiscoveryCandidate original = PublishedRow("fixture/llama-8b", 'a');
        var json = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(original))!.AsObject();
        Assert.True(json.Remove(nameof(ModelDiscoveryCandidate.PublicUngatedVerified)));
        var legacy = System.Text.Json.JsonSerializer.Deserialize<ModelDiscoveryCandidate>(json.ToJsonString())!;

        FirstModelAdvice advice = DiscoveryFirstAdvice(false, PublishedCatalog(legacy));

        Assert.False(Assert.Single(advice.Candidates).Model.PublicUngatedVerified);
        Assert.Null(advice.RecommendedId);
    }

    [Theory]
    [InlineData("feature-extraction", false)]
    [InlineData("sentence-similarity", false)]
    [InlineData("text-ranking", false)]
    [InlineData("text-generation", true)]
    [InlineData("text2text-generation", true)]
    [InlineData(null, true)]
    public void Guided_setup_requires_compatible_task_declaration_for_exact_standard_chat_artifact(string? pipeline, bool eligible)
    {
        ModelDiscoveryCandidate offer = PublishedRow("fixture/llama-8b", 'a');
        offer.DeclaredPipelineTag = pipeline;
        FirstModelAdvice advice = DiscoveryFirstAdvice(false, PublishedCatalog(offer));
        FirstModelCandidate candidate = Assert.Single(advice.Candidates);
        Assert.Equal(eligible, advice.RecommendedId == candidate.Model.Id);
        Assert.Equal(eligible, FirstModelStarterEligibility.CanRecommend(candidate));
        Assert.Equal(eligible, candidate.Model.ProviderFiles.Count == 1);
        Assert.NotEmpty(candidate.Model.QuantVariants);
        if (!eligible) Assert.Contains("incompatible task metadata", candidate.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void One_incompatible_publisher_part_does_not_authorize_its_split_or_discard_a_distinct_compatible_variant()
    {
        ModelDiscoveryCandidate part1 = PublishedRow("fixture/llama-8b", 'a');
        part1.RepoFilePath = "llama-8b.Q4_K_M-00001-of-00002.gguf";
        ModelDiscoveryCandidate part2 = PublishedRow(part1.RepoId, 'a');
        part2.RepoFilePath = "llama-8b.Q4_K_M-00002-of-00002.gguf";
        part2.DeclaredPipelineTag = "text-ranking";
        FirstModelAdvice splitOnly = DiscoveryFirstAdvice(false, PublishedCatalog(part1, part2));
        Assert.Null(splitOnly.RecommendedId);
        Assert.Empty(Assert.Single(splitOnly.Candidates).Model.ProviderFiles);

        ModelDiscoveryCandidate single = PublishedRow(part1.RepoId, 'a');
        single.RepoFilePath = "llama-8b.Q5_K_M.gguf";
        single.DeclaredPipelineTag = "text-generation";
        FirstModelAdvice withSingle = DiscoveryFirstAdvice(false, PublishedCatalog(part1, part2, single));
        var selected = Assert.Single(withSingle.Candidates);
        Assert.Equal(selected.Model.Id, withSingle.RecommendedId);
        Assert.Equal(single.RepoFilePath, Assert.Single(selected.Model.ProviderFiles).Path);
    }

    [Theory]
    [InlineData("exact", false)]
    [InlineData("different_revision", true)]
    [InlineData("different_digest", true)]
    [InlineData("different_url", true)]
    [InlineData("different_write_time", true)]
    [InlineData("disputed_digest", true)]
    [InlineData("case_alias_duplicate", true)]
    [InlineData("newer_revision", true)]
    [InlineData("ordinary_tags", true)]
    [InlineData("legacy", true)]
    [InlineData("assigned", true)]
    [InlineData("exact_pipeline", false)]
    [InlineData("pipeline_unmatched_digest", true)]
    [InlineData("pipeline_assigned", true)]
    public void Installed_starter_veto_uses_only_exact_matching_publisher_lane_evidence(string evidence, bool canRecommend)
    {
        ModelDiscoveryCandidate observed = PublishedRow("fixture/llama-8b", 'a');
        observed.Key = ModelDiscoveryIdentity.Key(observed.RepoId, observed.Revision, observed.RepoFilePath);
        observed.PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(observed.RepoId, observed.Revision, observed.RepoFilePath);
        if (evidence.Contains("pipeline", StringComparison.Ordinal))
            observed.DeclaredPipelineTag = "feature-extraction";
        else
            observed.DeclaredTags = ["uncensored"];
        const string fileName = "llama-8b.Q4_K_M.gguf";
        var provenance = new ModelDownloadProvenance
        {
            RepoId = observed.RepoId, Revision = observed.Revision, RepoFilePath = observed.RepoFilePath,
            PinnedSourceUrl = observed.PinnedUrl, SizeBytes = 2 * Gb, FileLastWriteUtc = PublishedDate.AddHours(-2),
            ExpectedSha256 = observed.DeclaredSha256, ComputedSha256 = observed.DeclaredSha256, IntegrityStatus = "verified"
        };
        var local = new ManagedModelInfo
        {
            FileName = fileName, FilePath = Path.Combine("fixtures", fileName), RepoId = observed.RepoId,
            SizeBytes = 2 * Gb, LastWriteTimeUtc = provenance.FileLastWriteUtc, Provenance = provenance
        };
        var rows = new List<ModelDiscoveryCandidate> { observed };
        switch (evidence)
        {
            case "different_revision":
                observed.Revision = new string('b', 40);
                observed.Key = ModelDiscoveryIdentity.Key(observed.RepoId, observed.Revision, observed.RepoFilePath);
                observed.PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(observed.RepoId, observed.Revision, observed.RepoFilePath);
                break;
            case "pipeline_unmatched_digest":
            case "different_digest": observed.DeclaredSha256 = new string('b', 64); break;
            case "different_url": provenance.PinnedSourceUrl += "?download=1"; break;
            case "different_write_time": local.LastWriteTimeUtc = local.LastWriteTimeUtc.AddSeconds(1); break;
            case "disputed_digest": provenance.ComputedSha256 = new string('b', 64); break;
            case "case_alias_duplicate":
                var duplicate = PublishedRow(observed.RepoId, 'a');
                duplicate.RepoFilePath = observed.RepoFilePath.ToUpperInvariant();
                duplicate.Key = ModelDiscoveryIdentity.Key(duplicate.RepoId, duplicate.Revision, duplicate.RepoFilePath);
                duplicate.PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(duplicate.RepoId, duplicate.Revision, duplicate.RepoFilePath);
                rows.Add(duplicate);
                break;
            case "newer_revision":
                observed.LastSeenUtc = PublishedDate.AddHours(-1);
                var newer = PublishedRow(observed.RepoId, 'b');
                newer.DeclaredTags = ["uncensored"];
                rows.Add(newer);
                break;
            case "ordinary_tags": observed.DeclaredTags = ["text-generation"]; break;
            case "legacy": local.Provenance = null; break;
        }

        FirstModelAdvice Advise(bool setup) => FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            DiscoveryFirst = setup, DiscoveryCatalog = PublishedCatalog(rows.ToArray()), Clock = new FixedAdviceClock(),
            Status = new RuntimeManagerStatus { RamTotalBytes = 16 * Gb },
            Inventory = new GpuInventoryStatus { Available = true, Source = "test-no-gpu" },
            LocalModels = [local], Catalog = [],
            AssignedRolesByPath = evidence is "assigned" or "pipeline_assigned" ? new Dictionary<string, string> { [local.FilePath] = "standard" } : null
        });

        FirstModelAdvice advice = Advise(true);
        var installed = Assert.Single(advice.Candidates.Where(candidate => candidate.IsInstalled));
        Assert.Equal(ModelContentProfileIds.Standard, installed.Model.ContentProfileId);
        Assert.Equal(canRecommend, FirstModelStarterEligibility.CanRecommend(installed));
        if (canRecommend) Assert.Equal(installed.Model.Id, advice.RecommendedId);
        else
        {
            Assert.Null(advice.RecommendedId);
            Assert.Contains("recorded publisher metadata", installed.Reason, StringComparison.Ordinal);
        }
        Assert.True(FirstModelStarterEligibility.CanRecommend(Assert.Single(Advise(false).Candidates.Where(candidate => candidate.IsInstalled))));
    }

    private sealed class FixedAdviceClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => PublishedDate;
    }

    private static readonly DateTime PublishedDate = new(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc);

    private static ModelDiscoveryCandidate PublishedRow(string repo, char revision) => new()
    {
        Key = new string(revision, 64), RepoId = repo, Revision = new string(revision, 40),
        RepoFilePath = "llama-8b.Q4_K_M.gguf", DeclaredSizeBytes = 2 * Gb, DeclaredSha256 = new string('a', 64),
        DeclaredLicense = "apache-2.0", FirstSeenUtc = PublishedDate, LastSeenUtc = PublishedDate,
        PublicUngatedVerified = true
    };

    private static ModelDiscoveryCatalog PublishedCatalog(params ModelDiscoveryCandidate[] rows) =>
        new() { LastSuccessUtc = PublishedDate, LastBroadSuccessUtc = PublishedDate, Candidates = rows.ToList() };

    private static FirstModelAdvice DiscoveryFirstAdvice(bool offline, ModelDiscoveryCatalog? catalog,
        IReadOnlyList<ManagedModelInfo>? installed = null, InstalledRuntime? runtime = null) =>
        FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            DiscoveryFirst = true, OfflineMode = offline, DiscoveryCatalog = catalog, Clock = new FixedAdviceClock(),
            LocalModels = installed, Runtime = runtime,
            Status = new RuntimeManagerStatus { RamTotalBytes = 16 * Gb },
            Inventory = new GpuInventoryStatus { Available = true, Source = "test-no-gpu" },
            Catalog = [new RecommendedModel
            {
                Id = "fixture-seed", HuggingFaceRepoId = "fixture/llama-8b", Title = "Seed",
                EstimatedSizeBytes = 2 * Gb, DeclaredLicense = "apache-2.0",
                RequiredBackend = "text", CapabilityIds = [ModelCapabilityIds.GeneralChat]
            }]
        });

    [Fact]
    public void A_fitting_discovered_candidate_after_the_old_popularity_slice_is_still_ranked()
    {
        var discovered = Enumerable.Range(0, 40)
            .Select(index => new ModelDiscoveryCandidate
            {
                Key = $"candidate-{index:00}",
                RepoId = $"org/a{index:00}-large",
                Revision = new string('a', 40),
                RepoFilePath = "large.Q4_K_M.gguf",
                DeclaredSizeBytes = 20 * Gb,
                DiscoveryCohorts = new List<string> { "popular" }
            })
            .Append(new ModelDiscoveryCandidate
            {
                Key = "candidate-fitting-after-cutoff",
                RepoId = "org/z-fit-llama-8b",
                Revision = new string('b', 40),
                RepoFilePath = "llama-8b.Q4_K_M.gguf",
                DeclaredSizeBytes = 2 * Gb,
                DiscoveryCohorts = new List<string> { "new" }
            })
            .ToList();

        FirstModelAdvice advice = FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            Status = new RuntimeManagerStatus { RamTotalBytes = 8 * Gb },
            Inventory = new GpuInventoryStatus { Available = true, Source = "test-no-gpu" },
            DiscoveryCatalog = new ModelDiscoveryCatalog { Candidates = discovered }
        });

        FirstModelCandidate candidate = Assert.Single(advice.Candidates,
            item => item.Model.Id.StartsWith("disc:", StringComparison.Ordinal)
                && item.Model.HuggingFaceRepoId == "org/z-fit-llama-8b");
        Assert.Equal(nameof(ModelSuitability.CpuOnly), candidate.Suitability);
        Assert.True(candidate.Rank > 0);
    }

    [Fact]
    public void Discovered_vision_candidate_stays_visible_but_declares_projector_unverified()
    {
        FirstModelAdvice advice = FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            Status = new RuntimeManagerStatus { RamTotalBytes = 8 * Gb },
            Inventory = new GpuInventoryStatus { Available = true, Source = "test-no-gpu" },
            DiscoveryCatalog = new ModelDiscoveryCatalog
            {
                Candidates = new List<ModelDiscoveryCandidate>
                {
                    new()
                    {
                        Key = "candidate-vision-no-projector",
                        RepoId = "org/llava-vision-8b",
                        Revision = new string('c', 40),
                        RepoFilePath = "llava-vision-8b.Q4_K_M.gguf",
                        DeclaredSizeBytes = 2 * Gb,
                        DiscoveryCohorts = new List<string> { "new" }
                    }
                }
            }
        });

        FirstModelCandidate candidate = Assert.Single(
            advice.CapabilityGroups.Single(group => group.CapabilityId == ModelCapabilityIds.Vision
                && group.ContentProfileId == ModelContentProfileIds.Standard).TextCandidates,
            item => item.Model.HuggingFaceRepoId == "org/llava-vision-8b");
        Assert.False(candidate.Model.HasVisionProjector);
        Assert.Contains("mmproj projector not verified", candidate.RequirementsSummary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Discovered_text_fit_is_not_a_vision_tier_without_a_projector(bool hasInstalledVisionPair)
    {
        ModelDiscoveryCandidate file = PublishedRow("fixture/paired-capability-8b-GGUF", 'c');
        file.DeclaredPipelineTag = "image-text-to-text";
        file.DeclaredTags = ["image-text-to-text"];
        file.RepoFilePath = "candidate-8b.Q4_K_M.gguf";
        file.Key = ModelDiscoveryIdentity.Key(file.RepoId, file.Revision, file.RepoFilePath);
        file.PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(file.RepoId, file.Revision, file.RepoFilePath);
        IReadOnlyList<ManagedModelInfo>? installed = hasInstalledVisionPair ? [new()
        {
            FileName = "local-vision-3b.Q4_K_M.gguf",
            FilePath = Path.Combine("fixture", "local-vision-3b.Q4_K_M.gguf"),
            SizeBytes = Gb,
            ProjectorFileName = "mmproj-local-vision.gguf",
            HasObservedRecordedProjectorPair = true
        }] : null;
        FirstModelAdvice advice = DiscoveryFirstAdvice(false, PublishedCatalog(file), installed);
        FirstModelCandidate candidate = Assert.Single(advice.Candidates, c => c.Model.SourceKind == "discovered");
        Assert.True(candidate.Rank > 0);
        Assert.False(candidate.Model.HasVisionProjector);
        Assert.Single(candidate.Model.ProviderFiles);
        Assert.Equal("live", advice.CatalogFreshness);

        FirstModelCapabilityGroup VisionOrChat(string id) => advice.CapabilityGroups.Single(
            g => g.CapabilityId == id && g.ContentProfileId == ModelContentProfileIds.Standard);
        FirstModelCapabilityGroup vision = VisionOrChat(ModelCapabilityIds.Vision);
        FirstModelCapabilityGroup chat = VisionOrChat(ModelCapabilityIds.GeneralChat);
        Assert.Contains(candidate, vision.TextCandidates);
        Assert.Contains(candidate, chat.TextCandidates);
        Assert.Contains(chat.Alternatives, option => option.CandidateId == candidate.Model.Id);
        Assert.DoesNotContain(vision.Alternatives, option => option.CandidateId == candidate.Model.Id);
        Assert.Contains("not measured", vision.EvidenceNote, StringComparison.Ordinal);

        if (hasInstalledVisionPair)
        {
            FirstModelCandidate local = Assert.Single(vision.TextCandidates, c => c.IsInstalled);
            Assert.True(local.Model.HasVisionProjector);
            FirstModelTierAlternative option = Assert.Single(vision.Alternatives);
            Assert.Equal(local.Model.Id, option.CandidateId);
            Assert.Equal("installed", option.Tier);
        }
        else
        {
            Assert.Empty(vision.Alternatives);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("mmproj-local-vision.gguf")]
    public void Installed_vision_name_or_legacy_projector_metadata_is_not_a_vision_tier(string? projector)
    {
        FirstModelAdvice advice = DiscoveryFirstAdvice(false, PublishedCatalog(), [new()
        {
            FileName = "local-vision-3b.Q4_K_M.gguf",
            FilePath = Path.Combine("fixture", "local-vision-3b.Q4_K_M.gguf"),
            SizeBytes = Gb,
            ProjectorFileName = projector
        }]);
        var groups = advice.CapabilityGroups.Where(group => group.ContentProfileId == ModelContentProfileIds.Standard).ToList();
        var vision = groups.Single(group => group.CapabilityId == ModelCapabilityIds.Vision);
        var installed = Assert.Single(vision.TextCandidates);
        Assert.True(installed.IsInstalled);
        Assert.Equal(projector is not null, installed.Model.HasVisionProjector);
        Assert.Empty(vision.Alternatives);
        Assert.Contains(groups.Single(group => group.CapabilityId == ModelCapabilityIds.GeneralChat).Alternatives,
            alternative => alternative.CandidateId == installed.Model.Id);
    }

    [Fact]
    public void Every_candidate_explains_itself_in_a_sentence()
    {
        FirstModelAdvice advice = FirstModelAdvisor.Advise(16 * Gb, 32 * Gb, "NVIDIA GeForce RTX 5080");

        Assert.All(advice.Candidates, c =>
        {
            Assert.False(string.IsNullOrWhiteSpace(c.Reason), c.Model.Id + " has no reason.");
            Assert.Contains("GB", c.Reason, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void The_primary_adapter_is_the_largest_real_one_whatever_order_it_arrives_in()
    {
        // Every caller that pairs a VRAM figure with a GPU name has to agree on which adapter that
        // is, or the two halves of the sentence describe different cards. The first-run advice and
        // the /api/v1/models/first-advice endpoint had each picked their own answer.
        var adapters = new List<GpuAdapterStatus>
        {
            new() { Name = "Microsoft Basic Render Driver", DedicatedVideoMemoryBytes = 32 * Gb, IsSoftware = true },
            new() { Name = "AMD Radeon 780M Graphics", DedicatedVideoMemoryBytes = 512L * 1024 * 1024 },
            new() { Name = "NVIDIA GeForce RTX 5080", DedicatedVideoMemoryBytes = 16 * Gb }
        };

        GpuAdapterStatus? primary = FirstModelAdvisor.SelectPrimaryAdapter(adapters);

        Assert.NotNull(primary);
        Assert.Equal("NVIDIA GeForce RTX 5080", primary!.Name);
        Assert.Null(FirstModelAdvisor.SelectPrimaryAdapter(new List<GpuAdapterStatus>()));
        Assert.Null(FirstModelAdvisor.SelectPrimaryAdapter(null));
    }

    [Fact]
    public void The_named_gpu_is_the_one_whose_video_memory_is_quoted()
    {
        // A desktop with a discrete card and an integrated one enumerates both, and the iGPU can
        // come first. Naming that adapter while quoting the discrete card's memory told a real
        // RTX 5080 machine it had an "AMD Radeon 780M Graphics with 15.6 GB of video memory".
        var hardware = new RuntimeManagerHardwareStatus
        {
            GpuAdapters =
            {
                new GpuAdapterStatus { Name = "AMD Radeon 780M Graphics", DedicatedVideoMemoryBytes = 512L * 1024 * 1024 },
                new GpuAdapterStatus { Name = "NVIDIA GeForce RTX 5080", DedicatedVideoMemoryBytes = 16 * Gb }
            },
            GpuLargestDedicatedVideoMemoryBytes = 16 * Gb,
            RamTotalBytes = 32 * Gb
        };

        FirstModelAdvice advice = FirstModelAdvisor.Advise(hardware);

        Assert.Contains("RTX 5080", advice.HardwareSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("780M", advice.HardwareSummary, StringComparison.Ordinal);
        Assert.All(advice.Candidates, c =>
            Assert.DoesNotContain("780M", c.Reason, StringComparison.Ordinal));
    }

    [Fact]
    public void First_run_advice_uses_the_shared_memory_profile_as_one_RAM_pool()
    {
        var hardware = new RuntimeManagerHardwareStatus
        {
            RamTotalBytes = 32 * Gb,
            GpuAdapters =
            {
                new GpuAdapterStatus
                {
                    Index = 0,
                    Name = "AMD Radeon 780M Graphics",
                    VendorId = 0x1002,
                    DedicatedVideoMemoryBytes = 512L * 1024 * 1024,
                    SharedSystemMemoryBytes = 15 * Gb
                }
            },
            AcceleratorProfile = new RuntimeAcceleratorProfile
            {
                GpuPresent = true,
                AcceleratorEligible = true,
                Backend = "text-vulkan",
                Vendor = "amd",
                AdapterName = "AMD Radeon 780M Graphics",
                DedicatedVideoMemoryBytes = 0,
                SharedSystemMemoryLimitBytes = 15 * Gb,
                SystemRamBytes = 32 * Gb,
                SharedMemoryPrimary = true,
                InventorySource = "dxgi"
            }
        };

        FirstModelAdvice advice = FirstModelAdvisor.Advise(hardware);

        Assert.True(advice.GpuDetected);
        Assert.Contains("AMD Radeon 780M", advice.HardwareSummary, StringComparison.Ordinal);
        Assert.Contains("15 GB of shared system memory", advice.HardwareSummary, StringComparison.Ordinal);
        Assert.Contains("not extra VRAM", advice.HardwareSummary, StringComparison.Ordinal);
        Assert.NotNull(advice.RecommendedId);
        Assert.All(advice.Candidates, candidate =>
        {
            if (candidate.Suitability != nameof(ModelSuitability.Unknown))
                Assert.DoesNotContain("of video memory", candidate.Reason, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public void Production_first_run_advice_uses_the_runtime_profile_and_same_conservative_UMA_RAM_budget()
    {
        var status = new RuntimeManagerStatus
        {
            RamTotalBytes = 16 * Gb,
            Backends = new List<RuntimeBackendStatus>
            {
                new() { Backend = "text-vulkan", Installed = true }
            }
        };
        var inventory = new GpuInventoryStatus
        {
            Available = true,
            Source = "test-dxgi",
            Adapters = new List<GpuAdapterStatus>
            {
                new()
                {
                    Index = 0,
                    Name = "AMD Radeon 780M Graphics",
                    VendorId = 0x1002,
                    DedicatedVideoMemoryBytes = 512L * 1024 * 1024,
                    SharedSystemMemoryBytes = 15 * Gb
                }
            }
        };

        FirstModelAdvice advice = FirstModelAdvisor.Advise(status, inventory);

        Assert.True(advice.GpuDetected);
        Assert.Equal(8 * Gb, advice.VramBytes);
        Assert.Contains("AMD Radeon 780M", advice.HardwareSummary, StringComparison.Ordinal);
        Assert.Contains("shared system memory", advice.HardwareSummary, StringComparison.Ordinal);
        Assert.Contains("one shared pool", advice.HardwareSummary, StringComparison.Ordinal);
        Assert.DoesNotContain(advice.Candidates, candidate =>
            candidate.Reason.Contains("of video memory", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(false, 10, "Intel Iris Xe Graphics", 10)]
    [InlineData(true, 10, "Intel Iris Xe Graphics", 10)]
    [InlineData(false, 4, "AMD Radeon 780M Graphics", 4)]
    [InlineData(true, 4, "AMD Radeon 780M Graphics", 4)]
    [InlineData(false, 0, "AMD Radeon 780M Graphics", 0)]
    public void First_advice_and_model_hub_use_same_RAM_bounded_Vulkan_UMA_aperture(
        bool reverse, int availableGiB, string selectedName, int expectedGiB)
    {
        var largeReservation = new GpuAdapterStatus
        {
            Name = "AMD Radeon 780M Graphics", VendorId = 0x1002, Index = 4,
            DedicatedVideoMemoryBytes = 12 * Gb, SharedSystemMemoryBytes = 4 * Gb
        };
        var ampleShared = new GpuAdapterStatus
        {
            Name = "Intel Iris Xe Graphics", VendorId = 0x8086, Index = 1,
            DedicatedVideoMemoryBytes = Gb, SharedSystemMemoryBytes = 12 * Gb
        };
        var status = new RuntimeManagerStatus
        {
            RamTotalBytes = 32 * Gb, RamAvailableBytes = availableGiB * Gb,
            Backends = [new() { Backend = "text-vulkan", Installed = true }]
        };
        var inventory = new GpuInventoryStatus
        {
            Available = true, Source = "dxgi",
            Adapters = reverse ? [ampleShared, largeReservation] : [largeReservation, ampleShared]
        };
        var profile = RuntimeHardwareProfileResolver.Resolve(status, inventory);
        Assert.Equal(selectedName, profile.AdapterName);
        Assert.True(profile.UsesSharedSystemMemoryAsPrimary);
        Assert.Equal(0L, profile.DedicatedVideoMemoryBytes);
        Assert.Equal(12 * Gb, largeReservation.DedicatedVideoMemoryBytes); // Raw inventory stays diagnostic.
        string basename = "Local-7B-Q4_K_M";
        var local = new ManagedModelInfo
        {
            FileName = basename + ".gguf", FilePath = "/fixture/" + basename + ".gguf", SizeBytes = 6 * Gb
        };
        FirstModelAdvice advice = FirstModelAdvisor.Advise(status, inventory, [local]);
        Assert.Equal(expectedGiB * Gb, advice.VramBytes); // This legacy field is the one shared RAM pool here.
        Assert.Contains(selectedName, advice.HardwareSummary, StringComparison.Ordinal);

        var otherOrder = new GpuInventoryStatus
        {
            Available = true, Source = "dxgi", Adapters = inventory.Adapters.AsEnumerable().Reverse().ToList()
        };
        FirstModelAdvice reordered = FirstModelAdvisor.Advise(status, otherOrder, [local]);
        Assert.Equal(advice.HardwareSummary, reordered.HardwareSummary);
        Assert.Equal(advice.RecommendedId, reordered.RecommendedId);
        Assert.Equal(advice.Candidates.Select(item => (item.Model.Id, item.Suitability)),
            reordered.Candidates.Select(item => (item.Model.Id, item.Suitability)));

        var appHardware = new RuntimeManagerHardwareStatus
        {
            RamTotalBytes = status.RamTotalBytes, RamAvailableBytes = status.RamAvailableBytes,
            GpuAdapters = inventory.Adapters, GpuInventoryAvailable = inventory.Available,
            GpuInventorySource = inventory.Source,
            AcceleratorProfile = new RuntimeAcceleratorProfile
            {
                GpuPresent = profile.GpuPresent, AcceleratorEligible = profile.AcceleratorEligible,
                Backend = profile.Backend, Vendor = profile.Vendor, AdapterName = profile.AdapterName,
                DedicatedVideoMemoryBytes = profile.DedicatedVideoMemoryBytes,
                SharedSystemMemoryLimitBytes = profile.SharedSystemMemoryLimitBytes,
                SystemRamBytes = profile.SystemRamBytes, UsableSystemRamBytes = profile.UsableSystemRamBytes,
                SharedMemoryPrimary = profile.SharedMemoryPrimary, InventorySource = profile.InventorySource
            }
        };
        var fit = PaRuX.Services.ModelHardwareFitEstimator.Estimate(6 * Gb, appHardware);
        Assert.Equal(expectedGiB * Gb, fit.PreferredGpuMemoryLimitBytes);
        Assert.Equal(0L, fit.PreferredGpuDedicatedBytes);
        Assert.Equal(0L, fit.TotalDedicatedGpuBytes);
        var candidate = Assert.Single(advice.Candidates, item => item.Model.Id == "local:" + basename);
        Assert.Equal(expectedGiB == 10 ? nameof(ModelSuitability.FitsOnGpu) : nameof(ModelSuitability.TooLarge),
            candidate.Suitability);
        Assert.Equal(expectedGiB == 10 ? PaRuX.Services.ModelFitVerdict.Fits : PaRuX.Services.ModelFitVerdict.Big,
            PaRuX.Services.ModelHardwareFitEstimator.EstimateForOnboarding(6 * Gb, appHardware));
    }

    [Theory]
    [InlineData("dxgi", null, 0x10DEu, true)]
    [InlineData("dxgi", null, 0x1002u, true)]
    [InlineData("dxgi", null, 0u, false)]
    [InlineData("fallback", null, 0u, true)]
    [InlineData("dxgi", "incomplete", 0u, true)]
    public void Vulkan_advice_does_not_promote_unclassified_memory_over_a_verified_shared_aperture(
        string source, string? error, uint vendor, bool legacyOrDedicated)
    {
        var shared = new GpuAdapterStatus
        {
            Name = "AMD Radeon 780M", VendorId = 0x1002,
            DedicatedVideoMemoryBytes = 12 * Gb, SharedSystemMemoryBytes = 16 * Gb
        };
        var other = new GpuAdapterStatus
        {
            Name = "Physical fixture", VendorId = vendor, DedicatedVideoMemoryBytes = 6 * Gb
        };
        var status = new RuntimeManagerStatus
        {
            RamTotalBytes = 32 * Gb, RamAvailableBytes = 12 * Gb,
            Backends = [new() { Backend = "text-vulkan", Installed = true }]
        };
        var inventory = new GpuInventoryStatus { Available = true, Source = source, Error = error, Adapters = [shared, other] };

        var profile = RuntimeHardwareProfileResolver.Resolve(status, inventory);
        Assert.Equal(legacyOrDedicated ? other.Name : shared.Name, profile.AdapterName);
        Assert.Equal(legacyOrDedicated ? 6 * Gb : 0L, profile.DedicatedVideoMemoryBytes);
        Assert.Equal(!legacyOrDedicated, profile.UsesSharedSystemMemoryAsPrimary);
    }

    [Fact]
    public void First_run_advice_reports_a_physical_GPU_without_claiming_it_is_executable()
    {
        var status = new RuntimeManagerStatus { RamTotalBytes = 16 * Gb };
        var inventory = new GpuInventoryStatus
        {
            Available = true,
            Source = "test-dxgi",
            Adapters = new List<GpuAdapterStatus>
            {
                new() { Name = "AMD discrete", VendorId = 0x1002, DedicatedVideoMemoryBytes = 8 * Gb }
            }
        };

        FirstModelAdvice advice = FirstModelAdvisor.Advise(status, inventory);

        Assert.True(advice.GpuDetected);
        Assert.Equal(0, advice.VramBytes);
        Assert.Contains("AMD discrete detected", advice.HardwareSummary, StringComparison.Ordinal);
        Assert.Contains("no compatible PaRuX text backend", advice.HardwareSummary, StringComparison.Ordinal);
        Assert.Contains("CPU/RAM-only", advice.HardwareSummary, StringComparison.Ordinal);
    }

    [Fact]
    public void An_ineligible_shared_GPU_keeps_CPU_RAM_candidates_instead_of_marking_every_model_too_large()
    {
        var status = new RuntimeManagerStatus { RamTotalBytes = 16 * Gb };
        var inventory = new GpuInventoryStatus
        {
            Available = true,
            Source = "test-dxgi",
            Adapters = new List<GpuAdapterStatus>
            {
                new()
                {
                    Name = "AMD Radeon 780M Graphics",
                    VendorId = 0x1002,
                    DedicatedVideoMemoryBytes = 512L * 1024 * 1024,
                    SharedSystemMemoryBytes = 15 * Gb
                }
            }
        };

        FirstModelAdvice advice = FirstModelAdvisor.Advise(status, inventory);

        Assert.True(advice.GpuDetected);
        Assert.Equal(0, advice.VramBytes);
        Assert.Contains("no compatible PaRuX text backend", advice.HardwareSummary, StringComparison.Ordinal);
        Assert.Contains(advice.Candidates, candidate => candidate.Suitability == nameof(ModelSuitability.CpuOnly));
        Assert.DoesNotContain(advice.Candidates, candidate => candidate.Suitability == nameof(ModelSuitability.FitsOnGpu));
    }

    [Fact]
    public void A_split_model_is_never_described_as_larger_than_a_number_it_is_smaller_than()
    {
        // The verdict is reached on weights plus overhead, so quoting the raw weight size against
        // VRAM produced "About 13.4 GB, more than ... 15.6 GB of video memory" - a sentence that
        // contradicts itself and leaves the reader unsure which half to believe.
        FirstModelAdvice advice = FirstModelAdvisor.Advise(16 * Gb, 32 * Gb, "NVIDIA GeForce RTX 5080");

        foreach (FirstModelCandidate candidate in advice.Candidates
                     .Where(c => c.Suitability == nameof(ModelSuitability.SplitWithRam)))
        {
            double factor = candidate.Model.EstimatedRuntimeMemoryFactor ?? 1.25;
            long quoted = (long)(candidate.Model.EstimatedSizeBytes * factor);
            Assert.True(quoted > 16 * Gb,
                candidate.Model.Title + " is called 'more than' the video memory it is smaller than: " + candidate.Reason);
            Assert.Contains("KV cache", candidate.Reason, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Unknown_hardware_still_produces_suggestions_and_says_they_are_generic()
    {
        FirstModelAdvice advice = FirstModelAdvisor.Advise(0, 0, string.Empty);

        Assert.NotEmpty(advice.Candidates);
        Assert.Contains("generic", advice.HardwareSummary, StringComparison.OrdinalIgnoreCase);
        // Nothing can be sized, so nothing is recommended - rather than recommending blindly.
        Assert.Null(advice.RecommendedId);
        Assert.Contains("Model Hub", advice.Headline, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void First_model_advice_is_scoped_by_task_and_never_claims_fit_is_quality_evidence()
    {
        FirstModelAdvice advice = FirstModelAdvisor.Advise(16 * Gb, 32 * Gb, "NVIDIA GeForce RTX 5080");

        FirstModelCapabilityGroup Group(string capability, string profile = ModelContentProfileIds.Standard) =>
            advice.CapabilityGroups.Single(group => group.CapabilityId == capability
                && group.ContentProfileId == profile);

        FirstModelCapabilityGroup general = Group(ModelCapabilityIds.GeneralChat, ModelContentProfileIds.Standard);
        Assert.Contains(general.TextCandidates, candidate => candidate.Model.Id == "qwen3-8-27b");
        Assert.Contains(general.TextCandidates, candidate => candidate.Model.Id == "qwen3-4b");
        Assert.DoesNotContain(general.TextCandidates,
            candidate => candidate.Model.ContentProfileId == ModelContentProfileIds.Uncensored);

        Assert.Contains(Group(ModelCapabilityIds.Reasoning, ModelContentProfileIds.Standard).TextCandidates,
            candidate => candidate.Model.Id == "deepseek-r1-distill-qwen-32b");
        Assert.Contains(Group(ModelCapabilityIds.Coding, ModelContentProfileIds.Standard).TextCandidates,
            candidate => candidate.Model.Id == "qwen2-5-coder-32b");
        Assert.Contains(Group(ModelCapabilityIds.Vision, ModelContentProfileIds.Standard).TextCandidates,
            candidate => candidate.Model.Id == "qwen3-vl-32b");

        FirstModelCapabilityGroup uncensored = Group(ModelCapabilityIds.GeneralChat, ModelContentProfileIds.Uncensored);
        Assert.NotEmpty(uncensored.TextCandidates);
        Assert.Contains(uncensored.TextCandidates, c => c.Model.Id == "qwen3-8-27b-uncensored");
        Assert.DoesNotContain(uncensored.TextCandidates, c => c.Model.Id == advice.RecommendedId);

        Assert.Contains(Group(ModelCapabilityIds.ImageGenerate).MediaCandidates,
            candidate => candidate.Id == "z-image-turbo-int8");
        Assert.Contains(Group(ModelCapabilityIds.ImageEdit).MediaCandidates,
            candidate => candidate.Id == "flux2-klein-base-4b");
        FirstModelCapabilityGroup video = Group(ModelCapabilityIds.VideoGenerate);
        Assert.Empty(video.MediaCandidates);
        Assert.Contains("No supported video candidate", video.EvidenceNote, StringComparison.Ordinal);

        Assert.All(advice.CapabilityGroups, group =>
            Assert.Equal(ModelAdviceEvidenceStates.Provisional, group.EvidenceState));
        Assert.Contains("not a task-quality winner", advice.Headline, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(ModelContentProfileIds.Uncensored, ModelCapabilityIds.GeneralChat)]
    [InlineData(ModelContentProfileIds.Standard, ModelCapabilityIds.Coding)]
    public void A_fitting_alternative_remains_visible_without_becoming_the_default_starter(string profile, string capability)
    {
        RecommendedModel alternate = StarterCandidate("alternate", 4, profile, capability);
        FirstModelAdvice advice = FirstModelAdvisor.Advise(16 * Gb, 32 * Gb, "Synthetic GPU", catalog: [alternate]);
        Assert.Null(advice.RecommendedId);
        Assert.Contains("Model Hub", advice.Headline, StringComparison.Ordinal);
        Assert.True(Assert.Single(advice.Candidates).Rank > 0);
        FirstModelCapabilityGroup group = advice.CapabilityGroups.Single(g => g.ContentProfileId == profile && g.CapabilityId == capability);
        Assert.Equal(alternate.Id, Assert.Single(group.TextCandidates).Model.Id);
    }

    [Fact]
    public void The_general_chat_starter_does_not_inherit_the_higher_rank_of_a_specialist()
    {
        RecommendedModel specialist = StarterCandidate("coding", 4, ModelContentProfileIds.Standard, ModelCapabilityIds.Coding);
        RecommendedModel starter = StarterCandidate("general", 18, ModelContentProfileIds.Standard, ModelCapabilityIds.GeneralChat);
        FirstModelAdvice advice = FirstModelAdvisor.Advise(16 * Gb, 32 * Gb, "Synthetic GPU", catalog: [specialist, starter]);
        Assert.Equal("coding", advice.Candidates[0].Model.Id);
        Assert.True(advice.Candidates[0].Rank > advice.Candidates[1].Rank);
        Assert.Equal("general", advice.RecommendedId);
        Assert.Contains("general", advice.Headline, StringComparison.Ordinal);
    }

    private static RecommendedModel StarterCandidate(string id, int sizeGb, string profile, string capability) => new()
    {
        Id = id,
        Title = id,
        EstimatedSizeBytes = sizeGb * Gb,
        ContentProfileId = profile,
        CapabilityIds = [capability]
    };

    [Fact]
    public void A_fairly_sized_installed_model_is_ranked_higher_than_uninstalled_seed_downloads()
    {
        var localModels = new List<ManagedModelInfo>
        {
            new()
            {
                FileName = "qwen3-14b-instruct-q6_k.gguf",
                FilePath = "C:\\fake\\models\\qwen3-14b-instruct-q6_k.gguf",
                SizeBytes = 11L * Gb,
                Quantization = "Q6_K"
            }
        };

        FirstModelAdvice advice = FirstModelAdvisor.Advise(16 * Gb, 32 * Gb, "NVIDIA GeForce RTX 4070", localModels);

        Assert.NotNull(advice.RecommendedId);
        Assert.StartsWith("local:", advice.RecommendedId);
        Assert.Contains("Locally available model ready to use", advice.Headline);
    }

    [Fact]
    public void A_small_helper_model_installed_for_another_job_does_not_stop_a_far_better_download()
    {
        // Seen live on an RTX 5080: Create's 2.6 GB Qwen3.5-4B prompt assistant was recommended as the chat model.
        var localModels = new List<ManagedModelInfo>
        {
            new()
            {
                FileName = "Qwen3.5-4B-Q4_K_M.gguf",
                FilePath = "C:\\fake\\models\\Qwen3.5-4B-Q4_K_M.gguf",
                SizeBytes = 2_740_937_888,
                Quantization = "Q4_K_M"
            }
        };

        FirstModelAdvice advice = FirstModelAdvisor.Advise(16 * Gb, 32 * Gb, "NVIDIA GeForce RTX 5080", localModels);

        Assert.NotNull(advice.RecommendedId);
        Assert.False(advice.RecommendedId!.StartsWith("local:", StringComparison.Ordinal), advice.RecommendedId);
        FirstModelCandidate recommended = Assert.Single(advice.Candidates, c => c.Model.Id == advice.RecommendedId);
        Assert.True(recommended.Model.EstimatedSizeBytes > 2 * 2_740_937_888L);
        // The installed model is still offered, just not as the default.
        Assert.Contains(advice.Candidates, c => c.Model.Id == "local:Qwen3.5-4B-Q4_K_M" && c.IsInstalled);
    }

    [Fact]
    public void Infer_capabilities_and_content_profile_from_local_filenames()
    {
        var codeCaps = FirstModelAdvisor.InferCapabilities("qwen2.5-coder-7b-instruct.gguf");
        Assert.Contains(ModelCapabilityIds.Coding, codeCaps);
        Assert.Contains(ModelCapabilityIds.GeneralChat, codeCaps);

        var reasonCaps = FirstModelAdvisor.InferCapabilities("DeepSeek-R1-Distill-Qwen-14B-Q4_K_M.gguf");
        Assert.Contains(ModelCapabilityIds.Reasoning, reasonCaps);

        var visionCaps = FirstModelAdvisor.InferCapabilities("qwen2-vl-7b-instruct.gguf");
        Assert.Contains(ModelCapabilityIds.Vision, visionCaps);

        var uncensoredProfile = FirstModelAdvisor.InferContentProfile("llama3-8b-abliterated.gguf");
        Assert.Equal(ModelContentProfileIds.Uncensored, uncensoredProfile);

        var standardProfile = FirstModelAdvisor.InferContentProfile("mistral-7b-instruct.gguf");
        Assert.Equal(ModelContentProfileIds.Standard, standardProfile);

        Assert.Equal("14B", FirstModelAdvisor.ExtractParamHint("DeepSeek-R1-Distill-Qwen-14B-Q4_K_M.gguf"));
    }

    [Fact]
    public void ModelRoleAutoAssigner_assigns_appropriate_roles_from_local_models()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "parux_autoassign_test_" + Guid.NewGuid().ToString("N"));
        string previousDataRoot = PaRuXDataRoot.Path;
        Directory.CreateDirectory(tempDir);
        try
        {
            PaRuXDataRoot.UseForTests(Path.Combine(tempDir, "parux-data"));
            using IDisposable localAiRoot = LocalAiPaths.UseRootForTests(tempDir);

            string generalFile = Path.Combine(tempDir, "general-chat-model.gguf");
            string coderFile = Path.Combine(tempDir, "qwen2.5-coder-7b.gguf");
            string r1File = Path.Combine(tempDir, "deepseek-r1-7b.gguf");
            string vlFile = Path.Combine(tempDir, "qwen-vl-7b.gguf");
            string uncensoredFile = Path.Combine(tempDir, "hermes-uncensored-7b.gguf");
            string smallFile = Path.Combine(tempDir, "tiny-1b.gguf");

            File.WriteAllText(generalFile, "dummy");
            File.WriteAllText(coderFile, "dummy");
            File.WriteAllText(r1File, "dummy");
            File.WriteAllText(vlFile, "dummy");
            File.WriteAllText(uncensoredFile, "dummy");
            File.WriteAllText(smallFile, "dummy");

            var localModels = new List<ManagedModelInfo>
            {
                new() { FileName = Path.GetFileName(generalFile), FilePath = generalFile, SizeBytes = 4L * Gb },
                new() { FileName = Path.GetFileName(coderFile), FilePath = coderFile, SizeBytes = 4L * Gb },
                new() { FileName = Path.GetFileName(r1File), FilePath = r1File, SizeBytes = 4L * Gb },
                new() { FileName = Path.GetFileName(vlFile), FilePath = vlFile, SizeBytes = 4L * Gb },
                new() { FileName = Path.GetFileName(uncensoredFile), FilePath = uncensoredFile, SizeBytes = 4L * Gb },
                new() { FileName = Path.GetFileName(smallFile), FilePath = smallFile, SizeBytes = 1L * Gb }
            };

            var status = new RuntimeManagerStatus { RamTotalBytes = 32L * Gb };
            var result = ModelRoleAutoAssigner.AutoAssignRoles(localModels, status, null);

            Assert.True(result.Success);
            Assert.NotEmpty(result.Assignments);

            Assert.Contains(result.Assignments, a => a.Role == "standard");
            Assert.Contains(result.Assignments, a => a.Role == "coding" && a.ModelPath == coderFile);
            Assert.Contains(result.Assignments, a => a.Role == "reasoning" && a.ModelPath == r1File);
            Assert.Contains(result.Assignments, a => a.Role == "vision" && a.ModelPath == vlFile);
            Assert.Contains(result.Assignments, a => a.Role == "uncensored" && a.ModelPath == uncensoredFile);
            Assert.Contains(result.Assignments, a => a.Role == "fast" && a.ModelPath == smallFile);
            Assert.Contains(result.Assignments, a => a.Role == "planner" && a.ModelPath == r1File);
            Assert.Contains(result.Assignments, a => a.Role == "reviewer" && a.ModelPath == coderFile);
        }
        finally
        {
            PaRuXDataRoot.UseForTests(previousDataRoot);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public void An_on_demand_table_only_counts_as_disk_backed_when_the_pc_has_the_ram_to_cache_it()
    {
        // Qwen4-35B-A3B keeps a 10.7 GiB n-gram table on disk. That is only true with RAM to cache its hot pages.
        FirstModelAdvice roomy = FirstModelAdvisor.Advise(16 * Gb, 32 * Gb, "NVIDIA GeForce RTX 5080");
        FirstModelCandidate onRoomy = roomy.Candidates.Single(c => c.Model.Id == "qwen4-35b-a3b");
        Assert.Equal(nameof(ModelSuitability.FitsOnGpu), onRoomy.Suitability);
        Assert.Contains("read on demand from disk", onRoomy.Reason, StringComparison.Ordinal);

        FirstModelAdvice tight = FirstModelAdvisor.Advise(16 * Gb, 8 * Gb, "NVIDIA GeForce RTX 5080");
        FirstModelCandidate onTight = tight.Candidates.Single(c => c.Model.Id == "qwen4-35b-a3b");
        Assert.NotEqual(nameof(ModelSuitability.FitsOnGpu), onTight.Suitability);
        Assert.DoesNotContain("read on demand from disk", onTight.Reason, StringComparison.Ordinal);
    }}
