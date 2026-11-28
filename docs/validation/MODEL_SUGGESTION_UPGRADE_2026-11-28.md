# Model Suggestion System Upgrade — Validation Report (2026-11-28)

## Summary
Upgraded PaRuX's end-to-end model suggestion, discovery, hardware-fit, and Model Hub / Onboarding UX to surpass **Locally Uncensored** in catalog breadth, hardware-fit honesty, task coverage, Store/Offline parity, and user control.

## Key Changes Implemented

### 1. Expanded Live-Verified Catalog & Discovery Resilience
- **`src/PaRuX.Server/RecommendedModelsService.cs`**: Expanded curated seeds from 10 to **34 live-verified, ungated Hugging Face GGUF repositories** spanning CPU/8 GB RAM, 8 GB, 12 GB, 16 GB, 24 GB, and 48 GB+ tiers across Chat (Standard + explicit Uncensored lane), Reasoning, Coding, Documents/RAG, and Vision (with `mmproj` flags).
- **`src/PaRuX.Server/ModelCategoryClassifier.cs`**: Extended boundary-aware classification rules (`devstral`, `parakeet`, `ace-step`, `qwen3.5`, `qwen3.8`, `gemma-3`, `gemma-4`), keeping `Abliterated`/`UncensoredRoleplay` ahead of `Vision`.
- **`src/PaRuX.Server/Assets/models/vision-projector-families.json`**: Added `qwen3.5`, `gemma-4`, `gemma-3`, `mistral-small` (`pixtral`), and `moondream`.
- **`src/PaRuX.Server/Assets/media/media-catalogue.json`**: Updated `ace-step` reason to reference ACE-Step 1.5 Turbo in Create > Music while preserving `support: "resolver_only"`.
- **`src/PaRuX.Server/ModelNetworkPolicy.cs`**: Centralized offline gate (`PARUX_OFFLINE_MODE=1`, `CorporateMode`, `OverrideForTests`) wired into `ModelDiscoveryService`, `MediaDiscoveryService`, and `ModelDownloadService`.
- **`src/PaRuX.Server/HuggingFaceModelDiscoveryProvider.cs`**: Raised `MaxFilesPerRepository` to 120 and `MaxTagsPerRepository` to 64 (capping `DeclaredTags` on `ModelDiscoveryCandidate` at 32), added array and explicit `null` `cardData.license` handling + `license:*` tag fallback, case-insensitive repo ID match, `repository_gated`/`repository_unavailable` refusal, and `mmproj`/`MTP/` draft filtering.
- **`src/PaRuX.Server/ModelDiscoveryService.cs` & `MediaDiscoveryService.cs` & `MediaCatalogueService.cs`**: Fixed `RefreshExplicitAsync` so it no longer demotes broad-feed active candidates to `stale`, removed wasted `text-to-audio` HF queries, enforced `MaxRepositoryInspections`, fixed quadratic 5x5 loop in `MediaCatalogueLive.BuildResponse`, and fixed `GET /api/v1/media/discovery?lane=uncensored` hardcoded `"standard"` lane.

### 2. Unified Hardware Fit, Quantization & Honesty Separation
- **`src/PaRuX.Contracts/ApiContracts.cs`**: Added `ModelCapabilityIds.DocumentsRag`, `ModelCapabilityIds.AudioMusic`, `FirstModelTierAlternative`, and additive fields for `EstimateConfidence`, `EstimateBasis`, `DiskStatus`, `BackendAvailability`, `LicenseStatus`, `HasComparableBenchmark`, `MeasuredTokensPerSecond`, `QualityEvidenceState`, `RecommendedTier`, `IsStoreEdition`, `OfflineMode`, and `CatalogFreshness`.
- **`src/PaRuX.Intelligence/QuantLadderPolicy.cs` & `src/PaRuX.App/Services/ModelHubQuantAdvice.cs`**: Added `RamAlreadyUsableBudget` so `ModelHubQuantAdvice.BudgetFor` does not double-discount `UsableSystemRamBytes` by `0.75`.
- **`src/PaRuX.App/Services/ModelHardwareFitEstimator.cs` & `src/PaRuX.Server/RuntimeManagerService.cs`**: Added `EstimateConfidence`, `ReducedContextLength`, and the `32K -> 16K -> 8K -> 4K` context-halving ladder on App side; aligned `EstimateHardwareFitAsync` to use DXGI/UMA-aware `ResolveAdmissionHardwareProfile` and fallback `Math.Max(weightsMib * VramOverheadFactor, weightsMib + RuntimeReserveMib)`.
- **`src/PaRuX.Server/FirstModelAdvisor.cs` & `Program.cs`**: Added `FirstModelAdvisor.Advise(FirstModelAdvisorContext)` unifying local GGUFs, curated seeds, active HF discovery candidates, `MediaCatalogue`, Documents/RAG, Audio, Video, `AiStorageBudgetStatus`, `ModelBenchmarkStore` speeds, `AssignedRolesByPath`, `IsStoreEdition`, `OfflineMode`, and `Alternatives` (`installed`, `fast`, `balanced`, `quality`, deduplicated). Strictly separates compatibility estimates from locally measured tok/s and quality evidence.
- **`src/PaRuX.Server/ModelRoleAutoAssigner.cs`, `RecommendationRouteConsult.cs`, `SmartRouterService.cs`**: `fast` role prefers measured fastest GPU model before smallest-file fallback; `RecommendationRouteConsult` checks `UserRoleOverridePinReason` so auto-assigned starter defaults do not block promoted upgrades while user pins remain respected; `SmartRouterService` distinguishes unmeasured size heuristics from measured capability scores.

### 3. Model Hub & Onboarding UX + Store Parity
- **`src/PaRuX.App/Services/ModelDiscoverPolicy.cs` & `FirstModelRecommendationPresenter.cs`**: Added `DiscoverTask.Audio`, `RecommendTiers`, Store/Gated/Disk gating in `DescribeCard`, localized `ConfidenceLabel` & `LicenseBadge`, and removed unmeasured speed claims (`"so replies are fast"` / `"slower"`).
- **`src/PaRuX.App/Views/ModelHubView.cs`, `ModelHubView.Discover.cs`, `OnboardingView.FirstModel.cs`**: Wired `_firstAdvice` + `_mediaCatalogue` before `RenderDiscover()`, added motivated tier cards (`ModelHub_Discover_Tiers` / `ModelHub_Discover_Tier_{tier}`) gated by `DescribeCard`, fixed `DiscoverUseAsync` for manually-placed local GGUFs without `RepoId`, projected `AudioMusic` and builtin `DocumentsRag` entries into Discover, and surfaced localized confidence/alternatives in Onboarding.

## Comparison vs Locally Uncensored
- **Catalog & Freshness**: PaRuX merges 34 live-verified ungated GGUFs, live Hugging Face discovery, local installed GGUFs, `MediaCatalogue` (image/video/audio), and builtin RAG embeddings—with license/gated/mmproj/offline/stale handling.
- **Hardware & Tradeoff Transparency**: Unified GPU/VRAM/UMA/RAM/disk/quota/backend checks with context-halving ladder, confidence level (`high`/`medium`/`low`), and 4 motivated tiers (`installed`, `fast`, `balanced`, `quality`) instead of opaque single picks.
- **Benchmark Honesty**: Zero fabricated tok/s or quality rankings; measured speeds appear only after comparable local benchmarks.
- **User Choice & Store Compliance**: Explicit user pins are never overwritten, no automatic downloads occur, and Microsoft Store Edition enforces `store_requires_locate` / HTTP 403 on executable downloads while keeping GGUF model downloads available.

## Verification Evidence
- **Live Hugging Face API Probe**: All 34 curated repositories in `RecommendedModelsService.List` verified `200 OK`, `gated=False`, `private=False` against `https://huggingface.co/api/models/...?blobs=true`.
- **`PaRuX.App` Build**: `dotnet build "Sorgente-PaRuX\src\PaRuX.App\PaRuX.App.csproj" -c Debug --no-restore` succeeded with **0 errors**.
- **Unit & Regression Tests (`PaRuX.Server.Tests`)**: Filtered run covering `FirstModel`, `ModelDiscover`, `ModelHardwareFit`, `ModelHub`, `ModelSuggestion`, `ModelDiscovery`, `MediaCatalogue`, `MediaDiscovery`, `MediaFit`, `MediaSelection`, `Recommendation`, `StoreEdition`, `VisionProjector`, `QuantLadder`, `Localization`, `ModelCategory`, and `ModelRole` -> **733 passed, 0 failed, 2 skipped (pre-existing `MediaDiscoveryTests.Live_*`), 735 total**. (Note: multi-GPU hardware profiles in unit tests use deterministic simulated profiles, not physical multi-GPU benchmarks.)
- **Live `PaRuX.Server` Verification**:
  - **Normal Edition**: `RecommendedId: gemma-3-27b-qat`, `Candidates: 38`, `Groups: 10`, `ComparableBenchmarks: 0`, `ExplicitRefresh(>40 files)` -> `outcome=refreshed, candidates=54`. Note: on a clean `PARUX_DATA_ROOT`, `InternetSettingsService.GetEnabled()` defaults to `false` (reporting `OfflineMode: true` until the user enables Internet).
  - **Store Edition**: `Store: True`, Image alternatives `availableInCurrentEdition: False,False,False`, runtime install blocked with `HTTP 403`.
  - **Offline Mode (`PARUX_OFFLINE_MODE=1`)**: `Offline: True`, `Freshness: cached`, `Candidates: 38`, `Offline Refresh: outcome=offline, reason=offline_mode`.
- **FlaUI UI Tests (`PaRuX.UITests`)**: `ModelHubSuggestionsCoverageTests` (2/2 passed: `Suggestions_section_names_the_hardware_basis_and_never_stays_blank`, `Advanced_candidates_expose_discovery_cohort_filters`). `ModelHubSuggestionLaneCoverageTests` failed on `FlaUI.Core.Input.Mouse.SendInput` with `Win32Exception: Accesso negato` (Windows UIPI `SendInput` restriction in this session).
- **Independent Code Reviewer**: Final verdict **PASS** after fixing all 6 review findings (`ModelHubView.Discover.cs`, `FirstModelAdvisor.cs`, `ModelDiscoverPolicy.cs`, `OnboardingView.FirstModel.cs`, `HuggingFaceModelDiscoveryProvider.cs`, and `ModelSuggestionSystemTests.cs`).

## Remaining Limitations
- Local `tok/s` and task-quality comparisons remain intentionally unmeasured (`ComparableBenchmarks: 0`) until the user runs local benchmarks on their machine.
- Multi-GPU hardware tiers (CPU/8 GB, 8 GB, 12 GB, 24 GB, 48 GB+) were validated via deterministic unit profiles and live HF metadata, not on physical machines for each GPU tier (only the local RTX 5080 host was tested live).
- `ace-step` (ACE-Step 1.5 Turbo) remains `support: "resolver_only"` in `media-catalogue.json`.
- Microsoft Store Edition cannot download external executable runtimes in-app; users must locate compatible runtimes in Settings.
- `ModelHubSuggestionLaneCoverageTests` could not complete its mouse click due to Windows UIPI `SendInput` access denial in the current session.
