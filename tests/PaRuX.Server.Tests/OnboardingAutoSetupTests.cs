using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests
{
    public sealed class OnboardingAutoSetupTests
    {
        private const string Rev = "0123456789abcdef0123456789abcdef01234567";
        private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        private const string ModelPath = "quant/model-Q4_K_M.gguf";
        private const long Gb = 1024L * 1024 * 1024;

        private sealed class FakeHost : IAutoSetupHost
        {
            public FirstModelAdvice Advice = FreshDiscoveryAdvice();
            public AutoSetupRuntimeInfo Runtime = new() { Detected = true, ComponentId = "llama-server-vulkan", Ownership = "PARUX_MANAGED", Version = "b10549" };
            public bool ConfirmRuntime = true;
            public int RuntimeConfirmCalls, RuntimeInstallCalls, LicenceCalls, AssignCalls, VerifyCalls, PlanCalls, CancelCalls;
            public List<ModelQuantChoice> Choices = new()
            {
                Choice("Q8_0", 8 * Gb), Choice("Q4_K_M", 4 * Gb, ModelPath), Choice("Q2_K", 2 * Gb)
            };
            public Func<long, CancellationToken, Task<AutoSetupFit>>? OnFit;
            public List<long> FitReadSizes = new();
            public Func<long, AutoSetupFit> Fit = bytes => bytes <= 6 * Gb ? AutoSetupFit.Fits : AutoSetupFit.TooBig;
            public bool VerifiedAlreadyInstalled;
            public IReadOnlyList<string>? AdmissionIds;
            public bool BundledStarter;
            public bool FailQuantLookup;
            public int QuantLookupCalls, AdmissionCalls, AdviceCalls, ManualPreferenceReads, CurrentAdviceReads;
            public Func<CancellationToken, Task<FirstModelAdvice>>? OnReadCurrentAdvice;
            public ChatRoutingPreferenceDto? ChatPreference;
            public Func<CancellationToken, Task<ChatRoutingPreferenceDto?>>? OnReadChatPreference;
            public Action? OnRuntimeCheck;
            public bool FailAdviceLookup;
            public bool LicenceAccepted = true;
            public Queue<List<ModelDownloadStatus>> Polls = new();
            public List<ModelDownloadStatus> LastPoll = new();
            public Func<CancellationToken, Task>? OnPoll;
            public Func<CancellationToken, Task>? OnStart;
            public RoleAutoAssignResponse Roles = new() { Success = true, Summary = "ok" };
            public string? VerifyFailure;
            public ModelQuantChoice? ChosenForPlan;
            public ModelDownloadPlan? ReturnedPlan;
            public Action<ModelDownloadPlan>? AlterPlan;
            public IReadOnlyList<RecommendedModelPublisherFile>? AdmittedPublisherFiles;

            public Task<FirstModelAdvice> GetAdviceAsync(CancellationToken ct)
            {
                AdviceCalls++;
                if (FailAdviceLookup) throw new InvalidOperationException("Current advice unavailable.");
                return Task.FromResult(Advice);
            }
            public Task<AutoSetupRuntimeInfo> GetTextRuntimeAsync(CancellationToken ct)
            { OnRuntimeCheck?.Invoke(); return Task.FromResult(Runtime); }
            public Task<ChatRoutingPreferenceDto?> ReadChatPreferenceAsync(CancellationToken ct)
            { ManualPreferenceReads++; return OnReadChatPreference?.Invoke(ct) ?? Task.FromResult(ChatPreference); }
            public Task<bool> ConfirmRuntimeInstallAsync(AutoSetupRuntimeOffer offer, CancellationToken ct)
            { RuntimeConfirmCalls++; return Task.FromResult(ConfirmRuntime); }
            public Task InstallRuntimeAsync(AutoSetupRuntimeOffer offer, IProgress<InstallProgressPresentation> progress, CancellationToken ct)
            { RuntimeInstallCalls++; return Task.CompletedTask; }
            public Dictionary<string, List<ModelQuantChoice>> ChoicesByRepo = new();
            public bool HasBundledStandardPortableStarter() => BundledStarter;
            public Task<IReadOnlyList<ModelQuantChoice>> GetQuantChoicesAsync(string repoId, CancellationToken ct)
            {
                QuantLookupCalls++;
                if (FailQuantLookup) throw new InvalidOperationException("offline");
                return Task.FromResult<IReadOnlyList<ModelQuantChoice>>(ChoicesByRepo.TryGetValue(repoId, out var list) ? list : Choices);
            }
            public Task<AutoSetupFit> EstimateFitAsync(long totalBytes, CancellationToken ct)
            {
                FitReadSizes.Add(totalBytes);
                return OnFit?.Invoke(totalBytes, ct) ?? Task.FromResult(Fit(totalBytes));
            }
            public Task<ModelDownloadPlan> GetPlanAsync(string repoId, ModelQuantChoice choice, CancellationToken ct, bool textWeightsOnly)
            {
                PlanCalls++;
                ChosenForPlan = choice;
                string path = choice.FilePaths.SingleOrDefault() ?? string.Empty;
                var plan = new ModelDownloadPlan
                {
                    RepoId = repoId, Revision = Rev, SetName = choice.SetName, Quantization = choice.Quantization,
                    Directory = choice.Directory, PartCount = 1, SupportsExpectedPublisherFiles = true,
                    TextWeightsOnly = textWeightsOnly,
                    TextWeightsPublisherDeclaredLicense = textWeightsOnly ? "apache-2.0" : null,
                    Parts = new List<ModelDownloadPlanFile>
                    {
                        new() { Index = 1, FileName = path.Length == 0 ? choice.SetName + ".gguf" : path.Split('/')[^1],
                            SizeBytes = choice.SizeBytes, RepoFilePath = path, Sha256 = Hash }
                    }
                };
                AlterPlan?.Invoke(plan);
                ReturnedPlan = plan;
                return Task.FromResult(plan);
            }
            public async Task<IReadOnlyList<string>?> ReviewLicenceAndStartAsync(ModelDownloadPlan plan, ModelQuantChoice choice,
                IReadOnlyList<RecommendedModelPublisherFile>? expectedPublisherFiles,
                Func<Func<CancellationToken, Task<FirstModelAdvice>>?, Task> ensureAdmissionAsync, CancellationToken ct)
            {
                LicenceCalls++;
                if (OnStart is not null) await OnStart(ct);
                if (!LicenceAccepted) return null;
                await ensureAdmissionAsync(expectedPublisherFiles is null ? null : token =>
                {
                    CurrentAdviceReads++;
                    return OnReadCurrentAdvice?.Invoke(token) ?? Task.FromResult(Advice);
                });
                AdmissionCalls++;
                AdmittedPublisherFiles = expectedPublisherFiles;
                return VerifiedAlreadyInstalled ? Array.Empty<string>() : AdmissionIds ?? new[] { "dl-1" };
            }
            public async Task<IReadOnlyList<ModelDownloadStatus>> ListDownloadsAsync(CancellationToken ct)
            {
                PlainPolls++;
                if (OnPoll != null) await OnPoll(ct);
                if (Polls.Count > 0) LastPoll = Polls.Dequeue();
                return LastPoll;
            }
            public AutoSetupDownloadOwner? AdmittedDownloadOwner { get; set; } = new(7, 11, 13);
            public AutoSetupDownloadOwner? ObservedDownloadOwner = new(7, 11, 13);
            public int ReviewedPolls, ReviewedPreferenceReads, ReviewedAssignCalls, PlainPolls, PlainAssignCalls;
            public Action? OnReviewedPreferenceReturned;
            private void RequireObservedOwner(AutoSetupDownloadOwner owner)
            {
                if (owner != ObservedDownloadOwner) throw new OnboardingDownloadCoreChangedException();
            }
            public async Task<IReadOnlyList<ModelDownloadStatus>> ListReviewedDownloadsAsync(
                AutoSetupDownloadOwner owner, CancellationToken ct)
            {
                RequireObservedOwner(owner);
                ReviewedPolls++;
                if (OnPoll != null) await OnPoll(ct);
                if (Polls.Count > 0) LastPoll = Polls.Dequeue();
                RequireObservedOwner(owner);
                return LastPoll;
            }
            public async Task<ChatRoutingPreferenceDto?> ReadReviewedChatPreferenceAsync(
                AutoSetupDownloadOwner owner, CancellationToken ct)
            {
                RequireObservedOwner(owner);
                ReviewedPreferenceReads++;
                ChatRoutingPreferenceDto? preference = await ReadChatPreferenceAsync(ct);
                RequireObservedOwner(owner);
                OnReviewedPreferenceReturned?.Invoke();
                return preference ?? (OnReadChatPreference is null ? new() { Mode = RouteMode.Auto } : null);
            }
            public Task<RoleAutoAssignResponse> AutoAssignReviewedRolesAsync(AutoSetupDownloadOwner owner, CancellationToken ct)
            {
                RequireObservedOwner(owner);
                ReviewedAssignCalls++;
                AssignCalls++;
                return Task.FromResult(Roles);
            }
            public int CancellationReads;
            public Func<IReadOnlyList<string>, bool, Task<IReadOnlyList<string>>>? OnSettle;

            public Task<IReadOnlyList<string>> SettleDownloadsAsync(AutoSetupDownloadOwner owner,
                IReadOnlyList<string> ids, bool requestStop, CancellationToken ct)
            {
                Assert.Equal(AdmittedDownloadOwner, owner);
                if (requestStop) CancelCalls++; else CancellationReads++;
                return OnSettle?.Invoke(ids, requestStop) ?? Task.FromResult(ids);
            }
            public Task<RoleAutoAssignResponse> AutoAssignRolesAsync(CancellationToken ct) { PlainAssignCalls++; AssignCalls++; return Task.FromResult(Roles); }
            public Queue<string?> VerifyQueue = new();
            public Task<string?> VerifyChatAsync(CancellationToken ct)
            {
                VerifyCalls++;
                return Task.FromResult(VerifyQueue.Count > 0 ? VerifyQueue.Dequeue() : VerifyFailure);
            }
        }

        private static ModelQuantChoice Choice(string quant, long size, string? path = null) => new()
        {
            Quantization = quant, SetName = "m-" + quant, Complete = true, PartCount = 1, SizeBytes = size,
            FilePaths = path == null ? new() : new() { path }
        };

        private static FirstModelAdvice MakeAdvice(string suitability) => new()
        {
            HardwareSummary = "fixture hw",
            RecommendedId = "m1",
            Candidates = new List<FirstModelCandidate>
            {
                new()
                {
                    Suitability = suitability, Rank = 1, Reason = "r",
                    Model = new RecommendedModel
                    {
                        Id = "m1", Title = "Fixture 7B", HuggingFaceRepoId = "fixture/general", QuantHint = "Q4_K_M",
                        EstimatedSizeBytes = 4 * Gb, CapabilityIds = new List<string> { ModelCapabilityIds.GeneralChat }
                    }
                }
            }
        };

        private static readonly DateTimeOffset DiscoveryNow = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

        private static FirstModelAdvice FreshDiscoveryAdvice()
        {
            FirstModelAdvice advice = MakeAdvice("FitsOnGpu");
            advice.DiscoveryFirst = true;
            advice.CatalogFreshness = "live";
            advice.DiscoveryLastSuccessUtc = DiscoveryNow.UtcDateTime;
            SetDiscoveryPin(advice.Candidates[0], ModelPath, 4 * Gb);
            return advice;
        }

        private static void SetDiscoveryPin(FirstModelCandidate candidate, string path, long size)
        {
            candidate.Model.SourceKind = "discovered";
            candidate.Model.ChosenQuant = "Q4_K_M";
            candidate.Model.EstimatedSizeBytes = size;
            candidate.Model.PublicUngatedVerified = true;
            candidate.Model.ProviderObservedUtc = DiscoveryNow.UtcDateTime;
            candidate.Model.ProviderRevision = Rev;
            candidate.Model.ProviderFiles = new() { new() { Path = path, SizeBytes = size, Sha256 = Hash } };
            candidate.LicenseStatus = "permissive";
            candidate.DeclaredLicense = candidate.Model.DeclaredLicense = "apache-2.0";
        }

        [Theory]
        [InlineData("candidate-stale")]
        [InlineData("candidate-unverified")]
        [InlineData("candidate-future")]
        [InlineData("candidate-after-catalogue")]
        [InlineData("same-case-folded-part")]
        [InlineData("same-destination-part")]
        [InlineData("candidate-missing")]
        [InlineData("candidate-unspecified-kind")]
        [InlineData("missing-revision")]
        [InlineData("missing-inventory")]
        [InlineData("unknown-hash")]
        [InlineData("projector")]
        [InlineData("draft-folder")]
        [InlineData("mtp-head")]
        [InlineData("other-format")]
        [InlineData("catalog-stale")]
        [InlineData("catalog-failed")]
        [InlineData("curated")]
        [InlineData("other-capability")]
        [InlineData("gated")]
        [InlineData("not-permissive")]
        public async Task DiscoveryFirst_refuses_ineligible_automatic_candidates_without_quant_lookup(string scenario)
        {
            FirstModelAdvice advice = FreshDiscoveryAdvice();
            FirstModelCandidate candidate = advice.Candidates[0];
            switch (scenario)
            {
                case "candidate-stale": candidate.Model.ProviderObservedUtc = DiscoveryNow.UtcDateTime.AddHours(-25); break;
                case "candidate-unverified": candidate.Model.PublicUngatedVerified = false; break;
                case "candidate-future": candidate.Model.ProviderObservedUtc = DiscoveryNow.UtcDateTime.AddSeconds(1); break;
                case "candidate-after-catalogue": advice.DiscoveryLastSuccessUtc = DiscoveryNow.UtcDateTime.AddTicks(-1); break;
                case "same-case-folded-part":
                case "same-destination-part":
                    candidate.Model.ProviderFiles[0].SizeBytes = 2 * Gb;
                    candidate.Model.ProviderFiles.Add(new()
                    {
                        Path = scenario == "same-case-folded-part" ? ModelPath.ToUpperInvariant() : "other/" + ModelPath,
                        SizeBytes = 2 * Gb, Sha256 = Hash
                    });
                    break;
                case "candidate-missing": candidate.Model.ProviderObservedUtc = null; break;
                case "candidate-unspecified-kind": candidate.Model.ProviderObservedUtc = DateTime.SpecifyKind(DiscoveryNow.UtcDateTime, DateTimeKind.Unspecified); break;
                case "missing-revision": candidate.Model.ProviderRevision = null; break;
                case "missing-inventory": candidate.Model.ProviderFiles.Clear(); break;
                case "unknown-hash": candidate.Model.ProviderFiles[0].Sha256 = "LFS oid not reported"; break;
                case "projector": candidate.Model.ProviderFiles[0].Path = "weights/mmproj.gguf"; break;
                case "draft-folder": candidate.Model.ProviderFiles[0].Path = "weights/draft/model.gguf"; break;
                case "mtp-head": candidate.Model.ProviderFiles[0].Path = "weights/model-mtp.gguf"; break;
                case "other-format": candidate.Model.ProviderFiles[0].Path = "weights/model.safetensors"; break;
                case "catalog-stale": advice.DiscoveryLastSuccessUtc = DiscoveryNow.UtcDateTime.AddHours(-25); break;
                case "catalog-failed": advice.CatalogFreshness = "stale"; break;
                case "curated": candidate.Model.SourceKind = "curated"; break;
                case "other-capability": candidate.Model.CapabilityIds.Clear(); break;
                case "gated": candidate.Model.IsGated = true; break;
                case "not-permissive": candidate.LicenseStatus = "review"; break;
            }
            Assert.Empty(AutoSetupModelPicker.RankedCandidates(advice, DiscoveryNow));
            var host = new FakeHost { Advice = advice, FailQuantLookup = true };
            var service = new OnboardingAutoSetupService(host, new InMemoryAutoSetupStateStore(), now: () => DiscoveryNow);
            AutoSetupState outcome = await service.RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.NoModelFits, outcome.Phase);
            Assert.Contains("no download was attempted", outcome.Message);
            Assert.Equal(0, host.QuantLookupCalls);
            Assert.Equal(0, host.PlanCalls);
            Assert.Equal(0, host.AdmissionCalls);
        }

        [Fact]
        public async Task DiscoveryFirst_permits_fresh_exact_candidate_but_keeps_licence_decline()
        {
            FirstModelAdvice advice = FreshDiscoveryAdvice();
            advice.Candidates.Insert(0, MakeAdvice("FitsOnGpu").Candidates[0]);
            var host = new FakeHost { Advice = advice, LicenceAccepted = false };
            var service = new OnboardingAutoSetupService(host, new InMemoryAutoSetupStateStore(), now: () => DiscoveryNow.AddHours(24));
            Assert.Equal("discovered", Assert.Single(AutoSetupModelPicker.RankedCandidates(advice, DiscoveryNow)).Model.SourceKind);
            AutoSetupState outcome = await service.RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.Cancelled, outcome.Phase);
            Assert.Equal(1, host.QuantLookupCalls);
            Assert.Equal(1, host.LicenceCalls);
            Assert.Equal(0, host.AdmissionCalls);
        }

        [Fact]
        public async Task DiscoveryFirst_expiry_while_reviewing_stops_admission_without_uncertain_queue()
        {
            DateTimeOffset now = DiscoveryNow.AddHours(24);
            var host = new FakeHost { Advice = FreshDiscoveryAdvice() };
            host.OnStart = _ => { now = now.AddTicks(1); return Task.CompletedTask; };
            var service = new OnboardingAutoSetupService(host, new InMemoryAutoSetupStateStore(), now: () => now);
            AutoSetupState outcome = await service.RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.NoModelFits, outcome.Phase);
            Assert.Contains("no download was attempted", outcome.Message);
            Assert.Equal(1, host.LicenceCalls);
            Assert.Equal(0, host.AdmissionCalls);
            Assert.False(outcome.DownloadAdmissionUnconfirmed);
            Assert.Empty(outcome.DownloadIds);
        }

        [Theory]
        [InlineData("revision")]
        [InlineData("repository")]
        [InlineData("path")]
        [InlineData("length")]
        [InlineData("hash")]
        [InlineData("different-display-name")]
        [InlineData("ambiguous-display-casing")]
        [InlineData("unobserved-projector")]
        public async Task DiscoveryFirst_refuses_any_plan_change_even_after_an_exact_quant_choice(string scenario)
        {
            var host = new FakeHost { Advice = FreshDiscoveryAdvice() };
            host.AlterPlan = plan =>
            {
                switch (scenario)
                {
                    case "revision": plan.Revision = new string('a', 40); break;
                    case "repository": plan.RepoId += "-other"; break;
                    case "path": plan.Parts[0].RepoFilePath = "other/" + ModelPath; break;
                    case "length": plan.Parts[0].SizeBytes++; break;
                    case "hash": plan.Parts[0].Sha256 = new string('a', 64); break;
                    case "different-display-name": plan.Parts[0].FileName = "other.gguf"; break;
                    case "ambiguous-display-casing": plan.Parts[0].FileName = plan.Parts[0].FileName.ToUpperInvariant(); break;
                    case "unobserved-projector":
                        plan.Projector = new() { RepoFilePath = "projector.gguf", SizeBytes = Gb, Sha256 = Hash };
                        break;
                }
            };
            var service = new OnboardingAutoSetupService(host, new InMemoryAutoSetupStateStore(), now: () => DiscoveryNow);
            AutoSetupState outcome = await service.RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.NoModelFits, outcome.Phase);
            Assert.Contains("does not match the discovered publisher revision and files", outcome.Message);
            Assert.Equal(1, host.PlanCalls);
            Assert.Equal(0, host.LicenceCalls);
            Assert.Equal(0, host.AdmissionCalls);
        }

        [Fact]
        public async Task DiscoveryFirst_selects_exact_paths_among_same_size_choices_and_admits_verified_plan()
        {
            var host = new FakeHost { Advice = FreshDiscoveryAdvice(), VerifiedAlreadyInstalled = true };
            var unobserved = Choice("Q4_K_M", 4 * Gb);
            unobserved.FilePaths.Add("other/" + ModelPath);
            host.Choices.Insert(0, unobserved);
            var service = new OnboardingAutoSetupService(host, new InMemoryAutoSetupStateStore(), now: () => DiscoveryNow);
            AutoSetupState outcome = await service.RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.Ready, outcome.Phase);
            Assert.Equal(ModelPath, Assert.Single(host.ChosenForPlan!.FilePaths));
            Assert.Equal(1, host.LicenceCalls);
            Assert.Equal(1, host.AdmissionCalls);
            RecommendedModelPublisherFile pin = Assert.Single(host.AdmittedPublisherFiles!);
            Assert.Equal(ModelPath, pin.Path);
            Assert.Equal(4 * Gb, pin.SizeBytes);
            Assert.Equal(Hash, pin.Sha256);
        }

        [Theory]
        [InlineData("exact")]
        [InlineData("file")]
        [InlineData("revision")]
        [InlineData("sha")]
        [InlineData("size")]
        [InlineData("downloaded")]
        public async Task DiscoveryFirst_does_not_assign_roles_from_a_different_completed_download(string variant)
        {
            var host = new FakeHost { Advice = FreshDiscoveryAdvice() };
            ModelDownloadStatus completed = ReviewedCompletion(4 * Gb, ModelPath);
            switch (variant)
            {
                case "file": completed.FileName = "another.gguf"; break;
                case "revision": completed.Revision = new string('b', 40); break;
                case "sha": completed.Sha256 = new string('c', 64); break;
                case "size": completed.TotalBytes--; break;
                case "downloaded": completed.BytesDownloaded--; break;
            }
            host.Polls.Enqueue([completed]);
            var store = new InMemoryAutoSetupStateStore();
            var service = Make(host, store);

            AutoSetupState outcome = await service.RunAsync(CancellationToken.None);

            if (variant == "exact")
            {
                Assert.Equal(AutoSetupPhase.Ready, outcome.Phase);
                Assert.Equal(1, host.AssignCalls);
                Assert.Equal(1, host.VerifyCalls);
                return;
            }

            Assert.Equal(AutoSetupPhase.Failed, outcome.Phase);
            Assert.Equal(AutoSetupPhase.Downloading, outcome.FailedPhase);
            Assert.Contains("does not match the reviewed publisher file", outcome.Message);
            Assert.Equal(new[] { "dl-1" }, outcome.DownloadIds);
            Assert.Equal(0, host.AssignCalls);
            Assert.Equal(0, host.VerifyCalls);

            // Restart does not discard the exact review or requeue when the receipt is still wrong.
            host.Polls.Enqueue([completed]);
            OnboardingAutoSetupService resumed = Make(host, store);
            Assert.True(resumed.TryPrepareRetry());
            Assert.Equal(AutoSetupPhase.Failed, (await resumed.RunAsync(CancellationToken.None)).Phase);
            Assert.Equal(1, host.AdmissionCalls);
            Assert.Equal(0, host.AssignCalls);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task DiscoveryFirst_requires_distinct_completed_files_but_allows_verified_reused_shards(bool duplicate)
        {
            var host = new FakeHost();
            var store = new InMemoryAutoSetupStateStore();
            store.Save(new AutoSetupState
            {
                Phase = AutoSetupPhase.Downloading, DownloadIds = duplicate ? ["dl-1", "dl-2"] : ["dl-1"],
                TotalBytes = 4 * Gb, PartCount = 2, Revision = Rev, DownloadOwner = new(7, 11, 13),
                ReviewedDownloadFiles = [new("part1.gguf", 2 * Gb, Hash), new("part2.gguf", 2 * Gb, Hash)]
            });
            var first = ReviewedCompletion(2 * Gb, "part1.gguf");
            var second = ReviewedCompletion(2 * Gb, "part1.gguf");
            second.Id = "dl-2";
            host.Polls.Enqueue(duplicate ? [first, second] : [first]);

            AutoSetupState outcome = await Make(host, store).RunAsync(CancellationToken.None);
            Assert.Equal(duplicate ? AutoSetupPhase.Failed : AutoSetupPhase.Ready, outcome.Phase);
            Assert.Equal(duplicate ? 0 : 1, host.AssignCalls);
            Assert.Equal(0, host.AdmissionCalls);
        }

        [Theory]
        [InlineData("exact", true)]
        [InlineData("missing-mode", false)]
        [InlineData("extra-projector", false)]
        [InlineData("changed-terms", false)]
        public async Task Discovery_onboarding_licenses_only_the_exact_text_scope(string scenario, bool admit)
        {
            var host = new FakeHost { AlterPlan = plan =>
            {
                if (scenario == "missing-mode") plan.TextWeightsOnly = false;
                if (scenario == "extra-projector") plan.Projector = new() { FileName = "mmproj-fixture.gguf" };
                if (scenario == "changed-terms") plan.TextWeightsPublisherDeclaredLicense = "mit";
            } };
            host.Polls.Enqueue([ReviewedCompletion(4 * Gb, ModelPath)]);
            var result = await Make(host).RunAsync(CancellationToken.None);
            Assert.Equal(admit ? 1 : 0, host.LicenceCalls);
            Assert.Equal(admit ? 1 : 0, host.AdmissionCalls);
            Assert.Equal(admit ? AutoSetupPhase.Ready : AutoSetupPhase.NoModelFits, result.Phase);
        }

        private static ModelDownloadStatus ReviewedCompletion(long size, string publisherPath) =>
            ReviewedProgress("completed", size, size, publisherPath);

        private static ModelDownloadStatus ReviewedProgress(string status, long done, long size, string publisherPath = ModelPath)
        {
            ModelDownloadStatus receipt = Dl(status, done, size);
            receipt.FileName = publisherPath.Split('/')[^1];
            receipt.Revision = Rev;
            receipt.Sha256 = Hash;
            return receipt;
        }

        [Theory]
        [InlineData("file")]
        [InlineData("revision")]
        [InlineData("missing-hash")]
        [InlineData("oversize-total")]
        [InlineData("negative-transferred-bytes")]
        [InlineData("oversize-transferred-bytes")]
        public async Task Guided_setup_never_uses_unbound_active_progress_or_skips_to_a_later_completion(string scenario)
        {
            var host = new FakeHost();
            ModelDownloadStatus progress = ReviewedProgress("downloading", Gb, 4 * Gb);
            switch (scenario)
            {
                case "file": progress.FileName = "unknown.gguf"; break;
                case "revision": progress.Revision = new string('b', 40); break;
                case "missing-hash": progress.Sha256 = null; break;
                case "oversize-total": progress.TotalBytes++; break;
                case "negative-transferred-bytes": progress.BytesDownloaded = -1; break;
                case "oversize-transferred-bytes": progress.BytesDownloaded = progress.TotalBytes + 1; break;
            }
            host.Polls.Enqueue([progress]);
            host.Polls.Enqueue([ReviewedCompletion(4 * Gb, ModelPath)]);
            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.Failed, result.Phase);
            Assert.Equal(AutoSetupPhase.Downloading, result.FailedPhase);
            Assert.Contains("Download progress does not match", result.Message);
            Assert.Equal(new[] { "dl-1" }, result.DownloadIds);
            Assert.Equal(0, host.AssignCalls);
            Assert.Equal(0, host.VerifyCalls);
            Assert.Single(host.Polls);
        }

        [Theory]
        [InlineData("queued", 0)]
        [InlineData("paused", 2)]
        [InlineData("downloading", 4)]
        public async Task Exact_active_progress_does_not_assign_until_verified_completion(string status, int transferredGiB)
        {
            var host = new FakeHost();
            host.Polls.Enqueue([ReviewedProgress(status, transferredGiB * Gb, 4 * Gb)]);
            host.Polls.Enqueue([ReviewedCompletion(4 * Gb, ModelPath)]);
            host.OnPoll = _ =>
            {
                Assert.Equal(0, host.AssignCalls);
                return Task.CompletedTask;
            };
            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.Ready, result.Phase);
            Assert.Empty(host.Polls);
            Assert.Equal(1, host.AssignCalls);
        }

        [Fact]
        public async Task Explicit_existing_split_verification_never_advances_onboarding_even_with_exact_bytes()
        {
            var host = new FakeHost();
            host.Polls.Enqueue([ReviewedProgress("paused", 4 * Gb, 4 * Gb)]);
            ModelDownloadStatus verifiedExisting = ReviewedCompletion(4 * Gb, ModelPath);
            verifiedExisting.Status = ModelDownloadStatus.VerifiedExisting;
            verifiedExisting.VerificationOnly = true;
            host.Polls.Enqueue([verifiedExisting]);
            var state = await Make(host).RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.Failed, state.Phase);
            Assert.Equal(AutoSetupPhase.Downloading, state.FailedPhase);
            Assert.Contains("without assigning any model roles", state.Message);
            Assert.Equal(new[] { "dl-1" }, state.DownloadIds);
            Assert.Equal(0, host.AssignCalls);
            Assert.Equal(0, host.VerifyCalls);
        }

        [Fact]
        public async Task DiscoveryFirst_requires_Core_support_for_expected_pins()
        {
            var host = new FakeHost { AlterPlan = plan => plan.SupportsExpectedPublisherFiles = false };
            var service = new OnboardingAutoSetupService(host, new InMemoryAutoSetupStateStore(), now: () => DiscoveryNow);
            AutoSetupState outcome = await service.RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.NoModelFits, outcome.Phase);
            Assert.Equal(OnboardingAutoSetupService.DiscoveryPinUnsupportedMessage, outcome.Message);
            Assert.Equal(1, host.PlanCalls);
            Assert.Equal(0, host.AdmissionCalls);
            Assert.Null(host.AdmittedPublisherFiles);
        }

        [Fact]
        public async Task Production_setup_with_old_advice_never_looks_up_quants_or_queues_unpinned_downloads()
        {
            var host = new FakeHost { Advice = MakeAdvice("FitsOnGpu"),
                AlterPlan = plan => plan.SupportsExpectedPublisherFiles = false };
            var service = new OnboardingAutoSetupService(host, new InMemoryAutoSetupStateStore(), now: () => DiscoveryNow);
            AutoSetupState outcome = await service.RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.NoModelFits, outcome.Phase);
            Assert.Equal(OnboardingAutoSetupService.DiscoveryPinUnsupportedMessage, outcome.Message);
            Assert.Equal(0, host.QuantLookupCalls);
            Assert.Equal(0, host.PlanCalls);
            Assert.Equal(0, host.LicenceCalls);
            Assert.Equal(0, host.AdmissionCalls);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Selection_uses_current_advice_after_runtime_checks(bool goesOffline)
        {
            var host = new FakeHost { VerifiedAlreadyInstalled = true };
            host.Advice.OfflineMode = !goesOffline;
            host.OnRuntimeCheck = () =>
            {
                host.Advice = FreshDiscoveryAdvice();
                host.Advice.OfflineMode = goesOffline;
            };
            var service = Make(host);
            AutoSetupState outcome = await service.RunAsync(CancellationToken.None);
            Assert.Equal(goesOffline ? AutoSetupPhase.NoModelFits : AutoSetupPhase.Ready, outcome.Phase);
            Assert.Equal(2, host.AdviceCalls);
            Assert.Equal(goesOffline ? 0 : 1, host.QuantLookupCalls);
            Assert.Equal(goesOffline ? 0 : 1, host.AdmissionCalls);
        }

        [Fact]
        public async Task Selection_retry_does_not_use_superseded_fresh_discovery()
        {
            var host = new FakeHost { FailQuantLookup = true, VerifiedAlreadyInstalled = true };
            var service = Make(host);
            Assert.Equal(AutoSetupPhase.Failed, (await service.RunAsync(CancellationToken.None)).Phase);
            host.FailQuantLookup = false;
            host.Advice = FreshDiscoveryAdvice();
            host.Advice.Candidates.Clear();
            host.Advice.RecommendedId = null;

            Assert.True(service.TryPrepareRetry());
            AutoSetupState outcome = await service.RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.NoModelFits, outcome.Phase);
            Assert.Equal(3, host.AdviceCalls);
            Assert.Equal(1, host.QuantLookupCalls); // only the original attempt looked anything up.
            Assert.Equal(0, host.PlanCalls);
            Assert.Equal(0, host.AdmissionCalls);
        }

        [Fact]
        public async Task Selection_does_not_use_old_advice_when_Core_cannot_supply_a_current_snapshot()
        {
            var host = new FakeHost { VerifiedAlreadyInstalled = true };
            host.OnRuntimeCheck = () => host.FailAdviceLookup = true;
            AutoSetupState outcome = await Make(host).RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.Failed, outcome.Phase);
            Assert.Equal(AutoSetupPhase.SelectingModel, outcome.FailedPhase);
            Assert.Contains("Current advice unavailable", outcome.Message);
            Assert.Equal(0, host.QuantLookupCalls);
            Assert.Equal(0, host.AdmissionCalls);
        }

        private static ModelDownloadStatus Dl(string status, long done, long total, string? error = null) => new()
        {
            Id = "dl-1", Status = status, FileName = "m.gguf", BytesDownloaded = done, TotalBytes = total, Error = error,
            VerificationStatus = status == "completed" ? "verified" : null
        };

        private static OnboardingAutoSetupService Make(FakeHost host, IAutoSetupStateStore? store = null) =>
            new(host, store ?? new InMemoryAutoSetupStateStore(), delay: (_, _) => Task.CompletedTask, now: () => DiscoveryNow);

        [Fact]
        public void Runtime_selection_recognizes_real_portable_cpu_component()
        {
            var cpu = new ComponentStatus { Id = "llama-server-cpu", Detected = true, Ownership = ComponentOwnership.PARUX_MANAGED };
            var missingGpu = new ComponentStatus { Id = "llama-server-vulkan", Detected = false };
            Assert.Same(cpu, AutoSetupRuntimeSelection.Select(new[] { missingGpu, cpu }));
            cpu.Detected = false;
            Assert.Null(AutoSetupRuntimeSelection.Select(new[] { missingGpu, cpu }));
        }

        [Fact]
        public void Runtime_selection_preserves_user_managed_precedence_and_prefers_installed_gpu_to_cpu()
        {
            var cpu = new ComponentStatus { Id = "llama-server-cpu", Detected = true, Ownership = ComponentOwnership.PARUX_MANAGED };
            var gpu = new ComponentStatus { Id = "llama-server-vulkan", Detected = true, Ownership = ComponentOwnership.PARUX_MANAGED };
            var user = new ComponentStatus { Id = "llama-server-cuda", Detected = true, Ownership = ComponentOwnership.USER_MANAGED };
            Assert.Same(user, AutoSetupRuntimeSelection.Select(new[] { cpu, gpu, user }));
            Assert.Same(gpu, AutoSetupRuntimeSelection.Select(new[] { cpu, gpu }));
        }

        [Fact]
        public async Task Bundled_portable_starter_skips_catalog_and_role_changes_but_requires_real_chat_verification()
        {
            var host = new FakeHost { BundledStarter = true, FailQuantLookup = true, VerifyFailure = "chat failed" };
            var service = Make(host);
            AutoSetupState first = await service.RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.Failed, first.Phase);
            Assert.Equal(AutoSetupPhase.VerifyingChat, first.FailedPhase);
            Assert.Equal(0, host.QuantLookupCalls);
            Assert.Equal(0, host.PlanCalls);
            Assert.Equal(0, host.LicenceCalls);
            Assert.Equal(0, host.AssignCalls);
            Assert.Equal(1, host.VerifyCalls);

            host.VerifyFailure = null;
            Assert.True(service.TryPrepareRetry());
            AutoSetupState retried = await service.RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.Ready, retried.Phase);
            Assert.Equal(2, host.VerifyCalls);
            Assert.Equal(0, host.AssignCalls);
            Assert.Equal(0, host.QuantLookupCalls);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        public async Task Existing_owner_manual_standard_chat_is_verified_without_download_or_assignment(bool offline, bool wrongAnswer)
        {
            var host = new FakeHost { Advice = ExistingStandardAdvice(offline), ChatPreference = ExistingManualChoice(),
                VerifyFailure = wrongAnswer ? "The local model did not return the code." : null };
            if (!offline)
            {
                var discovery = FreshDiscoveryAdvice();
                host.Advice.CatalogFreshness = discovery.CatalogFreshness;
                host.Advice.DiscoveryLastSuccessUtc = discovery.DiscoveryLastSuccessUtc;
                host.Advice.Candidates.Add(discovery.Candidates[0]);
                host.VerifiedAlreadyInstalled = true; // An inert legacy alternative would still try to change roles.
            }
            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);

            Assert.Equal(wrongAnswer ? AutoSetupPhase.Failed : AutoSetupPhase.Ready, result.Phase);
            Assert.Equal(1, host.ManualPreferenceReads);
            Assert.Equal(1, host.VerifyCalls);
            Assert.Equal(0, host.QuantLookupCalls);
            Assert.Equal(0, host.AdmissionCalls);
            Assert.Equal(0, host.AssignCalls);
            Assert.Equal(0, host.RuntimeInstallCalls);
        }

        [Theory]
        [InlineData("case-drift")]
        [InlineData("unreadable")]
        [InlineData("broken-selector")]
        [InlineData("unsafe-basename")]
        [InlineData("auto")]
        [InlineData("ambiguous")]
        [InlineData("unassigned")]
        [InlineData("nonstandard")]
        [InlineData("no-fit")]
        [InlineData("unknown-runtime")]
        public async Task Nonexact_or_unavailable_standard_assignment_never_bypasses_selection(string scenario)
        {
            var host = new FakeHost { Advice = ExistingStandardAdvice(offline: true), ChatPreference = ExistingManualChoice() };
            var candidate = host.Advice.Candidates.Single();
            switch (scenario)
            {
                case "case-drift": host.ChatPreference = ExistingManualChoice("MODEL.gguf"); break;
                case "unreadable": host.ChatPreference.Unreadable = true; break;
                case "broken-selector": host.ChatPreference.Selector = "parux-manual:other.gguf"; break;
                case "unsafe-basename": host.ChatPreference = ExistingManualChoice("path\\model.gguf"); break;
                case "auto": host.ChatPreference.Mode = RouteMode.Auto; break;
                case "ambiguous": host.Advice.Candidates.Add(candidate); break;
                case "unassigned": candidate.IsCurrentlyAssigned = false; break;
                case "nonstandard": candidate.Model.ContentProfileId = ModelContentProfileIds.Uncensored; break;
                case "no-fit": candidate.Suitability = "TooLarge"; break;
                case "unknown-runtime": candidate.BackendAvailability = "unavailable"; break;
            }
            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.NoModelFits, result.Phase);
            Assert.Equal(0, host.VerifyCalls);
            Assert.Equal(0, host.AdmissionCalls);
            Assert.Equal(0, host.AssignCalls);
        }

        [Theory]
        [InlineData("not-indexed")]
        [InlineData("not-assigned")]
        [InlineData("other-role")]
        [InlineData("unreadable-auto")]
        [InlineData("changed-during-runtime-check")]
        public async Task Owner_choice_blocks_a_fresh_online_replacement_even_without_matching_standard_inventory(string mode)
        {
            FirstModelAdvice discovery = FreshDiscoveryAdvice();
            var host = new FakeHost { Advice = discovery, VerifiedAlreadyInstalled = true, ChatPreference = ExistingManualChoice() };
            if (mode is "not-assigned" or "other-role")
            {
                FirstModelCandidate candidate = ExistingStandardAdvice(offline: false).Candidates.Single();
                candidate.IsCurrentlyAssigned = mode == "other-role";
                if (candidate.IsCurrentlyAssigned) candidate.AssignedRole = "fast";
                discovery.Candidates.Add(candidate);
            }
            if (mode == "unreadable-auto")
                host.ChatPreference = new() { Mode = RouteMode.Auto, Unreadable = true };
            if (mode == "changed-during-runtime-check")
            {
                host.ChatPreference = new() { Mode = RouteMode.Auto };
                host.OnRuntimeCheck = () => host.ChatPreference = ExistingManualChoice();
            }

            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.NoModelFits, result.Phase);
            Assert.Contains("Verify local Chat", result.Message);
            Assert.Equal(1, host.ManualPreferenceReads);
            Assert.Equal(0, host.QuantLookupCalls);
            Assert.Equal(0, host.PlanCalls);
            Assert.Equal(0, host.LicenceCalls);
            Assert.Equal(0, host.AdmissionCalls);
            Assert.Equal(0, host.AssignCalls);
            Assert.Equal(0, host.VerifyCalls);
        }

        [Theory]
        [InlineData("manual")]
        [InlineData("unreadable")]
        [InlineData("read-failed")]
        [InlineData("fit-changed-choice")]
        public async Task New_setup_rechecks_owner_choice_at_licence_acceptance_before_admission(string mode)
        {
            bool duringAdmission = false;
            var host = new FakeHost { Advice = FreshDiscoveryAdvice(), VerifiedAlreadyInstalled = true };
            host.OnStart = _ =>
            {
                duringAdmission = true;
                if (mode == "manual") host.ChatPreference = ExistingManualChoice();
                if (mode == "unreadable") host.ChatPreference = new() { Mode = RouteMode.Auto, Unreadable = true };
                return Task.CompletedTask;
            };
            host.OnFit = (bytes, _) =>
            {
                if (duringAdmission && mode == "fit-changed-choice") host.ChatPreference = ExistingManualChoice();
                return Task.FromResult(host.Fit(bytes));
            };
            host.OnReadChatPreference = _ => duringAdmission && mode == "read-failed"
                ? Task.FromException<ChatRoutingPreferenceDto?>(new InvalidOperationException("fixture read failed"))
                : Task.FromResult(host.ChatPreference);
            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.NoModelFits, result.Phase);
            Assert.Contains("No download was requested", result.Message);
            Assert.False(result.DownloadAdmissionUnconfirmed);
            Assert.Empty(result.DownloadIds);
            Assert.Equal(2, host.ManualPreferenceReads);
            Assert.Equal(1, host.LicenceCalls);
            Assert.Equal(0, host.AdmissionCalls);
            Assert.Equal(0, host.AssignCalls);
            Assert.Equal(0, host.VerifyCalls);
        }

        [Theory]
        [InlineData("removed")]
        [InlineData("revised")]
        [InlineData("wrong-digest")]
        [InlineData("new-terms")]
        [InlineData("ineligible")]
        [InlineData("old-cache")]
        [InlineData("ambiguous")]
        [InlineData("unavailable")]
        [InlineData("transport")]
        [InlineData("retired")]
        [InlineData("other-recommended")]
        [InlineData("same")]
        public async Task Pinned_consent_checks_the_same_eligible_exact_artifact_in_fresh_Core_advice(string scenario)
        {
            using var cancel = new CancellationTokenSource();
            FirstModelAdvice current = FreshDiscoveryAdvice();
            var host = new FakeHost { VerifiedAlreadyInstalled = true };
            host.OnReadCurrentAdvice = ct =>
            {
                ct.ThrowIfCancellationRequested();
                switch (scenario)
                {
                    case "removed": current.Candidates.Clear(); break;
                    case "revised": current.Candidates[0].Model.ProviderRevision = new string('b', 40); break;
                    case "wrong-digest": current.Candidates[0].Model.ProviderFiles[0].Sha256 = new string('b', 64); break;
                    case "new-terms": current.Candidates[0].Model.DeclaredLicense = "mit"; break;
                    case "ineligible": current.Candidates[0].Rank = 0; break;
                    case "old-cache":
                        current.DiscoveryLastSuccessUtc = DiscoveryNow.UtcDateTime.AddMinutes(-1);
                        current.Candidates[0].Model.ProviderObservedUtc = current.DiscoveryLastSuccessUtc;
                        break;
                    case "ambiguous": current.Candidates.Add(FreshDiscoveryAdvice().Candidates[0]); break;
                    case "unavailable": return Task.FromResult<FirstModelAdvice>(null!);
                    case "transport": throw new HttpRequestException("Synthetic unavailable or replaced Core");
                    case "retired": cancel.Cancel(); break;
                    case "other-recommended":
                        FirstModelCandidate other = FreshDiscoveryAdvice().Candidates[0];
                        other.Model.HuggingFaceRepoId = "fixture/alternate";
                        other.Model.Id = "alternate";
                        current.Candidates.Add(other);
                        current.RecommendedId = other.Model.Id;
                        break;
                }
                return Task.FromResult(current);
            };

            AutoSetupState outcome = await Make(host).RunAsync(cancel.Token);
            bool exact = scenario is "other-recommended" or "same";
            Assert.Equal(exact ? AutoSetupPhase.Ready
                : scenario == "retired" ? AutoSetupPhase.Cancelled : AutoSetupPhase.NoModelFits, outcome.Phase);
            Assert.Equal(1, host.CurrentAdviceReads);
            Assert.Equal(1, host.PlanCalls);
            Assert.Equal(exact ? 1 : 0, host.AdmissionCalls);
            Assert.Equal(exact ? 1 : 0, host.AssignCalls);
            Assert.False(outcome.DownloadAdmissionUnconfirmed);
            Assert.Equal("fixture/general", outcome.RepoId);
            if (!exact && scenario != "retired")
                Assert.Equal(OnboardingAutoSetupService.DiscoveryAdviceChangedMessage, outcome.Message);
        }

        [Fact]
        public async Task Ordinary_auto_still_uses_the_existing_discovery_consent_path()
        {
            var host = new FakeHost
            {
                Advice = FreshDiscoveryAdvice(), ChatPreference = new() { Mode = RouteMode.Auto }, LicenceAccepted = false
            };
            _ = await Make(host).RunAsync(CancellationToken.None);
            Assert.Equal(1, host.LicenceCalls);
            Assert.Equal(0, host.AdmissionCalls);
            Assert.Equal(0, host.AssignCalls);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Existing_manual_assignment_does_not_mask_a_prior_unfinished_transfer(bool unconfirmed)
        {
            var host = new FakeHost { Advice = ExistingStandardAdvice(offline: true), ChatPreference = ExistingManualChoice() };
            var store = new InMemoryAutoSetupStateStore();
            store.Save(new AutoSetupState
            {
                Phase = AutoSetupPhase.SelectingModel,
                RepoId = unconfirmed ? null : "fixture/previous",
                DownloadAdmissionUnconfirmed = unconfirmed
            });
            AutoSetupState result = await Make(host, store).RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.NoModelFits, result.Phase);
            Assert.Equal(0, host.ManualPreferenceReads);
            Assert.Equal(0, host.VerifyCalls);
        }

        private static FirstModelAdvice ExistingStandardAdvice(bool offline)
        {
            FirstModelAdvice advice = MakeAdvice("FitsOnGpu");
            advice.DiscoveryFirst = true;
            advice.OfflineMode = offline;
            FirstModelCandidate candidate = advice.Candidates.Single();
            candidate.Model.Id = "local:model";
            candidate.Model.SourceKind = "installed";
            candidate.Model.SizeBasis = "exact_local_file";
            candidate.IsInstalled = true;
            candidate.IsCurrentlyAssigned = true;
            candidate.AssignedRole = "standard";
            return advice;
        }

        private static ChatRoutingPreferenceDto ExistingManualChoice(string file = "model.gguf") => new()
        { Mode = RouteMode.Manual, ManualModelFileName = file, Selector = "parux-manual:" + file };

        [Fact]
        public async Task Missing_portable_starter_keeps_catalog_path_and_does_not_claim_ready_offline()
        {
            var host = new FakeHost { BundledStarter = false, FailQuantLookup = true };
            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.Failed, result.Phase);
            Assert.Equal(AutoSetupPhase.SelectingModel, result.FailedPhase);
            Assert.Equal(1, host.QuantLookupCalls);
            Assert.Equal(0, host.VerifyCalls);
        }

        [Fact]
        public async Task HappyPath_RunsEveryStepInOrder_AndOnlyThenIsReady()
        {
            var host = new FakeHost();
            host.Polls.Enqueue(new() { ReviewedProgress("downloading", Gb, 4 * Gb) });
            host.Polls.Enqueue(new() { ReviewedCompletion(4 * Gb, ModelPath) });
            var service = Make(host);
            var seen = new List<AutoSetupPhase>();
            service.Changed += s => { if (seen.LastOrDefault() != s.State.Phase) seen.Add(s.State.Phase); };

            AutoSetupState result = await service.RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.Ready, result.Phase);
            Assert.Equal("Q4_K_M", result.Quantization);
            Assert.Equal(Rev, result.Revision);
            Assert.Equal(1, host.LicenceCalls);
            Assert.Equal(1, host.AssignCalls);
            Assert.Equal(1, host.VerifyCalls);
            Assert.Equal(0, host.RuntimeInstallCalls);
            Assert.True(seen.IndexOf(AutoSetupPhase.Downloading) < seen.IndexOf(AutoSetupPhase.AssigningRoles));
            Assert.True(seen.IndexOf(AutoSetupPhase.AssigningRoles) < seen.IndexOf(AutoSetupPhase.VerifyingChat));
            Assert.True(seen.IndexOf(AutoSetupPhase.VerifyingChat) < seen.IndexOf(AutoSetupPhase.Ready));
        }

        [Fact]
        public async Task ChatVerificationFailure_IsNeverReady_AndRetryResumesAtVerification()
        {
            var host = new FakeHost { VerifiedAlreadyInstalled = true, VerifyFailure = "The local model did not repeat the verification code." };
            var service = Make(host);

            AutoSetupState first = await service.RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.Failed, first.Phase);
            Assert.Equal(AutoSetupPhase.VerifyingChat, first.FailedPhase);
            Assert.Contains("did not repeat", first.Message);

            host.VerifyFailure = null;
            Assert.True(service.TryPrepareRetry());
            AutoSetupState second = await service.RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.Ready, second.Phase);
            Assert.Equal(1, host.AssignCalls);   // not repeated: retry resumed at the failed step
            Assert.Equal(2, host.VerifyCalls);
        }

        [Fact]
        public async Task Stop_during_plan_admission_marks_download_unconfirmed_without_assigning_roles()
        {
            using var stop = new CancellationTokenSource();
            var host = new FakeHost { OnStart = ct =>
                {
                    Assert.Equal(stop.Token, ct);
                    stop.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                }
            };
            AutoSetupState result = await Make(host).RunAsync(stop.Token);
            Assert.Equal(AutoSetupPhase.Cancelled, result.Phase);
            Assert.True(result.DownloadAdmissionUnconfirmed);
            Assert.Empty(result.DownloadIds);
            Assert.Contains("Check Model Hub > Downloads", result.Message);
            Assert.Equal(0, host.AssignCalls);
            Assert.Equal(0, host.VerifyCalls);
        }

        [Fact]
        public async Task Legacy_unverified_completion_does_not_assign_roles_or_verify_chat()
        {
            var host = new FakeHost();
            ModelDownloadStatus legacy = Dl("completed", 4 * Gb, 4 * Gb);
            legacy.VerificationStatus = "unavailable";
            host.Polls.Enqueue(new() { legacy });
            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.Failed, result.Phase);
            Assert.Equal(AutoSetupPhase.Downloading, result.FailedPhase);
            Assert.Equal(0, host.AssignCalls);
            Assert.Equal(0, host.VerifyCalls);
        }

        [Fact]
        public async Task DownloadFailure_ShowsHonestError_ThenRetryRestartsSelectionAndSucceeds()
        {
            var host = new FakeHost();
            host.Polls.Enqueue(new() { Dl("failed", Gb, 4 * Gb, "disk full") });
            var service = Make(host);

            AutoSetupState failed = await service.RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.Failed, failed.Phase);
            Assert.Equal(AutoSetupPhase.Downloading, failed.FailedPhase);
            Assert.Contains("disk full", failed.Message);
            Assert.Equal(0, host.VerifyCalls);

            host.Polls.Enqueue(new() { ReviewedCompletion(4 * Gb, ModelPath) });
            Assert.True(service.TryPrepareRetry());
            AutoSetupState ok = await service.RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.Ready, ok.Phase);
        }

        [Fact]
        public async Task Retries_AreBoundedPerPhase()
        {
            var host = new FakeHost { VerifiedAlreadyInstalled = true, VerifyFailure = "nope" };
            var service = Make(host);
            await service.RunAsync(CancellationToken.None);

            for (int i = 0; i < OnboardingAutoSetupService.MaxRetriesPerPhase; i++)
            {
                Assert.True(service.TryPrepareRetry());
                await service.RunAsync(CancellationToken.None);
            }

            Assert.False(service.TryPrepareRetry());
            Assert.Equal(AutoSetupPhase.Failed, service.State.Phase);
            Assert.Contains("manual", service.State.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task Cancel_DuringDownload_CancelsTransfer_AndNeverReaches_Ready()
        {
            var host = new FakeHost();
            using var cts = new CancellationTokenSource();
            host.Polls.Enqueue(new() { ReviewedProgress("downloading", Gb, 4 * Gb) });
            host.OnPoll = _ => { cts.Cancel(); return Task.CompletedTask; };
            var service = new OnboardingAutoSetupService(host, new InMemoryAutoSetupStateStore(),
                delay: (_, ct) => { ct.ThrowIfCancellationRequested(); return Task.CompletedTask; }, now: () => DiscoveryNow);

            AutoSetupState result = await service.RunAsync(cts.Token);

            Assert.Equal(AutoSetupPhase.Cancelled, result.Phase);
            Assert.Equal(1, host.CancelCalls);
            Assert.Empty(result.DownloadIds);
            Assert.Equal(0, host.AssignCalls);
            Assert.Equal(0, host.VerifyCalls);

            // The user can start again from the top after a cancel.
            host.OnPoll = null;
            host.Polls.Enqueue(new() { ReviewedCompletion(4 * Gb, ModelPath) });
            service.Start();
            Assert.Equal(AutoSetupPhase.CheckingHardware, service.State.Phase);
            Assert.Equal(AutoSetupPhase.Ready, (await service.RunAsync(CancellationToken.None)).Phase);
        }

        [Fact]
        public async Task Multipart_cancellation_persists_unsettled_part_and_rechecks_without_writes()
        {
            var host = new FakeHost();
            var store = new InMemoryAutoSetupStateStore();
            store.Save(new AutoSetupState
            {
                Phase = AutoSetupPhase.Downloading, DownloadOwner = host.AdmittedDownloadOwner,
                DownloadIds = new() { "first", "second" }
            });
            host.OnSettle = (ids, requestStop) =>
            {
                if (requestStop)
                {
                    AutoSetupState? settled = store.Load();
                    Assert.NotNull(settled);
                    Assert.Equal(AutoSetupPhase.Cancelled, settled.Phase);
                    Assert.Equal(new[] { "first", "second" }, settled.DownloadIds);
                    Assert.Equal(new[] { "first", "second" }, ids);
                    return Task.FromResult<IReadOnlyList<string>>(new[] { "second" });
                }

                Assert.Equal(new[] { "first" }, ids);
                return Task.FromResult(ids);
            };
            using var ct = new CancellationTokenSource();
            ct.Cancel();
            var stopped = await Make(host, store).RunAsync(ct.Token);
            Assert.True(stopped.DownloadCancellationPending);
            Assert.Equal(new[] { "first" }, stopped.DownloadIds);

            var reopened = Make(host, store);
            reopened.Start();
            reopened.Skip();
            reopened.Reset();
            Assert.Equal(AutoSetupPhase.Cancelled, reopened.State.Phase);
            Assert.Equal(new[] { "first" }, reopened.State.DownloadIds);
            await reopened.RecheckCancelledDownloadsAsync(CancellationToken.None);
            Assert.Empty(reopened.State.DownloadIds);
            Assert.False(reopened.State.DownloadCancellationPending);
            Assert.Null(reopened.State.DownloadOwner);
            Assert.Equal(1, host.CancelCalls);
            Assert.Equal(1, host.CancellationReads);
            Assert.Equal(0, host.AdmissionCalls);
            Assert.Equal(0, host.AssignCalls);
            Assert.Equal(0, host.VerifyCalls);
            reopened.Start();
            Assert.Equal(AutoSetupPhase.CheckingHardware, reopened.State.Phase);
        }

        [Theory]
        [InlineData("lost-transport")]
        [InlineData("ack-only")]
        [InlineData("duplicate")]
        [InlineData("foreign")]
        public async Task Multipart_cancellation_keeps_receipts_without_exact_terminal_evidence(string evidence)
        {
            var host = new FakeHost();
            var store = new InMemoryAutoSetupStateStore();
            store.Save(new AutoSetupState
            {
                Phase = AutoSetupPhase.Downloading, DownloadOwner = host.AdmittedDownloadOwner,
                DownloadIds = new() { "first", "second" }
            });
            host.OnSettle = (_, _) => evidence switch
            {
                "lost-transport" => Task.FromException<IReadOnlyList<string>>(new IOException("unconfirmed")),
                "ack-only" => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>()),
                "duplicate" => Task.FromResult<IReadOnlyList<string>>(new[] { "first", "first" }),
                _ => Task.FromResult<IReadOnlyList<string>>(new[] { "first", "unclaimed" })
            };

            using var ct = new CancellationTokenSource();
            ct.Cancel();
            var stopped = await Make(host, store).RunAsync(ct.Token);
            Assert.True(stopped.DownloadCancellationPending);
            Assert.Equal(new[] { "first", "second" }, stopped.DownloadIds);
            Assert.Equal(1, host.CancelCalls);
            Assert.Equal(0, host.AssignCalls);
        }

        [Fact]
        public async Task Legacy_cancellation_does_not_infer_current_Core_owns_saved_receipts()
        {
            var host = new FakeHost();
            var store = new InMemoryAutoSetupStateStore();
            store.Save(new AutoSetupState { Phase = AutoSetupPhase.Downloading, DownloadIds = new() { "known-id" } });
            using var ct = new CancellationTokenSource();
            ct.Cancel();
            var setup = Make(host, store);
            var stopped = await setup.RunAsync(ct.Token);
            setup.Start();
            await setup.RecheckCancelledDownloadsAsync(CancellationToken.None);

            Assert.True(stopped.DownloadCancellationPending);
            Assert.False(stopped.CanCheckDownloadCancellation);
            Assert.Equal(new[] { "known-id" }, setup.State.DownloadIds);
            Assert.Equal(0, host.CancelCalls);
            Assert.Equal(0, host.CancellationReads);
        }

        [Fact]
        public void Cancellation_evidence_rejects_duplicate_missing_running_and_foreign_receipts()
        {
            const string done = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            const string duplicate = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
            const string running = "cccccccccccccccccccccccccccccccc";
            const string missing = "dddddddddddddddddddddddddddddddd";
            var exact = OnboardingDownloadCancellationEvidence.ExactIds(new[]
            {
                done, duplicate, running, missing, "../outside", Guid.Empty.ToString("N"), done.ToUpperInvariant()
            });
            Assert.Equal(4, exact.Count);
            var ids = OnboardingDownloadCancellationEvidence.TerminalIds(exact, new ModelDownloadStatus[]
            {
                new() { Id = done, Status = "cancelled" },
                new() { Id = duplicate, Status = "completed" },
                new() { Id = duplicate, Status = "running" },
                new() { Id = running, Status = "downloading" },
                new() { Id = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee", Status = "failed" }
            });
            Assert.Equal(new[] { done }, ids);
        }

        [Theory]
        [InlineData(false, "Check downloads")]
        [InlineData(true, "Controlla i download")]
        public void Cancellation_presenter_offers_only_a_read_or_manual_recovery(bool italian, string label)
        {
            var state = new AutoSetupState
            {
                Phase = AutoSetupPhase.Cancelled, DownloadIds = new() { "id" }, DownloadOwner = new(7, 11, 13)
            };
            var review = OnboardingAutoSetupPresenter.Present(state, italian);
            Assert.Equal(label, review.PrimaryLabel);
            Assert.True(review.PrimaryEnabled);
            Assert.False(review.ShowRetry);
            Assert.False(review.ShowSkip);
            Assert.False(review.ShowCancel);
            state.DownloadOwner = null;
            Assert.False(OnboardingAutoSetupPresenter.Present(state, italian).PrimaryEnabled);
        }

        [Fact]
        public async Task DecliningTheLicenceReview_DownloadsNothing()
        {
            var host = new FakeHost { LicenceAccepted = false };
            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.Cancelled, result.Phase);
            Assert.Contains("licence", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, host.AssignCalls);
        }

        [Fact]
        public async Task Offline_setup_does_not_lookup_files_even_with_a_cached_recommendation()
        {
            var host = new FakeHost { Advice = MakeAdvice("FitsOnGpu") };
            host.Advice.OfflineMode = true;
            host.Advice.DiscoveryLastSuccessUtc = DateTime.UnixEpoch;

            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.NoModelFits, result.Phase);
            Assert.Contains("offline", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, host.QuantLookupCalls);
            Assert.Equal(0, host.PlanCalls);
            Assert.Equal(0, host.LicenceCalls);
        }

        [Fact]
        public async Task NoModelFits_TooLargeCandidates_DownloadNothingAndLeaveManualPath()
        {
            FirstModelAdvice advice = FreshDiscoveryAdvice();
            advice.Candidates[0].Suitability = "TooLarge";
            var host = new FakeHost { Advice = advice };
            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.NoModelFits, result.Phase);
            Assert.Equal(0, host.PlanCalls);
            Assert.Equal(0, host.LicenceCalls);
            Assert.Contains("Model Hub", result.Message);
            AutoSetupViewModel vm = OnboardingAutoSetupPresenter.Present(result, italian: false);
            Assert.True(vm.ShowSkip);
            Assert.True(vm.PrimaryEnabled);
        }

        [Fact]
        public void StaleReady_WithModelMissing_IsWithdrawn_Named_AndPersisted()
        {
            var store = new InMemoryAutoSetupStateStore();
            store.Save(new AutoSetupState
            {
                Phase = AutoSetupPhase.Ready, ModelTitle = "Qwen3.8-27B", Quantization = "IQ3_XXS",
                Message = "Verified: a local model answered the one-time code. PaRuX is ready.",
                Attempts = new Dictionary<string, int> { ["Downloading"] = 1 }
            });
            var service = Make(new FakeHost(), store);

            Assert.True(service.InvalidateStaleReady(chatModelAvailable: false));

            Assert.Equal(AutoSetupPhase.NotStarted, service.State.Phase);
            Assert.Contains("Qwen3.8-27B", service.State.Message);
            Assert.Equal(1, service.State.Attempts["Downloading"]);
            AutoSetupState reloaded = store.Load()!;
            Assert.Equal(AutoSetupPhase.NotStarted, reloaded.Phase);
            Assert.Contains("Qwen3.8-27B", reloaded.Message);
            AutoSetupViewModel en = OnboardingAutoSetupPresenter.Present(reloaded, italian: false);
            AutoSetupViewModel it = OnboardingAutoSetupPresenter.Present(reloaded, italian: true);
            Assert.Equal("Set up automatically", en.PrimaryLabel);
            Assert.Contains("Qwen3.8-27B", en.Detail);
            Assert.Contains("Qwen3.8-27B", it.Detail);
            Assert.Contains("non è più installato", it.Detail);
            Assert.False(service.InvalidateStaleReady(false)); // idempotent once withdrawn
        }

        [Fact]
        public void StaleReady_WithModelPresent_IsUnchanged()
        {
            var store = new InMemoryAutoSetupStateStore();
            store.Save(new AutoSetupState { Phase = AutoSetupPhase.Ready, ModelTitle = "M", Message = "ok" });
            var service = Make(new FakeHost(), store);

            Assert.False(service.InvalidateStaleReady(chatModelAvailable: true));

            Assert.Equal(AutoSetupPhase.Ready, service.State.Phase);
            Assert.Equal("ok", service.State.Message);
        }

        [Theory]
        [InlineData(AutoSetupPhase.NotStarted)]
        [InlineData(AutoSetupPhase.Downloading)]
        [InlineData(AutoSetupPhase.Failed)]
        [InlineData(AutoSetupPhase.Cancelled)]
        [InlineData(AutoSetupPhase.Skipped)]
        [InlineData(AutoSetupPhase.NoModelFits)]
        public void NonReadyStates_AreNeverTouchedByInvalidateStaleReady(AutoSetupPhase phase)
        {
            var store = new InMemoryAutoSetupStateStore();
            store.Save(new AutoSetupState { Phase = phase, Message = "keep" });
            var service = Make(new FakeHost(), store);

            Assert.False(service.InvalidateStaleReady(chatModelAvailable: false));

            Assert.Equal(phase, service.State.Phase);
            Assert.Equal("keep", service.State.Message);
        }

        [Fact]
        public void Ready_state_offers_start_chatting_not_set_up_again()
        {
            AutoSetupViewModel vm = OnboardingAutoSetupPresenter.Present(
                new AutoSetupState { Phase = AutoSetupPhase.Ready, Message = "ok" }, italian: false);

            Assert.Equal("Start chatting", vm.PrimaryLabel);
            Assert.True(vm.PrimaryEnabled);
        }

        [Fact]
        public async Task Verification_is_retried_when_the_runtime_changed_while_it_ran()
        {
            // Real first run: the managed runtime updater switched the runtime during the chat check, the check
            // reported "changed during verification" and the whole setup stopped on a transient condition.
            var host = new FakeHost();
            host.Polls.Enqueue(new() { ReviewedCompletion(4 * Gb, ModelPath) });
            host.VerifyQueue.Enqueue("Your model or runtime changed during verification. Check the current setup and retry.");
            host.VerifyQueue.Enqueue(null);

            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.Ready, result.Phase);
            Assert.Equal(2, host.VerifyCalls);
        }

        [Fact]
        public async Task A_real_wrong_answer_is_not_retried_automatically()
        {
            var host = new FakeHost { VerifyFailure = "The local model did not return the one-time code." };
            host.Polls.Enqueue(new() { ReviewedCompletion(4 * Gb, ModelPath) });

            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.Failed, result.Phase);
            Assert.Equal(1, host.VerifyCalls);
        }

        [Fact]
        public async Task Falls_back_to_the_next_candidate_when_no_file_of_the_recommended_model_fits()
        {
            // Real clean install on a 16 GB GPU: the recommended 27B had no quantisation that fit and the
            // automatic setup stopped with "No recommended model fits this PC" instead of trying a smaller model.
            FirstModelAdvice advice = FreshDiscoveryAdvice();
            SetDiscoveryPin(advice.Candidates[0], ModelPath, 9 * Gb);
            advice.Candidates.Add(new FirstModelCandidate
            {
                Suitability = "FitsOnGpu", Rank = 2, Reason = "r2",
                Model = new RecommendedModel
                {
                    Id = "m2", Title = "Fixture 8B", HuggingFaceRepoId = "fixture/small", QuantHint = "Q4_K_M",
                    EstimatedSizeBytes = 2 * Gb, CapabilityIds = new List<string> { ModelCapabilityIds.GeneralChat }
                }
            });
            const string SmallerPath = "quant/small-Q4_K_M.gguf";
            SetDiscoveryPin(advice.Candidates[1], SmallerPath, 2 * Gb);
            var host = new FakeHost { Advice = advice };
            host.Fit = bytes => bytes <= 3 * Gb ? AutoSetupFit.Fits : AutoSetupFit.TooBig;
            host.ChoicesByRepo["fixture/general"] = new List<ModelQuantChoice> { Choice("Q4_K_M", 9 * Gb, ModelPath), Choice("Q2_K", 5 * Gb) };
            host.ChoicesByRepo["fixture/small"] = new List<ModelQuantChoice> { Choice("Q4_K_M", 2 * Gb, SmallerPath) };
            host.Polls.Enqueue(new() { ReviewedCompletion(2 * Gb, SmallerPath) });

            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.Ready, result.Phase);
            Assert.Equal("fixture/small", result.RepoId);
            Assert.Equal("Fixture 8B", result.ModelTitle);
            Assert.Contains("Fixture 7B", result.ModelNote);
        }

        [Theory]
        [InlineData("CpuOnly", AutoSetupFit.TooBig, false)]
        [InlineData("SplitWithRam", AutoSetupFit.TooBig, false)]
        [InlineData("CpuOnly", AutoSetupFit.Unknown, false)]
        [InlineData("SplitWithRam", AutoSetupFit.Unknown, false)]
        [InlineData("CpuOnly", AutoSetupFit.Fits, true)]
        [InlineData("SplitWithRam", AutoSetupFit.Tight, true)]
        public async Task Fresh_exact_fit_overrides_old_ram_or_offload_advice(
            string advised, AutoSetupFit result, bool expectedAdmission)
        {
            var host = new FakeHost { Fit = _ => result, VerifiedAlreadyInstalled = true };
            host.Advice.Candidates[0].Suitability = advised;
            AutoSetupState outcome = await Make(host).RunAsync(CancellationToken.None);
            Assert.Equal(expectedAdmission ? AutoSetupPhase.Ready : AutoSetupPhase.NoModelFits, outcome.Phase);
            Assert.Equal(expectedAdmission ? new[] { 4 * Gb, 4 * Gb } : new[] { 4 * Gb }, host.FitReadSizes);
            Assert.Equal(expectedAdmission ? 1 : 0, host.PlanCalls);
            Assert.Equal(expectedAdmission ? 1 : 0, host.AdmissionCalls);
            Assert.Equal(0, host.RuntimeInstallCalls);
        }

        [Theory]
        [InlineData(AutoSetupFit.Fits, true)]
        [InlineData(AutoSetupFit.Tight, true)]
        [InlineData(AutoSetupFit.TooBig, false)]
        [InlineData(AutoSetupFit.Unknown, false)]
        public async Task Review_admits_only_the_same_pin_with_current_positive_fit(
            AutoSetupFit afterReview, bool expectedAdmission)
        {
            var host = new FakeHost { VerifiedAlreadyInstalled = true };
            host.OnStart = _ =>
            {
                Assert.Single(host.FitReadSizes);
                host.Fit = _ => afterReview;
                return Task.CompletedTask;
            };
            var store = new InMemoryAutoSetupStateStore();
            var service = new OnboardingAutoSetupService(host, store, now: () => DiscoveryNow);
            AutoSetupState outcome = await service.RunAsync(CancellationToken.None);

            Assert.Equal(expectedAdmission ? AutoSetupPhase.Ready : AutoSetupPhase.NoModelFits, outcome.Phase);
            Assert.Equal(1, host.LicenceCalls);
            Assert.Equal(1, host.PlanCalls);
            Assert.Equal(new[] { 4 * Gb, 4 * Gb }, host.FitReadSizes);
            Assert.False(outcome.DownloadAdmissionUnconfirmed);
            Assert.False(store.Load()!.DownloadAdmissionUnconfirmed);
            Assert.Equal(expectedAdmission ? 1 : 0, host.AdmissionCalls);
            Assert.Equal(expectedAdmission ? ModelPath : null, host.AdmittedPublisherFiles?.Single().Path);
            Assert.Equal(expectedAdmission ? Hash : null, host.AdmittedPublisherFiles?.Single().Sha256);
            Assert.Equal(expectedAdmission ? 1 : 0, host.AssignCalls);
        }

        [Fact]
        public async Task A_real_estimate_over_synthetic_RAM_falls_closed_after_review_and_explains_why()
        {
            var hardware = new RuntimeManagerHardwareStatus
            {
                RamTotalBytes = 16 * Gb, RamAvailableBytes = 6 * Gb,
                AcceleratorProfile = new RuntimeAcceleratorProfile { Backend = "cpu", UsableSystemRamBytes = 8 * Gb }
            };
            var host = new FakeHost { VerifiedAlreadyInstalled = true };
            host.Advice.Candidates[0].Suitability = "CpuOnly";
            host.Fit = bytes => ModelHardwareFitEstimator.EstimateForOnboarding(bytes, hardware) switch
            {
                ModelFitVerdict.Fits => AutoSetupFit.Fits,
                ModelFitVerdict.Tight => AutoSetupFit.Tight,
                ModelFitVerdict.Big => AutoSetupFit.TooBig,
                _ => AutoSetupFit.Unknown
            };
            host.OnStart = _ =>
            {
                hardware.RamAvailableBytes = 0;
                return Task.CompletedTask;
            };
            AutoSetupState outcome = await Make(host).RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.NoModelFits, outcome.Phase);
            Assert.Equal(0, host.AdmissionCalls);
            Assert.Contains("no download was attempted", OnboardingAutoSetupPresenter.Present(outcome, italian: false).Detail);
            Assert.Contains("Nessun download è partito", OnboardingAutoSetupPresenter.Present(outcome, italian: true).Detail);
        }

        [Theory]
        [InlineData("amd", 0x1002u, "stable", true)]
        [InlineData("intel", 0x8086u, "stable", true)]
        [InlineData("amd", 0x1002u, "missing-inventory", true)]
        [InlineData("amd", 0x1002u, "removed", false)]
        [InlineData("intel", 0x8086u, "replaced", false)]
        [InlineData("intel", 0x8086u, "capacity-changed", false)]
        [InlineData("amd", 0x1002u, "competing-name", false)]
        [InlineData("intel", 0x8086u, "measured-zero", false)]
        public async Task Guided_setup_cannot_use_retired_selected_vulkan_capacity_after_review(
            string vendor, uint vendorId, string observation, bool admitted)
        {
            GpuAdapterStatus Adapter(string name = "Fixture accelerator", int index = 0, int gibibytes = 16) =>
                new() { Name = name, Index = index, VendorId = vendorId, DedicatedVideoMemoryBytes = gibibytes * Gb };
            var hardware = new RuntimeManagerHardwareStatus
            {
                RamTotalBytes = 32 * Gb, RamAvailableBytes = Gb, GpuInventoryAvailable = true,
                GpuInventorySource = "dxgi", GpuAdapters = [Adapter()],
                AcceleratorProfile = new RuntimeAcceleratorProfile
                {
                    Backend = "text-vulkan", Vendor = vendor, InventorySource = "dxgi", GpuPresent = true,
                    AcceleratorEligible = true, DedicatedVideoMemoryBytes = 16 * Gb,
                    UsableSystemRamBytes = 24 * Gb, AdapterName = "Fixture accelerator",
                    DedicatedHeadroom = new(8 * Gb, DiscoveryNow.UtcDateTime)
                }
            };
            var host = new FakeHost { VerifiedAlreadyInstalled = true };
            host.Fit = bytes => ModelHardwareFitEstimator.EstimateForOnboarding(bytes, hardware, DiscoveryNow.UtcDateTime) switch
            {
                ModelFitVerdict.Fits => AutoSetupFit.Fits, ModelFitVerdict.Tight => AutoSetupFit.Tight,
                ModelFitVerdict.Big => AutoSetupFit.TooBig, _ => AutoSetupFit.Unknown
            };
            host.OnStart = _ =>
            {
                Assert.Single(host.FitReadSizes);
                switch (observation)
                {
                    case "missing-inventory": hardware.GpuInventoryAvailable = false; break;
                    case "removed": hardware.GpuAdapters = []; break;
                    case "replaced": hardware.GpuAdapters = [Adapter(name: "Replacement adapter")]; break;
                    case "capacity-changed": hardware.GpuAdapters = [Adapter(gibibytes: 2)]; break;
                    case "competing-name": hardware.GpuAdapters.Add(Adapter(index: 1)); break;
                    case "measured-zero": hardware.AcceleratorProfile!.DedicatedHeadroom = new(0, DiscoveryNow.UtcDateTime); break;
                }
                return Task.CompletedTask;
            };
            AutoSetupState outcome = await Make(host).RunAsync(CancellationToken.None);
            Assert.Equal(admitted ? AutoSetupPhase.Ready : AutoSetupPhase.NoModelFits, outcome.Phase);
            Assert.Equal(new[] { 4 * Gb, 4 * Gb }, host.FitReadSizes);
            Assert.Equal(1, host.PlanCalls);
            Assert.Equal(admitted ? 1 : 0, host.AdmissionCalls);
            Assert.Equal(admitted ? 1 : 0, host.AssignCalls);
            Assert.Equal(0, host.RuntimeInstallCalls);
        }

        [Fact]
        public async Task A_replaced_publisher_pin_during_the_final_fit_read_is_not_submitted()
        {
            const string replacement = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff";
            var host = new FakeHost { VerifiedAlreadyInstalled = true };
            host.OnFit = (_, _) =>
            {
                if (host.FitReadSizes.Count == 2)
                {
                    host.ReturnedPlan!.Parts[0].Sha256 = replacement;
                    host.Advice.Candidates[0].Model.ProviderFiles[0].Sha256 = replacement;
                }
                return Task.FromResult(AutoSetupFit.Fits);
            };
            AutoSetupState outcome = await Make(host).RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.NoModelFits, outcome.Phase);
            Assert.Equal(OnboardingAutoSetupService.DiscoveryPlanChangedMessage, outcome.Message);
            Assert.False(outcome.DownloadAdmissionUnconfirmed);
            Assert.Equal(0, host.AdmissionCalls);
            Assert.Equal(0, host.AssignCalls);
        }

        [Fact]
        public async Task A_part_name_changed_during_final_review_does_not_reach_download_admission()
        {
            var host = new FakeHost { VerifiedAlreadyInstalled = true };
            host.OnFit = (_, _) =>
            {
                if (host.FitReadSizes.Count == 2)
                    host.ReturnedPlan!.Parts[0].FileName = "no-longer-the-reviewed-name.gguf";
                return Task.FromResult(AutoSetupFit.Fits);
            };
            AutoSetupState outcome = await Make(host).RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.NoModelFits, outcome.Phase);
            Assert.Equal(OnboardingAutoSetupService.DiscoveryPlanChangedMessage, outcome.Message);
            Assert.Equal(1, host.LicenceCalls);
            Assert.Equal(0, host.AdmissionCalls);
            Assert.Equal(0, host.AssignCalls);
            Assert.False(outcome.DownloadAdmissionUnconfirmed);
        }

        [Fact]
        public async Task Cancel_during_the_final_fit_read_leaves_no_uncertain_admission()
        {
            using var cancellation = new CancellationTokenSource();
            var host = new FakeHost { VerifiedAlreadyInstalled = true };
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var lateFit = new TaskCompletionSource<AutoSetupFit>(TaskCreationOptions.RunContinuationsAsynchronously);
            host.OnFit = (_, _) =>
            {
                if (host.FitReadSizes.Count != 2) return Task.FromResult(AutoSetupFit.Fits);
                entered.SetResult(true);
                return lateFit.Task; // The hardware host can return despite cancellation.
            };
            Task<AutoSetupState> run = Make(host).RunAsync(cancellation.Token);
            await Task.WhenAny(entered.Task, run).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(entered.Task.IsCompletedSuccessfully);
            Assert.False(run.IsCompleted);
            cancellation.Cancel();
            lateFit.SetResult(AutoSetupFit.Fits);
            AutoSetupState outcome = await run.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(AutoSetupPhase.Cancelled, outcome.Phase);
            Assert.Equal(2, host.FitReadSizes.Count);
            Assert.False(outcome.DownloadAdmissionUnconfirmed);
            Assert.Equal(0, host.AdmissionCalls);
            Assert.Equal(0, host.CancelCalls);
        }

        [Fact]
        public async Task NoModelFits_WhenNoQuantisationFitsTheMemory()
        {
            var host = new FakeHost { Fit = _ => AutoSetupFit.TooBig };
            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.NoModelFits, result.Phase);
            Assert.Equal(0, host.LicenceCalls);
        }

        [Fact]
        public async Task UserManagedRuntime_IsNeverOfferedAnythingOrChanged()
        {
            var host = new FakeHost { VerifiedAlreadyInstalled = true };
            host.Runtime = new AutoSetupRuntimeInfo
            {
                Detected = true, ComponentId = "llama-server-cuda", Ownership = "USER_MANAGED",
                Offer = new AutoSetupRuntimeOffer { ComponentId = "llama-server-cuda", Title = "Newer CUDA build", Reason = "faster" }
            };

            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.Ready, result.Phase);
            Assert.Equal(0, host.RuntimeConfirmCalls);
            Assert.Equal(0, host.RuntimeInstallCalls);
            Assert.Contains("user-managed", result.RuntimeNote, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task BetterBackend_IsInstalledOnlyAfterExplicitConfirmation()
        {
            var offer = new AutoSetupRuntimeOffer { ComponentId = "llama-server-cuda", Title = "CUDA runtime", Reason = "NVIDIA GPU" };

            var declined = new FakeHost { VerifiedAlreadyInstalled = true, ConfirmRuntime = false };
            declined.Runtime = new AutoSetupRuntimeInfo { Detected = true, Ownership = "PARUX_MANAGED", Offer = offer };
            AutoSetupState keep = await Make(declined).RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.Ready, keep.Phase);
            Assert.Equal(1, declined.RuntimeConfirmCalls);
            Assert.Equal(0, declined.RuntimeInstallCalls);

            var accepted = new FakeHost { VerifiedAlreadyInstalled = true, ConfirmRuntime = true };
            accepted.Runtime = new AutoSetupRuntimeInfo { Detected = true, Ownership = "PARUX_MANAGED", Offer = offer };
            await Make(accepted).RunAsync(CancellationToken.None);
            Assert.Equal(1, accepted.RuntimeInstallCalls);
        }

        [Fact]
        public async Task MissingRuntime_NotConfirmed_FailsHonestlyInsteadOfInstallingSilently()
        {
            var host = new FakeHost { ConfirmRuntime = false };
            host.Runtime = new AutoSetupRuntimeInfo
            {
                Detected = false,
                Offer = new AutoSetupRuntimeOffer { ComponentId = "llama-server-vulkan", Title = "Vulkan runtime", Required = true }
            };

            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.Failed, result.Phase);
            Assert.Equal(AutoSetupPhase.CheckingRuntime, result.FailedPhase);
            Assert.Equal(0, host.RuntimeInstallCalls);
        }

        private sealed class SnapshotStore : IAutoSetupStateStore
        {
            public AutoSetupState? AtDownloading;
            public AutoSetupState? Load() => null;
            public void Save(AutoSetupState state) { if (state.Phase == AutoSetupPhase.Downloading) AtDownloading = state.Clone(); }
            public void Clear() { }
        }

        [Theory]
        [InlineData("manual")]
        [InlineData("unreadable")]
        [InlineData("unknown-mode")]
        [InlineData("could-not-read")]
        [InlineData("cancelled-read")]
        public async Task Completed_download_keeps_files_and_pauses_only_the_unconfirmed_role_step(string mode)
        {
            using var cancellation = new CancellationTokenSource();
            var store = new InMemoryAutoSetupStateStore();
            var purchased = new AutoSetupState
            {
                Phase = AutoSetupPhase.Downloading,
                RepoId = "fixture/model",
                Revision = Rev,
                TotalBytes = 4 * Gb,
                DownloadIds = ["dl-1"],
                PartCount = 1, DownloadOwner = new(7, 11, 13),
                ReviewedDownloadFiles = [new("model-Q4_K_M.gguf", 4 * Gb, Hash)]
            };
            store.Save(purchased);
            var host = new FakeHost();
            host.Polls.Enqueue(new() { ReviewedCompletion(4 * Gb, ModelPath) });
            host.OnReadChatPreference = ct => mode switch
            {
                "manual" => Task.FromResult<ChatRoutingPreferenceDto?>(ExistingManualChoice()),
                "unreadable" => Task.FromResult<ChatRoutingPreferenceDto?>(new() { Unreadable = true }),
                "unknown-mode" => Task.FromResult<ChatRoutingPreferenceDto?>(new() { Mode = "fixture-unknown" }),
                "cancelled-read" => CancelRead(ct),
                _ => Task.FromException<ChatRoutingPreferenceDto?>(new InvalidOperationException("inert read error"))
            };

            Task<ChatRoutingPreferenceDto?> CancelRead(CancellationToken ct)
            {
                cancellation.Cancel();
                return Task.FromCanceled<ChatRoutingPreferenceDto?>(ct);
            }

            var service = Make(host, store);
            AutoSetupState paused = await service.RunAsync(cancellation.Token);
            Assert.Equal(AutoSetupPhase.Failed, paused.Phase);
            Assert.Equal(AutoSetupPhase.AssigningRoles, paused.FailedPhase);
            Assert.Equal(OnboardingAutoSetupService.RoleChoicePausedMessage, paused.Message);
            Assert.Equal(purchased.RepoId, paused.RepoId);
            Assert.Equal(purchased.Revision, paused.Revision);
            Assert.Equal(purchased.ReviewedDownloadFiles, paused.ReviewedDownloadFiles);
            Assert.Empty(paused.DownloadIds);
            Assert.False(paused.DownloadAdmissionUnconfirmed);
            Assert.Equal(0, host.CancelCalls);
            Assert.Equal(0, host.AdmissionCalls);
            Assert.Equal(0, host.AssignCalls);
            Assert.Equal(0, host.VerifyCalls);

            var resumedHost = new FakeHost { ChatPreference = new() { Mode = RouteMode.Auto } };
            var restored = Make(resumedHost, store);
            Assert.False(restored.IsResumable);
            Assert.Equal(AutoSetupPhase.Failed, (await restored.RunAsync(default)).Phase);
            Assert.Equal(0, resumedHost.AssignCalls);
            if (mode == "manual")
            {
                resumedHost.ChatPreference = null;
                resumedHost.OnReadChatPreference = _ => Task.FromResult<ChatRoutingPreferenceDto?>(null);
                Assert.True(restored.TryPrepareRetry());
                Assert.Equal(AutoSetupPhase.Failed, (await restored.RunAsync(default)).Phase);
                Assert.Equal(0, resumedHost.AssignCalls);
                Assert.Equal(0, resumedHost.AdmissionCalls);
                resumedHost.ChatPreference = new() { Mode = RouteMode.Auto };
                resumedHost.OnReadChatPreference = null;
            }
            Assert.True(restored.TryPrepareRetry());
            Assert.Equal(AutoSetupPhase.AssigningRoles, restored.State.Phase);
            Assert.Equal(AutoSetupPhase.Ready, (await restored.RunAsync(default)).Phase);
            Assert.Equal(mode == "manual" ? 2 : 1, resumedHost.ManualPreferenceReads);
            Assert.Equal(1, resumedHost.AssignCalls);
            Assert.Equal(1, resumedHost.VerifyCalls);
            Assert.Equal(0, resumedHost.PlanCalls);
            Assert.Equal(0, resumedHost.LicenceCalls);
            Assert.Equal(0, resumedHost.AdmissionCalls);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Paused_role_setup_distinguishes_kept_files_from_an_unverified_chat(bool italian)
        {
            var state = new AutoSetupState
            {
                Phase = AutoSetupPhase.Failed,
                FailedPhase = AutoSetupPhase.AssigningRoles,
                Message = OnboardingAutoSetupService.RoleChoicePausedMessage
            };
            var card = OnboardingAutoSetupPresenter.Present(state, italian);
            Assert.Contains(italian ? "Verifica chat locale" : "Verify local Chat", card.Detail);
            Assert.True(card.ShowRetry);
            Assert.False(card.ShowCancel);
            Assert.False(card.PrimaryEnabled);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Restart_MidDownload_ResumesFromPersistedState_WithoutReplanning(bool newManualChoice)
        {
            // First "process": runs until the download is under way; we keep what it had persisted then.
            var recorder = new SnapshotStore();
            var host = new FakeHost();
            host.Polls.Enqueue(new() { ReviewedCompletion(4 * Gb, ModelPath) });
            await Make(host, recorder).RunAsync(CancellationToken.None);
            Assert.NotNull(recorder.AtDownloading);
            Assert.Equal(new[] { "dl-1" }, recorder.AtDownloading!.DownloadIds);
            Assert.Equal(1, host.LicenceCalls);

            // Second process starts from exactly that persisted state.
            var store = new InMemoryAutoSetupStateStore();
            store.Save(System.Text.Json.JsonSerializer.Deserialize<AutoSetupState>(
                System.Text.Json.JsonSerializer.Serialize(recorder.AtDownloading))!);
            var host2 = new FakeHost { ChatPreference = newManualChoice ? ExistingManualChoice() : null };
            host2.Polls.Enqueue(new() { ReviewedProgress("downloading", 2 * Gb, 4 * Gb) });
            host2.Polls.Enqueue(new() { ReviewedCompletion(4 * Gb, ModelPath) });
            var resumed = new OnboardingAutoSetupService(host2, store, delay: (_, _) => Task.CompletedTask);

            Assert.True(resumed.IsResumable);
            Assert.Equal(AutoSetupPhase.Downloading, resumed.State.Phase);
            AutoSetupState result = await resumed.RunAsync(CancellationToken.None);

            Assert.Equal(newManualChoice ? AutoSetupPhase.Failed : AutoSetupPhase.Ready, result.Phase);
            Assert.Equal(0, host2.PlanCalls);
            Assert.Equal(0, host2.LicenceCalls);   // already reviewed and started before the restart
            Assert.Equal(1, host2.ManualPreferenceReads);
            Assert.Equal(newManualChoice ? 0 : 1, host2.AssignCalls);
        }

        [Theory]
        [InlineData("dl-1")]
        [InlineData(" ")]
        public async Task Ambiguous_admission_receipts_keep_unconfirmed_state_and_do_not_assign(string otherId)
        {
            var host = new FakeHost { AdmissionIds = ["dl-1", otherId] };
            var store = new InMemoryAutoSetupStateStore();

            AutoSetupState outcome = await Make(host, store).RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.Failed, outcome.Phase);
            Assert.Equal(AutoSetupPhase.SelectingModel, outcome.FailedPhase);
            Assert.Contains("ambiguous download receipts", outcome.Message);
            Assert.True(outcome.DownloadAdmissionUnconfirmed);
            Assert.True(Make(host, store).State.DownloadAdmissionUnconfirmed);
            Assert.Empty(outcome.DownloadIds);
            Assert.Equal(1, host.AdmissionCalls);
            Assert.Equal(0, host.AssignCalls);
            Assert.Equal(0, host.VerifyCalls);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Polling_requires_exact_distinct_completed_receipts_before_assigning(bool duplicateInsteadOfSecond)
        {
            var store = new InMemoryAutoSetupStateStore();
            store.Save(new AutoSetupState
            {
                Phase = AutoSetupPhase.Downloading, DownloadIds = ["dl-1", "dl-2"], TotalBytes = 4 * Gb
            });
            var host = new FakeHost();
            ModelDownloadStatus first = Dl("completed", 2 * Gb, 2 * Gb);
            ModelDownloadStatus second = Dl("completed", 2 * Gb, 2 * Gb);
            second.Id = duplicateInsteadOfSecond ? "dl-1" : "dl-2";
            ModelDownloadStatus unrelated = Dl("failed", 0, Gb);
            unrelated.Id = "unrelated";
            host.Polls.Enqueue([second, unrelated, first]);

            AutoSetupState outcome = await Make(host, store).RunAsync(CancellationToken.None);

            if (duplicateInsteadOfSecond)
            {
                Assert.Equal(AutoSetupPhase.Failed, outcome.Phase);
                Assert.Equal(AutoSetupPhase.Downloading, outcome.FailedPhase);
                Assert.Contains("ambiguous download progress", outcome.Message);
                Assert.Equal(new[] { "dl-1", "dl-2" }, outcome.DownloadIds);
                Assert.Equal(0, host.AssignCalls);
                Assert.Equal(0, host.VerifyCalls);
            }
            else
            {
                Assert.Equal(AutoSetupPhase.Ready, outcome.Phase);
                Assert.Empty(outcome.DownloadIds);
                Assert.Equal(1, host.AssignCalls);
                Assert.Equal(1, host.VerifyCalls);
            }
            Assert.Equal(0, host.AdmissionCalls);
        }

        [Fact]
        public async Task Ambiguous_saved_receipts_stop_before_polling_or_replanning()
        {
            var store = new InMemoryAutoSetupStateStore();
            store.Save(new AutoSetupState
            {
                Phase = AutoSetupPhase.Downloading, DownloadIds = ["dl-1", "dl-1"]
            });
            var host = new FakeHost { OnPoll = _ => throw new InvalidOperationException("Must not poll invalid saved IDs.") };

            AutoSetupState outcome = await Make(host, store).RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.Failed, outcome.Phase);
            Assert.Contains("saved download receipts are ambiguous", outcome.Message);
            Assert.Equal(0, host.AdmissionCalls);
            Assert.Equal(0, host.AssignCalls);
            Assert.Equal(0, host.VerifyCalls);
        }

        [Theory]
        [InlineData("missing-owner")]
        [InlineData("replacement-before-poll")]
        [InlineData("replacement-during-poll")]
        [InlineData("replacement-after-preference")]
        [InlineData("exact")]
        public async Task Pinned_receipts_and_role_assignment_stay_with_the_original_observed_Core(string change)
        {
            var owner = new AutoSetupDownloadOwner(7, 11, 13);
            var replacementAtSameAddress = owner with { BootstrapUtcTicks = 19, ProcessStartUtcTicks = 17 };
            var store = new InMemoryAutoSetupStateStore();
            store.Save(new AutoSetupState
            {
                Phase = AutoSetupPhase.Downloading, RepoId = "fixture/previous", Revision = Rev,
                PartCount = 1, ReviewedDownloadFiles = [new("model-Q4_K_M.gguf", 4 * Gb, Hash)], TotalBytes = 4 * Gb,
                DownloadIds = ["dl-1"], DownloadOwner = change == "missing-owner" ? null : owner
            });
            var host = new FakeHost { ChatPreference = new() { Mode = RouteMode.Auto } };
            host.Polls.Enqueue([ReviewedCompletion(4 * Gb, ModelPath)]);
            if (change == "replacement-before-poll") host.ObservedDownloadOwner = replacementAtSameAddress;
            if (change == "replacement-during-poll") host.OnPoll = _ =>
            {
                host.ObservedDownloadOwner = replacementAtSameAddress;
                return Task.CompletedTask;
            };
            if (change == "replacement-after-preference")
                host.OnReviewedPreferenceReturned = () => host.ObservedDownloadOwner = replacementAtSameAddress;

            AutoSetupState result = await Make(host, store).RunAsync(CancellationToken.None);
            bool exact = change == "exact";
            Assert.Equal(exact ? AutoSetupPhase.Ready : AutoSetupPhase.Failed, result.Phase);
            Assert.Equal(exact ? 1 : 0, host.ReviewedAssignCalls);
            Assert.Equal(exact ? 1 : 0, host.VerifyCalls);
            Assert.Equal(0, host.PlainPolls);
            Assert.Equal(0, host.PlainAssignCalls);
            Assert.Equal(0, host.AdmissionCalls);
            if (!exact)
            {
                Assert.Equal(OnboardingAutoSetupService.ExactDownloadCoreUnavailableMessage, result.Message);
                Assert.Equal(change == "replacement-after-preference" ? AutoSetupPhase.AssigningRoles : AutoSetupPhase.Downloading,
                    result.FailedPhase);
                Assert.Equal(change != "replacement-after-preference", result.DownloadIds.Count == 1);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Already_verified_pinned_set_requires_an_admitted_owner_even_when_no_job_was_needed(bool peerKnown)
        {
            var host = new FakeHost { VerifiedAlreadyInstalled = true,
                AdmittedDownloadOwner = peerKnown ? new(7, 11, 13) : null };
            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);
            Assert.Equal(peerKnown ? AutoSetupPhase.Ready : AutoSetupPhase.Failed, result.Phase);
            Assert.Equal(peerKnown ? new AutoSetupDownloadOwner(7, 11, 13) : null, result.DownloadOwner);
            Assert.Equal(peerKnown ? 1 : 0, host.ReviewedAssignCalls);
            Assert.Equal(0, host.PlainAssignCalls);
            Assert.Empty(result.DownloadIds);
        }

        [Fact]
        public async Task Exact_paused_landed_set_leaves_setup_busy_polling_for_explicit_local_review()
        {
            const string firstId = "9764c0cdc05e4a9982b55e64ca6151a5";
            const string nextId = "6521537e28b1492290f29da801d69b7a";
            const string firstName = "fixture-Q4_K_M-00001-of-00002.gguf";
            const string nextName = "fixture-Q4_K_M-00002-of-00002.gguf";
            var store = new InMemoryAutoSetupStateStore();
            var host = new FakeHost();
            var owner = new AutoSetupDownloadOwner(7, 11, 13);
            store.Save(new AutoSetupState
            {
                Phase = AutoSetupPhase.Downloading, RepoId = "fixture/previous", Revision = Rev,
                PartCount = 2, ReviewedDownloadFiles = [new(firstName, 2 * Gb, Hash), new(nextName, 2 * Gb, Hash)],
                TotalBytes = 4 * Gb, DownloadIds = [firstId, nextId], DownloadOwner = owner
            });
            host.Polls.Enqueue([
                new() { Id = firstId, FileName = firstName, Revision = Rev, TotalBytes = 2 * Gb, BytesDownloaded = 2 * Gb,
                    Status = "completed", Sha256 = Hash, VerificationStatus = "verified" },
                new() { Id = nextId, FileName = nextName, Revision = Rev, TotalBytes = 2 * Gb, BytesDownloaded = 2 * Gb,
                    Status = "paused", Sha256 = Hash, VerificationOnly = true, SplitVerificationAttempt = 0 }]);
            host.OnPoll = _ => host.ReviewedPolls > 1
                ? throw new InvalidOperationException("The read-only guidance should not continue polling.") : Task.CompletedTask;
            var setup = Make(host, store);
            var outcome = await setup.RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.ReviewExistingFiles, outcome.Phase);
            Assert.False(setup.IsResumable);
            Assert.False(setup.TryPrepareRetry());
            Assert.Equal(new[] { firstId, nextId }, outcome.DownloadIds);
            Assert.Equal(owner, outcome.DownloadOwner);
            Assert.Equal(AutoSetupPhase.NotStarted, outcome.FailedPhase);
            Assert.Equal(1, host.ReviewedPolls);
            Assert.Equal(0, host.AdmissionCalls + host.CancelCalls + host.AssignCalls + host.VerifyCalls);
            var english = OnboardingAutoSetupPresenter.Present(outcome, false);
            var italian = OnboardingAutoSetupPresenter.Present(outcome, true);
            Assert.Contains("Verify existing files", english.Detail, StringComparison.Ordinal);
            Assert.Contains("Verifica i file esistenti", italian.Detail, StringComparison.Ordinal);
            Assert.False(italian.ShowCancel || italian.ShowRetry || italian.ShowProgress || italian.PrimaryEnabled);
            var reopened = Make(host, store);
            await reopened.RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.ReviewExistingFiles, reopened.State.Phase);
            Assert.Equal(1, host.ReviewedPolls);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Missing_reviewed_transfer_cannot_choose_or_queue_a_replacement(bool laterReappears)
        {
            var store = new InMemoryAutoSetupStateStore();
            var reviewed = new AutoSetupReviewedDownload("model-Q4_K_M.gguf", 4 * Gb, Hash);
            store.Save(new AutoSetupState
            {
                Phase = AutoSetupPhase.Downloading, RepoId = "fixture/previous", Revision = Rev,
                PartCount = 1, ReviewedDownloadFiles = [reviewed], TotalBytes = 4 * Gb,
                DownloadIds = ["dl-1"], DownloadOwner = new(7, 11, 13)
            });
            var host = new FakeHost { VerifiedAlreadyInstalled = true };
            host.Polls.Enqueue([]); // The prior Core evidence is unavailable.
            var outcome = await Make(host, store).RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.Failed, outcome.Phase);
            Assert.Equal(AutoSetupPhase.Downloading, outcome.FailedPhase);
            Assert.Equal(OnboardingAutoSetupService.ExactDownloadReceiptsUnavailableMessage, outcome.Message);
            Assert.Equal(new[] { "dl-1" }, outcome.DownloadIds);
            Assert.Equal(new[] { reviewed }, outcome.ReviewedDownloadFiles);
            Assert.Equal(new AutoSetupDownloadOwner(7, 11, 13), outcome.DownloadOwner);
            Assert.Equal(0, host.AssignCalls);

            if (laterReappears)
            {
                ModelDownloadStatus completed = Dl("completed", 4 * Gb, 4 * Gb);
                completed.FileName = reviewed.FileName;
                completed.Revision = Rev;
                completed.Sha256 = Hash;
                host.Polls.Enqueue([completed]);
            }
            var reopened = Make(host, store);
            Assert.True(reopened.TryPrepareRetry());
            AutoSetupState retried = await reopened.RunAsync(CancellationToken.None);
            Assert.Equal(laterReappears ? AutoSetupPhase.Ready : AutoSetupPhase.Failed, retried.Phase);
            Assert.Equal(laterReappears ? 1 : 0, host.AssignCalls);
            Assert.Equal(0, host.AdviceCalls);
            Assert.Equal(0, host.QuantLookupCalls);
            Assert.Equal(0, host.AdmissionCalls);
        }

        [Theory]
        [InlineData(AutoSetupPhase.SelectingModel)]
        [InlineData(AutoSetupPhase.Failed)]
        public async Task Unconfirmed_pinned_admission_cannot_be_replayed_or_cleared_on_resume(AutoSetupPhase phase)
        {
            var store = new InMemoryAutoSetupStateStore();
            store.Save(new AutoSetupState
            {
                Phase = phase, FailedPhase = AutoSetupPhase.SelectingModel, RepoId = "fixture/previous",
                Revision = Rev, PartCount = 1, TotalBytes = 4 * Gb,
                DownloadAdmissionUnconfirmed = true,
                ReviewedDownloadFiles = [new("model-Q4_K_M.gguf", 4 * Gb, Hash)]
            });
            var host = new FakeHost { VerifiedAlreadyInstalled = true };
            var reopened = Make(host, store);
            Assert.False(reopened.TryPrepareRetry());
            var outcome = await reopened.RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.Failed, outcome.Phase);
            Assert.True(outcome.RequiresManualAdmissionRecovery);
            Assert.False(OnboardingAutoSetupPresenter.Present(outcome, false).ShowRetry);
            Assert.False(OnboardingAutoSetupPresenter.Present(outcome, true).ShowSkip);
            reopened.Skip();
            reopened.Reset();
            reopened.Start();
            Assert.True(store.Load()!.RequiresManualAdmissionRecovery);
            Assert.Equal(0, host.AdviceCalls);
            Assert.Equal(0, host.AdmissionCalls);
            Assert.Equal(0, host.AssignCalls);
        }

        [Fact]
        public async Task Restart_WhenCoreForgotTheJob_ReplansAndFindsTheCompleteFile()
        {
            var store = new InMemoryAutoSetupStateStore();
            store.Save(new AutoSetupState
            {
                Phase = AutoSetupPhase.Downloading, ModelTitle = "Fixture 7B", TotalBytes = 4 * Gb,
                DownloadIds = new List<string> { "gone" }
            });
            var host = new FakeHost { VerifiedAlreadyInstalled = true };   // file finished before Core restarted

            AutoSetupState result = await Make(host, store).RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.Ready, result.Phase);
            Assert.Equal(1, host.LicenceCalls);
            Assert.Empty(result.DownloadIds);
        }

        [Fact]
        public async Task PersistedFailedState_SurvivesRestart_AndCanBeRetried()
        {
            var store = new InMemoryAutoSetupStateStore();
            var host = new FakeHost { VerifiedAlreadyInstalled = true, VerifyFailure = "bad" };
            await Make(host, store).RunAsync(CancellationToken.None);

            var restarted = Make(new FakeHost { VerifiedAlreadyInstalled = true }, store);
            Assert.Equal(AutoSetupPhase.Failed, restarted.State.Phase);
            Assert.True(restarted.TryPrepareRetry());
            Assert.Equal(AutoSetupPhase.Ready, (await restarted.RunAsync(CancellationToken.None)).Phase);
        }

        [Fact]
        public async Task Skip_LeavesManualPath_AndIsNotReady()
        {
            var service = Make(new FakeHost());
            service.Skip();

            Assert.Equal(AutoSetupPhase.Skipped, service.State.Phase);
            Assert.False(service.IsResumable);
            AutoSetupState after = await service.RunAsync(CancellationToken.None);
            Assert.Equal(AutoSetupPhase.Skipped, after.Phase);
        }

        [Fact]
        public async Task StalledDownload_FailsInsteadOfWaitingForever()
        {
            var host = new FakeHost();
            host.LastPoll = new() { ReviewedProgress("downloading", Gb, 4 * Gb) };
            DateTimeOffset now = DiscoveryNow;
            var service = new OnboardingAutoSetupService(host, new InMemoryAutoSetupStateStore(),
                delay: (_, _) => { now = now.AddMinutes(10); return Task.CompletedTask; },
                now: () => now, stallTimeout: TimeSpan.FromMinutes(15));

            AutoSetupState result = await service.RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.Failed, result.Phase);
            Assert.Contains("no progress", result.Message);
        }

        [Fact]
        public async Task RoleAssignmentFailure_IsReported_AndNotReady()
        {
            var host = new FakeHost { VerifiedAlreadyInstalled = true, Roles = new RoleAutoAssignResponse { Success = false, Summary = "no text model" } };
            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);

            Assert.Equal(AutoSetupPhase.Failed, result.Phase);
            Assert.Equal(AutoSetupPhase.AssigningRoles, result.FailedPhase);
            Assert.Equal(0, host.VerifyCalls);
        }

        [Fact]
        public void FileStore_RoundTripsState_AndIgnoresCorruptFiles()
        {
            string dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "autosetup-" + Guid.NewGuid().ToString("N"));
            string path = System.IO.Path.Combine(dir, "state.json");
            try
            {
                var store = new FileAutoSetupStateStore(path);
                Assert.Null(store.Load());
                store.Save(new AutoSetupState { Phase = AutoSetupPhase.Downloading, DownloadIds = new List<string> { "a" } });
                AutoSetupState? loaded = store.Load();
                Assert.Equal(AutoSetupPhase.Downloading, loaded!.Phase);
                Assert.Equal("a", loaded.DownloadIds.Single());
                System.IO.File.WriteAllText(path, "{not json");
                Assert.Null(store.Load());
            }
            finally { try { System.IO.Directory.Delete(dir, true); } catch { } }
        }

        [Fact]
        public async Task Picker_PrefersHintedQuantThatFits_AndSkipsIncompleteSets()
        {
            var candidate = MakeAdvice("FitsOnGpu").Candidates[0];
            var choices = new List<ModelQuantChoice>
            {
                Choice("Q8_0", 8 * Gb),
                Choice("Q5_K_M", 5 * Gb),
                new() { Quantization = "Q4_K_M", SetName = "x", Complete = false, SizeBytes = 4 * Gb },
                Choice("Q4_K_S", 3 * Gb)
            };

            ModelQuantChoice? picked = await AutoSetupModelPicker.PickQuantAsync(choices, candidate,
                b => Task.FromResult(b <= 6 * Gb ? AutoSetupFit.Fits : AutoSetupFit.TooBig));

            Assert.Equal("Q4_K_S", picked!.Quantization);   // hinted Q4_K_M is incomplete, so next preferred
        }

        [Theory]
        [InlineData("IQ1_S")]
        [InlineData("IQ1_M")]
        [InlineData("IQ2_XXS")]
        [InlineData("IQ2_M")]
        [InlineData("Q2_K")]
        public async Task Picker_NeverChoosesAQuantisationBelowThreeBits(string lowQuant)
        {
            // Real first run: a 27B on a 16 GB card was set up as IQ1_S because it was the only file that "fit".
            // A 1-2 bit model is not a usable first model; the setup must move to a smaller model instead.
            var candidate = MakeAdvice("FitsOnGpu").Candidates[0];
            var choices = new List<ModelQuantChoice> { Choice(lowQuant, 3 * Gb) };

            ModelQuantChoice? picked = await AutoSetupModelPicker.PickQuantAsync(choices, candidate,
                b => Task.FromResult(AutoSetupFit.Fits));

            Assert.Null(picked);
        }

        [Fact]
        public async Task Falls_back_to_a_smaller_model_instead_of_a_one_bit_quantisation_of_the_big_one()
        {
            FirstModelAdvice advice = FreshDiscoveryAdvice();
            SetDiscoveryPin(advice.Candidates[0], ModelPath, 9 * Gb);
            advice.Candidates.Add(new FirstModelCandidate
            {
                Suitability = "FitsOnGpu", Rank = 2, Reason = "r2",
                Model = new RecommendedModel
                {
                    Id = "m2", Title = "Fixture 8B", HuggingFaceRepoId = "fixture/small", QuantHint = "Q4_K_M",
                    EstimatedSizeBytes = 2 * Gb, CapabilityIds = new List<string> { ModelCapabilityIds.GeneralChat }
                }
            });
            const string SmallerPath = "quant/small-Q4_K_M.gguf";
            SetDiscoveryPin(advice.Candidates[1], SmallerPath, 2 * Gb);
            var host = new FakeHost { Advice = advice };
            host.Fit = bytes => bytes <= 3 * Gb ? AutoSetupFit.Fits : AutoSetupFit.TooBig;
            host.ChoicesByRepo["fixture/general"] = new List<ModelQuantChoice> { Choice("IQ1_S", 2 * Gb), Choice("Q4_K_M", 9 * Gb, ModelPath) };
            host.ChoicesByRepo["fixture/small"] = new List<ModelQuantChoice> { Choice("Q4_K_M", 2 * Gb, SmallerPath) };
            host.Polls.Enqueue(new() { ReviewedCompletion(2 * Gb, SmallerPath) });

            AutoSetupState result = await Make(host).RunAsync(CancellationToken.None);

            Assert.Equal("fixture/small", result.RepoId);
            Assert.Equal("Q4_K_M", result.Quantization);
        }

        [Fact]
        public async Task Picker_RejectsAFileFarSmallerThanTheModelItClaimsToQuantise()
        {
            // The fixture model is estimated at 4 GB; a 0.5 GB file under its name is not a quantisation of it.
            var candidate = MakeAdvice("FitsOnGpu").Candidates[0];
            var choices = new List<ModelQuantChoice> { Choice("Q4_0", Gb / 2), Choice("Q4_K_M", 4 * Gb) };

            ModelQuantChoice? picked = await AutoSetupModelPicker.PickQuantAsync(choices, candidate,
                b => Task.FromResult(AutoSetupFit.Fits));

            Assert.Equal("Q4_K_M", picked!.Quantization);
        }

        [Fact]
        public async Task Discovery_picker_does_not_substitute_a_different_or_ambiguous_quant()
        {
            FirstModelCandidate candidate = MakeAdvice("FitsOnGpu").Candidates[0];
            candidate.Model.SourceKind = "discovered";
            candidate.Model.ChosenQuant = "Q4_K_M";
            candidate.LicenseStatus = "permissive";
            ModelQuantChoice wrong = Choice("Q5_K_M", 4 * Gb);
            ModelQuantChoice changed = Choice("Q4_K_M", 5 * Gb);
            ModelQuantChoice exact = Choice("Q4_K_M", 4 * Gb);
            static Task<AutoSetupFit> Fit(long _) => Task.FromResult(AutoSetupFit.Fits);

            Assert.Null(await AutoSetupModelPicker.PickQuantAsync([wrong, changed], candidate, Fit));
            Assert.Same(exact, await AutoSetupModelPicker.PickQuantAsync([wrong, exact], candidate, Fit));
            Assert.Null(await AutoSetupModelPicker.PickQuantAsync([exact, Choice("Q4_K_M", 4 * Gb)], candidate, Fit));
        }

        [Fact]
        public void Setup_uses_the_higher_core_rank_for_unpinned_equally_fitting_alternatives()
        {
            FirstModelAdvice advice = MakeAdvice("FitsOnGpu");
            advice.RecommendedId = null;
            FirstModelCandidate higher = MakeAdvice("FitsOnGpu").Candidates[0];
            higher.Rank = 100;
            higher.Model.HuggingFaceRepoId = "fixture/alternative";
            advice.Candidates.Add(higher);
            Assert.Same(higher, AutoSetupModelPicker.PickCandidate(advice));
        }

        [Fact]
        public void Picker_ExcludesUncensoredAndRuntimeBlockedCandidates()
        {
            FirstModelAdvice advice = MakeAdvice("FitsOnGpu");
            advice.Candidates[0].Model.ContentProfileId = ModelContentProfileIds.Uncensored;
            Assert.Null(AutoSetupModelPicker.PickCandidate(advice));

            advice = MakeAdvice("FitsOnGpu");
            advice.Candidates[0].RuntimeRequirementState = "NeedsRuntimeUpdate";
            Assert.Null(AutoSetupModelPicker.PickCandidate(advice));
        }

        [Fact]
        public void Italian_setup_card_is_friendly_without_changing_existing_phase_permissions()
        {
            AutoSetupState[] phases =
            {
                new() { Phase = AutoSetupPhase.NotStarted },
                new() { Phase = AutoSetupPhase.Ready },
                new() { Phase = AutoSetupPhase.NoModelFits },
                new() { Phase = AutoSetupPhase.Failed, Message = "Unknown reason" },
                new() { Phase = AutoSetupPhase.Cancelled },
                new() { Phase = AutoSetupPhase.Downloading, ModelTitle = "Qwen" },
                new() { Phase = AutoSetupPhase.VerifyingChat }
            };
            foreach (AutoSetupState state in phases)
            {
                AutoSetupViewModel en = OnboardingAutoSetupPresenter.Present(state, italian: false);
                AutoSetupViewModel it = OnboardingAutoSetupPresenter.Present(state, italian: true);
                Assert.Equal(en.PrimaryEnabled, it.PrimaryEnabled);
                Assert.Equal(en.ShowRetry, it.ShowRetry);
                Assert.Equal(en.ShowCancel, it.ShowCancel);
                Assert.Equal(en.ShowSkip, it.ShowSkip);
                Assert.Equal(en.ShowProgress, it.ShowProgress);
                Assert.False(string.IsNullOrWhiteSpace(it.Headline));
                Assert.False(string.IsNullOrWhiteSpace(it.Detail));
            }
            Assert.Contains("PaRuX è pronto", OnboardingAutoSetupPresenter.Present(
                new AutoSetupState { Phase = AutoSetupPhase.Ready }, italian: true).Headline);
            Assert.Contains("Nessun modello", OnboardingAutoSetupPresenter.Present(
                new AutoSetupState { Phase = AutoSetupPhase.NoModelFits }, italian: true).Headline);
        }

        [Fact]
        public void Every_auto_setup_phase_has_an_Italian_headline_that_differs_from_English_and_no_jargon_leaks_in_step_titles()
        {
            foreach (AutoSetupPhase phase in Enum.GetValues<AutoSetupPhase>())
            {
                var state = new AutoSetupState { Phase = phase, Message = "x" };
                AutoSetupViewModel en = OnboardingAutoSetupPresenter.Present(state, italian: false);
                AutoSetupViewModel it = OnboardingAutoSetupPresenter.Present(state, italian: true);
                Assert.False(string.IsNullOrWhiteSpace(it.Headline), phase.ToString());
                Assert.NotEqual(en.Headline, it.Headline);
                // Plain language for a first-time user: no engine/role/runtime vocabulary in the step title or the start text.
                Assert.DoesNotContain("runtime", en.Headline, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("roles", en.Headline, StringComparison.OrdinalIgnoreCase);
            }
            string start = OnboardingAutoSetupPresenter.Present(new AutoSetupState { Phase = AutoSetupPhase.NotStarted }, italian: false).Detail;
            Assert.DoesNotContain("runtime", start, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("licence", start, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Failed_setup_always_offers_a_next_action_in_plain_words()
        {
            AutoSetupViewModel failed = OnboardingAutoSetupPresenter.Present(
                new AutoSetupState { Phase = AutoSetupPhase.Failed, Message = "Reading hardware failed: boom" }, italian: false);
            Assert.Contains("try again", failed.Detail, StringComparison.OrdinalIgnoreCase);
            Assert.True(failed.ShowRetry && failed.ShowSkip);
        }

        [Fact]
        public void Italian_auto_setup_failure_uses_localized_runtime_recovery_without_private_model_path()
        {
            var state = new AutoSetupState
            {
                Phase = AutoSetupPhase.Failed,
                Message = @"File not found: C:\private\Qwen3-Q4_K_M.gguf"
            };
            var vm = OnboardingAutoSetupPresenter.Present(state, italian: true);
            Assert.True(vm.ShowRetry);
            Assert.True(vm.ShowSkip);
            Assert.Contains("Model Hub", vm.Detail);
            Assert.DoesNotContain(@"C:\private", vm.Detail);
            Assert.Contains("Configurazione", vm.Headline);
        }

        [Fact]
        public void Presenter_ShowsRetryAndSkipOnFailure_AndCancelWhileRunning()
        {
            AutoSetupViewModel failed = OnboardingAutoSetupPresenter.Present(
                new AutoSetupState { Phase = AutoSetupPhase.Failed, Message = "x" }, italian: false);
            Assert.True(failed.ShowRetry);
            Assert.True(failed.ShowSkip);

            AutoSetupViewModel running = OnboardingAutoSetupPresenter.Present(
                new AutoSetupState { Phase = AutoSetupPhase.Downloading, ModelTitle = "M" }, italian: false);
            Assert.True(running.ShowCancel);
            Assert.True(running.ShowProgress);
            Assert.False(running.PrimaryEnabled);
        }
    }
}
