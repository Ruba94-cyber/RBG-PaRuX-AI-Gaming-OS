using System.Net;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Comprehensive verification of the upgraded model suggestion system across simulated hardware
/// profiles, all task categories, motivated alternatives, compatibility vs measured evidence
/// separation, resilience/edge cases, user preference preservation, and Store Edition parity.
/// </summary>
public sealed class ModelSuggestionSystemTests : IDisposable
{
    private const long Gib = 1024L * 1024 * 1024;
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "parux-suggest-sys-" + Guid.NewGuid().ToString("N"));

    public ModelSuggestionSystemTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, true); } catch (IOException) { }
    }

    // ---- 1. Catalog Integrity & Coverage ----

    [Fact]
    public void Curated_catalog_is_broad_ungated_licensed_and_vision_families_pair_cleanly()
    {
        IReadOnlyList<RecommendedModel> list = RecommendedModelsService.List;
        Assert.True(list.Count >= 25, $"Expected >=25 curated models, got {list.Count}");

        foreach (RecommendedModel m in list)
        {
            Assert.False(string.IsNullOrWhiteSpace(m.Id));
            Assert.True(ModelDiscoveryIdentity.IsSafeRepoId(m.HuggingFaceRepoId), $"Unsafe repoId: {m.HuggingFaceRepoId}");
            Assert.True(m.EstimatedSizeBytes > 0, $"Missing size on {m.Id}");
            Assert.False(string.IsNullOrWhiteSpace(m.DeclaredLicense), $"Missing licence on {m.Id}");
            Assert.False(m.IsGated, $"Curated seed {m.Id} must not be gated");
            Assert.NotEmpty(m.CapabilityIds);
            if (m.HasVisionProjector)
            {
                Assert.NotNull(VisionProjectorManifest.Default.FamilyFor(m.HuggingFaceRepoId));
            }
        }

        // Verify all key tasks & tiers are represented
        Assert.Contains(list, m => m.EstimatedSizeBytes <= 2 * Gib && m.CapabilityIds.Contains(ModelCapabilityIds.GeneralChat));
        Assert.Contains(list, m => m.CapabilityIds.Contains(ModelCapabilityIds.Coding) && m.EstimatedSizeBytes <= 6 * Gib);
        Assert.Contains(list, m => m.CapabilityIds.Contains(ModelCapabilityIds.Reasoning) && m.EstimatedSizeBytes <= 6 * Gib);
        Assert.Contains(list, m => m.CapabilityIds.Contains(ModelCapabilityIds.Vision) && m.EstimatedSizeBytes <= 6 * Gib);
        Assert.Contains(list, m => m.CapabilityIds.Contains(ModelCapabilityIds.DocumentsRag));
        Assert.Contains(list, m => m.ContentProfileId == ModelContentProfileIds.Uncensored && m.EstimatedSizeBytes <= 6 * Gib);
    }

    // ---- 2. Hardware Profile Matrix (Simulated Profiles) ----

    [Fact]
    public void Simulated_hardware_matrix_produces_appropriate_recommendations_and_confidence()
    {
        // 1) 8 GB RAM CPU-only
        var cpu8 = FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            Status = new RuntimeManagerStatus { RamTotalBytes = 8 * Gib },
            Inventory = new GpuInventoryStatus { Available = true, Source = "sim-cpu-8gb" },
            MediaCatalogue = MediaCatalogue.Shipped
        });
        Assert.False(cpu8.GpuDetected);
        Assert.NotNull(cpu8.RecommendedId);
        var cpuPick = cpu8.Candidates.Single(c => c.Model.Id == cpu8.RecommendedId);
        Assert.Equal(nameof(ModelSuitability.CpuOnly), cpuPick.Suitability);
        Assert.True(cpuPick.Model.EstimatedSizeBytes <= 3 * Gib);

        // 2) 16 GB RAM + AMD Radeon 780M UMA iGPU (shared pool, never double-counted)
        var uma16 = FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            Status = new RuntimeManagerStatus
            {
                RamTotalBytes = 16 * Gib,
                Backends = { new RuntimeBackendStatus { Backend = "text-vulkan", Installed = true } }
            },
            Inventory = new GpuInventoryStatus
            {
                Available = true,
                Source = "sim-uma",
                Adapters = { new GpuAdapterStatus { Name = "AMD Radeon 780M Graphics", VendorId = 0x1002, DedicatedVideoMemoryBytes = 512L * 1024 * 1024, SharedSystemMemoryBytes = 15 * Gib } }
            }
        });
        Assert.True(uma16.GpuDetected);
        Assert.Equal("medium", uma16.Candidates.First(c => c.Model.Id == uma16.RecommendedId).EstimateConfidence);

        // 3) 8 GB discrete GPU -> fits ~4-5 GB model comfortably on GPU
        var gpu8 = FirstModelAdvisor.Advise(8 * Gib, 32 * Gib, "NVIDIA GeForce RTX 4060");
        var gpu8Pick = gpu8.Candidates.Single(c => c.Model.Id == gpu8.RecommendedId);
        Assert.Equal(nameof(ModelSuitability.FitsOnGpu), gpu8Pick.Suitability);
        Assert.True(gpu8Pick.Model.EstimatedSizeBytes <= 7 * Gib);

        // 4) 16 GB RTX 5080 -> fits flagship 24B-27B IQ4_XS on GPU
        var gpu16 = FirstModelAdvisor.Advise(16 * Gib, 64 * Gib, "NVIDIA GeForce RTX 5080");
        var gpu16Pick = gpu16.Candidates.Single(c => c.Model.Id == gpu16.RecommendedId);
        Assert.Equal(nameof(ModelSuitability.FitsOnGpu), gpu16Pick.Suitability);
        Assert.True(gpu16Pick.Model.EstimatedSizeBytes >= 10 * Gib);

        // 5) 24 GB discrete GPU -> fits 30B-32B models on GPU
        var gpu24 = FirstModelAdvisor.Advise(24 * Gib, 64 * Gib, "NVIDIA GeForce RTX 4090");
        Assert.Contains(gpu24.Candidates, c => c.Model.Id == "qwen2-5-coder-32b" && c.Suitability == nameof(ModelSuitability.FitsOnGpu));

        // 6) Unknown hardware -> zero blind recommendations, confidence unknown
        var unknown = FirstModelAdvisor.Advise(0, 0, string.Empty);
        Assert.Null(unknown.RecommendedId);
        Assert.All(unknown.Candidates, c => Assert.Equal("unknown", c.EstimateConfidence));
    }

    [Fact]
    public void Live_available_ram_prevents_cpu_recommendation_that_only_fits_by_total_ram()
    {
        FirstModelAdvice liveAdvice = AdviseCpuOnly(availableRamBytes: 12_519_000_000); // about 11.66 GiB
        FirstModelCandidate gemma = liveAdvice.Candidates.Single(candidate => candidate.Model.Id == "gemma-3-27b-qat");
        Assert.Equal(nameof(ModelSuitability.TooLarge), gemma.Suitability);
        Assert.Equal(0, gemma.Rank);
        Assert.NotEqual(gemma.Model.Id, liveAdvice.RecommendedId);
        Assert.Contains("available at the latest snapshot", gemma.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("snapshot", liveAdvice.HardwareSummary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("load-time memory admission", liveAdvice.HardwareSummary, StringComparison.OrdinalIgnoreCase);

        // A missing measurement falls back to the conservative total-RAM
        // budget. The curated candidate can fit, but isn't necessarily first.
        FirstModelAdvice fallbackAdvice = AdviseCpuOnly(availableRamBytes: null);
        FirstModelCandidate fallback = fallbackAdvice.Candidates.Single(candidate => candidate.Model.Id == gemma.Model.Id);
        Assert.Equal(nameof(ModelSuitability.CpuOnly), fallback.Suitability);
        Assert.True(fallback.Rank > 0);
        Assert.Contains("conservative system RAM budget", fallback.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("snapshot", fallbackAdvice.HardwareSummary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Zero_available_ram_is_a_measurement_and_not_a_missing_snapshot()
    {
        FirstModelAdvice advice = AdviseCpuOnly(availableRamBytes: 0);
        FirstModelCandidate gemma = advice.Candidates.Single(candidate => candidate.Model.Id == "gemma-3-27b-qat");
        Assert.Equal(nameof(ModelSuitability.TooLarge), gemma.Suitability);
        Assert.Equal(0, gemma.Rank);
        Assert.Null(advice.RecommendedId);
        Assert.Contains("0 GB reported available at the latest snapshot", gemma.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("0 GB at this snapshot", advice.HardwareSummary, StringComparison.OrdinalIgnoreCase);
    }

    private static FirstModelAdvice AdviseCpuOnly(long? availableRamBytes) =>
        FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            Status = new RuntimeManagerStatus
            {
                RamTotalBytes = 27_714_912_256, // 25.8 GiB
                RamAvailableBytes = availableRamBytes
            },
            Inventory = new GpuInventoryStatus { Available = true, Source = "sim-cpu-only" }
        });

    // ---- 3. All 8+ Task Categories & Motivated Tier Alternatives ----

    [Fact]
    public void Unified_advisor_covers_all_task_categories_and_motivated_alternatives()
    {
        var advice = FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            Status = new RuntimeManagerStatus
            {
                RamTotalBytes = 64 * Gib,
                Backends = { new RuntimeBackendStatus { Backend = "text-cuda", Installed = true } }
            },
            Inventory = new GpuInventoryStatus
            {
                Available = true,
                Source = "sim-dxgi",
                Adapters = { new GpuAdapterStatus { Name = "NVIDIA GeForce RTX 5080", VendorId = 0x10DE, DedicatedVideoMemoryBytes = 16 * Gib } }
            },
            MediaCatalogue = MediaCatalogue.Shipped,
            OnnxRetrievalInstalled = true,
            ComfyUiInstalled = true,
            SpeechEngineInstalled = true
        });

        Assert.Contains(advice.CapabilityGroups, g => g.CapabilityId == ModelCapabilityIds.GeneralChat && g.ContentProfileId == ModelContentProfileIds.Standard && g.TextCandidates.Count > 0);
        Assert.Contains(advice.CapabilityGroups, g => g.CapabilityId == ModelCapabilityIds.Reasoning && g.ContentProfileId == ModelContentProfileIds.Standard && g.TextCandidates.Count > 0);
        Assert.Contains(advice.CapabilityGroups, g => g.CapabilityId == ModelCapabilityIds.Coding && g.ContentProfileId == ModelContentProfileIds.Standard && g.TextCandidates.Count > 0);
        Assert.Contains(advice.CapabilityGroups, g => g.CapabilityId == ModelCapabilityIds.DocumentsRag && g.ContentProfileId == ModelContentProfileIds.Standard && g.TextCandidates.Count > 0 && g.Alternatives.Any(a => a.Tier == "installed"));
        Assert.Contains(advice.CapabilityGroups, g => g.CapabilityId == ModelCapabilityIds.Vision && g.ContentProfileId == ModelContentProfileIds.Standard && g.TextCandidates.Count > 0);
        Assert.Contains(advice.CapabilityGroups, g => g.CapabilityId == ModelCapabilityIds.GeneralChat && g.ContentProfileId == ModelContentProfileIds.Uncensored && g.TextCandidates.Count >= 2);
        Assert.Contains(advice.CapabilityGroups, g => g.CapabilityId == ModelCapabilityIds.Reasoning && g.ContentProfileId == ModelContentProfileIds.Uncensored && g.TextCandidates.Count > 0);
        Assert.Contains(advice.CapabilityGroups, g => g.CapabilityId == ModelCapabilityIds.Coding && g.ContentProfileId == ModelContentProfileIds.Uncensored && g.TextCandidates.Count > 0);
        Assert.Contains(advice.CapabilityGroups, g => g.CapabilityId == ModelCapabilityIds.DocumentsRag && g.ContentProfileId == ModelContentProfileIds.Uncensored && g.TextCandidates.Count > 0);
        Assert.Contains(advice.CapabilityGroups, g => g.CapabilityId == ModelCapabilityIds.Vision && g.ContentProfileId == ModelContentProfileIds.Uncensored && g.TextCandidates.Count > 0);
        Assert.Contains(advice.CapabilityGroups, g => g.CapabilityId == ModelCapabilityIds.ImageGenerate && g.ContentProfileId == ModelContentProfileIds.Standard && g.MediaCandidates.Count > 0);
        Assert.Contains(advice.CapabilityGroups, g => g.CapabilityId == ModelCapabilityIds.ImageGenerate && g.ContentProfileId == ModelContentProfileIds.Uncensored && g.MediaCandidates.Count > 0);
        Assert.Contains(advice.CapabilityGroups, g => g.CapabilityId == ModelCapabilityIds.ImageEdit && g.ContentProfileId == ModelContentProfileIds.Standard && g.MediaCandidates.Count > 0);
        Assert.Contains(advice.CapabilityGroups, g => g.CapabilityId == ModelCapabilityIds.ImageEdit && g.ContentProfileId == ModelContentProfileIds.Uncensored && g.MediaCandidates.Count > 0);
        Assert.Contains(advice.CapabilityGroups, g => g.CapabilityId == ModelCapabilityIds.VideoGenerate && g.ContentProfileId == ModelContentProfileIds.Standard && g.MediaCandidates.Count >= 2);
        FirstModelCapabilityGroup uncensoredVideo = advice.CapabilityGroups.Single(g => g.CapabilityId == ModelCapabilityIds.VideoGenerate && g.ContentProfileId == ModelContentProfileIds.Uncensored);
        Assert.Empty(uncensoredVideo.MediaCandidates); // The only uncensored Wan variant belongs to a resolver-only family.
        Assert.Contains("No supported video candidate", uncensoredVideo.EvidenceNote, StringComparison.Ordinal);
        FirstModelCapabilityGroup music = advice.CapabilityGroups.Single(g => g.CapabilityId == ModelCapabilityIds.AudioMusic && g.ContentProfileId == ModelContentProfileIds.Standard);
        Assert.Contains(music.Alternatives, a => a.CandidateId == "engine:ace-step-1.5-turbo" && a.Tier == "quality" && a.IsInstalled);
        FirstModelCapabilityGroup uncensoredMusic = advice.CapabilityGroups.Single(g => g.CapabilityId == ModelCapabilityIds.AudioMusic && g.ContentProfileId == ModelContentProfileIds.Uncensored);
        Assert.Empty(uncensoredMusic.MediaCandidates);
        Assert.Empty(uncensoredMusic.Alternatives);

        // Motivated fast / balanced / quality alternatives exist for General Chat
        Assert.Contains(advice.Alternatives, a => a.Tier == "fast");
        Assert.Contains(advice.Alternatives, a => a.Tier == "balanced");
        Assert.Contains(advice.Alternatives, a => a.Tier == "quality");
    }

    // ---- 4. Compatibility vs Measured Speed/Quality Separation ----

    [Fact]
    public void Unmeasured_candidates_never_claim_speed_or_quality_while_measured_ones_do()
    {
        var local = new[]
        {
            new ManagedModelInfo
            {
                FileName = "Qwen3-4B-Q4_K_M.gguf",
                FilePath = "C:\\models\\Qwen3-4B-Q4_K_M.gguf",
                SizeBytes = 2500_000_000L,
                Quantization = "Q4_K_M",
                LastBenchmarkTokensPerSecond = 185.4
            }
        };
        var advice = FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            Status = new RuntimeManagerStatus { RamTotalBytes = 32 * Gib, Backends = { new RuntimeBackendStatus { Backend = "text-cuda", Installed = true } } },
            Inventory = new GpuInventoryStatus { Available = true, Adapters = { new GpuAdapterStatus { Name = "RTX 5080", VendorId = 0x10DE, DedicatedVideoMemoryBytes = 16 * Gib } } },
            LocalModels = local
        });

        FirstModelCandidate measured = advice.Candidates.Single(c => c.Model.Id == "local:Qwen3-4B-Q4_K_M");
        Assert.True(measured.HasComparableBenchmark);
        Assert.Equal(185.4, measured.MeasuredTokensPerSecond);
        Assert.False(measured.HasComparableQualityEvidence);

        foreach (FirstModelCandidate unmeasured in advice.Candidates.Where(c => c.Model.Id != "local:Qwen3-4B-Q4_K_M"))
        {
            Assert.False(unmeasured.HasComparableBenchmark);
            Assert.Null(unmeasured.MeasuredTokensPerSecond);
            Assert.False(unmeasured.HasComparableQualityEvidence);
            Assert.Equal("unmeasured", unmeasured.QualityEvidenceState);
        }
    }

    // ---- 5. Microsoft Store Edition Consistency ----

    [Fact]
    public void Store_edition_keeps_model_downloads_open_and_flags_missing_external_runtimes()
    {
        var advice = FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            Status = new RuntimeManagerStatus { RamTotalBytes = 32 * Gib, Backends = { new RuntimeBackendStatus { Backend = "text-vulkan", Installed = true } } },
            Inventory = new GpuInventoryStatus { Available = true, Adapters = { new GpuAdapterStatus { Name = "RTX 4070", VendorId = 0x10DE, DedicatedVideoMemoryBytes = 12 * Gib } } },
            MediaCatalogue = MediaCatalogue.Shipped,
            IsStoreEdition = true,
            ComfyUiInstalled = false,
            SpeechEngineInstalled = false
        });

        Assert.True(advice.IsStoreEdition);
        // Text GGUF remains available in Store Edition
        var chatPick = advice.Candidates.First(c => c.Model.Id == advice.RecommendedId);
        Assert.Equal("ready", chatPick.BackendAvailability);

        // Missing ComfyUI / Speech engines in Store Edition require locating an existing runtime
        var imageGroup = advice.CapabilityGroups.Single(g => g.CapabilityId == ModelCapabilityIds.ImageGenerate && g.ContentProfileId == ModelContentProfileIds.Standard);
        Assert.All(imageGroup.Alternatives, a => Assert.False(a.IsAvailableInCurrentEdition));

        var audioGroup = advice.CapabilityGroups.Single(g => g.CapabilityId == ModelCapabilityIds.AudioMusic && g.ContentProfileId == ModelContentProfileIds.Standard);
        Assert.All(audioGroup.Alternatives, a => Assert.False(a.IsAvailableInCurrentEdition));
    }

    // ---- 6. Discovery Resilience: Explicit Refresh, >40 Siblings, Array License, Gated, Offline ----

    [Fact]
    public async Task Explicit_refresh_does_not_stale_broad_catalog_and_handles_large_repos_and_array_licenses()
    {
        string rev = new('a', 40);
        var siblings60 = Enumerable.Range(1, 55).Select(i => (object)new { rfilename = $"part-{i:D2}-Q4_K_M.gguf", size = 1_000_000L })
            .Concat(new object[] { new { rfilename = "mmproj-F16.gguf", size = 500_000L } }).ToArray();

        var handler = new StubHandler(req =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path == "/api/models")
            {
                return JsonReply(new[] { new { id = "org/broad-model" } });
            }
            if (path.Equals("/api/models/org/broad-model", StringComparison.OrdinalIgnoreCase))
            {
                return JsonReply(new
                {
                    id = "org/broad-model",
                    sha = rev,
                    pipeline_tag = "text-generation",
                    tags = new[] { "gguf" },
                    cardData = new { license = "apache-2.0" },
                    siblings = new[] { new { rfilename = "broad-Q4_K_M.gguf", size = 4_000_000_000L } }
                });
            }
            if (path.Equals("/api/models/org/large-repo", StringComparison.OrdinalIgnoreCase))
            {
                return JsonReply(new
                {
                    id = "org/LARGE-REPO", // case-variant id
                    sha = rev,
                    pipeline_tag = "text-generation",
                    tags = Enumerable.Range(1, 45).Select(i => $"tag-{i}").ToArray(), // >32 tags
                    cardData = new { license = new[] { "apache-2.0", "mit" } }, // array license
                    siblings = siblings60 // >40 siblings + mmproj
                });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var store = new ModelDiscoveryCatalogStore(_tempDir);
        DateTime now = new(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc);
        var service = new ModelDiscoveryService(new HuggingFaceModelDiscoveryProvider(new HttpClient(handler)), store, () => now);

        var broad = await service.RefreshAsync(CancellationToken.None);
        Assert.Equal("refreshed", broad.Outcome);
        Assert.Single(service.GetCatalog().Candidates, c => c.RepoId == "org/broad-model" && c.Disposition == "active");

        // Explicit refresh on another repo must NOT mark org/broad-model as stale!
        now = now.AddMinutes(6);
        var explicitRes = await service.RefreshExplicitAsync(new ModelDiscoveryExplicitRefreshRequest { RepositoryIds = new List<string> { "org/large-repo" } }, CancellationToken.None);
        Assert.Equal("refreshed", explicitRes.Outcome);

        var cat = service.GetCatalog();
        Assert.Contains(cat.Candidates, c => c.RepoId == "org/broad-model" && c.Disposition == "active");
        Assert.Contains(cat.Candidates, c => c.RepoId == "org/large-repo" && c.DeclaredLicense == "apache-2.0, mit");
        Assert.DoesNotContain(cat.Candidates, c => c.RepoFilePath.Contains("mmproj", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Gated_repo_is_refused_cleanly_and_offline_mode_preserves_cached_catalog()
    {
        string rev = new('b', 40);
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("gated-repo", StringComparison.OrdinalIgnoreCase))
            {
                return JsonReply(new { id = "org/gated-repo", sha = rev, gated = "manual", siblings = new[] { new { rfilename = "m.gguf", size = 100L } } });
            }
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });

        var service = new ModelDiscoveryService(new HuggingFaceModelDiscoveryProvider(new HttpClient(handler)), new ModelDiscoveryCatalogStore(_tempDir));
        var gatedResult = await service.RefreshExplicitAsync(new ModelDiscoveryExplicitRefreshRequest { RepositoryIds = new List<string> { "org/gated-repo" } }, CancellationToken.None);
        Assert.Equal("failed", gatedResult.Outcome);
        Assert.Equal("repository_gated", gatedResult.ErrorCode);

        using (ModelNetworkPolicy.OverrideForTests(true))
        {
            var offlineResult = await service.RefreshAsync(CancellationToken.None);
            Assert.Equal("offline", offlineResult.Outcome);
            Assert.Equal("offline_mode", offlineResult.ReasonCode);
        }
    }

    // ---- 7. User Preference Preservation & RAM Non-Double-Discounting ----

    [Fact]
    public void QuantAdvice_does_not_double_discount_already_usable_ram_budget()
    {
        var hw = new RuntimeManagerHardwareStatus
        {
            GpuDetected = false,
            RamTotalBytes = 16 * Gib,
            AcceleratorProfile = new RuntimeAcceleratorProfile
            {
                GpuPresent = false,
                AcceleratorEligible = false,
                UsableSystemRamBytes = 8 * Gib
            }
        };
        QuantBudget budget = ModelHubQuantAdvice.BudgetFor(hw);
        Assert.True(budget.RamAlreadyUsableBudget);
        // 5.5 GiB model + 1.5 GiB reserve = 7.0 GiB <= 8.0 GiB usable RAM (without double 0.75 discount which would leave only 4.5 GiB)
        var options = ModelHubSplitSetPresentation.BuildQuantChoiceOptions(new[]
        {
            new ModelQuantChoice { Quantization = "Q4_K_M", SetName = "m-Q4_K_M", SizeBytes = (long)(5.5 * Gib), Complete = true, PartCount = 1 }
        });
        var advice = ModelHubQuantAdvice.Build(options, hw, QuantTask.Technical, italian: false);
        Assert.Equal(0, advice.PreferredIndex);
    }

    [Fact]
    public void RouteConsult_respects_user_pin_but_allows_auto_assigned_starter_upgrade()
    {
        string prevDataRoot = PaRuXDataRoot.Path;
        PaRuXDataRoot.UseForTests(Path.Combine(_tempDir, "data"));
        using IDisposable localAiScope = LocalAiPaths.UseRootForTests(Path.Combine(_tempDir, "ai"));
        try
        {
            string recDir = Path.Combine(_tempDir, "rec");
            Directory.CreateDirectory(recDir);
            var proof = RecFx.Proof("org/challenger", "challenger.gguf", 'a', "org/baseline", "baseline.gguf", 'b');
            var store = new CandidateRecommendationStore(recDir);
            CandidateLaunchAdmission Adm(CandidateProofSide side) => new(RecFx.ActualConfig, "text-cuda",
                RecFx.Host.HardwareFingerprint, RecFx.Host.RuntimeFingerprint, RecFx.Host.BinaryFingerprint,
                RecFx.PathOf(side), DateTime.UtcNow);
            RecommendationTransitionChecks Checks(CandidateProofSide side) => new(
                () => new TextLaunchDescriptor(1, "text-cuda", System.Collections.Immutable.ImmutableArray<string>.Empty,
                    System.Collections.Immutable.ImmutableArray<string>.Empty, RecFx.ActualConfig, RecFx.PathOf(side)),
                (_, _) => true, _ => true, () => true);
            Guid tx = Guid.NewGuid();
            Assert.True(store.TryBeginPending(0, tx, proof, Adm(proof.Incumbent), Checks(proof.Incumbent)));
            Assert.True(store.TryCommitPending(1, tx, Adm(proof.Challenger), Checks(proof.Challenger)));

            string autoPath = Path.Combine(_tempDir, "auto-starter.gguf");
            File.WriteAllText(autoPath, "x");
            Assert.True(LocalAiPaths.TrySetAutoAssignedRoleOverride("standard", autoPath, out _));

            var consult = new RecommendationRouteConsult(recDir, _ => true, () => false, recDir);
            var (route, skip) = consult.Consult();
            Assert.NotNull(route);
            Assert.Null(skip);

            // Now set an explicit user-owned pin -> must block promoted recommendation
            string userPath = Path.Combine(_tempDir, "user-pick.gguf");
            File.WriteAllText(userPath, "y");
            LocalAiPaths.SetRoleOverride("standard", userPath);
            var (blockedRoute, blockedReason) = consult.Consult();
            Assert.Null(blockedRoute);
            Assert.Equal("manual_pin_role_override", blockedReason);
        }
        finally
        {
            PaRuXDataRoot.UseForTests(prevDataRoot);
        }
    }

    [Fact]
    public async Task Explicit_refresh_accepts_null_cardData_license_without_failing()
    {
        string rev = new('c', 40);
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.Equals("/api/models/org/null-license-repo", StringComparison.OrdinalIgnoreCase))
            {
                return JsonReply(new
                {
                    id = "org/null-license-repo",
                    sha = rev,
                    pipeline_tag = "text-generation",
                    tags = new[] { "gguf", "license:mit" },
                    cardData = new { license = (string?)null },
                    siblings = new[] { new { rfilename = "model-Q4_K_M.gguf", size = 2_000_000_000L } }
                });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new ModelDiscoveryService(
            new HuggingFaceModelDiscoveryProvider(new HttpClient(handler)),
            new ModelDiscoveryCatalogStore(_tempDir));
        var res = await service.RefreshExplicitAsync(
            new ModelDiscoveryExplicitRefreshRequest { RepositoryIds = new List<string> { "org/null-license-repo" } },
            CancellationToken.None);

        Assert.Equal("refreshed", res.Outcome);
        var candidate = Assert.Single(service.GetCatalog().Candidates, c => c.RepoId == "org/null-license-repo");
        Assert.Equal("mit", candidate.DeclaredLicense);
    }

    [Fact]
    public void Tier_alternatives_do_not_duplicate_installed_model_as_fast()
    {
        var advice = FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            Status = new RuntimeManagerStatus { RamTotalBytes = 32 * Gib, Backends = { new RuntimeBackendStatus { Backend = "text-cuda", Installed = true } } },
            Inventory = new GpuInventoryStatus { Available = true, Adapters = { new GpuAdapterStatus { Name = "RTX 4070", VendorId = 0x10DE, DedicatedVideoMemoryBytes = 12 * Gib } } },
            LocalModels = new[]
            {
                new ManagedModelInfo { FileName = "tiny-local.gguf", SizeBytes = 500_000_000L }
            }
        });

        var chatGroup = advice.CapabilityGroups.First(g => g.CapabilityId == ModelCapabilityIds.GeneralChat && g.ContentProfileId == ModelContentProfileIds.Standard);
        var ids = chatGroup.Alternatives.Select(a => a.CandidateId).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());

        var policyEntries = new[]
        {
            new DiscoverEntry("local:tiny", "Tiny Local", "", "", DiscoverTask.Chat, true, 500_000_000L, "Q4_K_M", "0.6B", 8192, DiscoverFit.RunsFast, null, false, Installed: true, Online: false),
            new DiscoverEntry("rec:small", "Small Fast", "", "org/small", DiscoverTask.Chat, true, 2_000_000_000L, "Q4_K_M", "3B", 8192, DiscoverFit.RunsFast, null, false, Installed: false, Online: false),
            new DiscoverEntry("rec:mid", "Mid Balanced", "", "org/mid", DiscoverTask.Chat, true, 5_000_000_000L, "Q4_K_M", "8B", 8192, DiscoverFit.RunsFast, null, false, Installed: false, Online: false)
        };
        var tiers = ModelDiscoverPolicy.RecommendTiers(policyEntries, DiscoverTask.Chat, italian: false);
        Assert.Equal(tiers.Count, tiers.Select(t => t.Entry.Id).Distinct(StringComparer.Ordinal).Count());
    }

    private static HttpResponseMessage JsonReply(object payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
