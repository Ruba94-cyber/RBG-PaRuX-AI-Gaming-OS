using PaRuX.Contracts;
using PaRuX.Server;
using System.Diagnostics;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Activation paths proven with fixture candidates; production AUTO stays closed (no evidence qualifies).</summary>
public sealed class CandidateRecommendationServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-rec-service", Guid.NewGuid().ToString("N"));
    private readonly CandidateUtilityComparisonProof _proof =
        RecFx.Proof("org/challenger", "challenger.gguf", 'a', "org/baseline", "baseline.gguf", 'b');
    private readonly FakeRecRuntime _runtime = new();
    private readonly FakeRecProofs _proofs;
    private readonly CandidateRecommendationStore _store;
    private readonly FakeRecFence _fence;

    public CandidateRecommendationServiceTests()
    {
        Directory.CreateDirectory(_root);
        _proofs = new FakeRecProofs(_proof);
        _store = new CandidateRecommendationStore(Path.Combine(_root, "state"));
        _fence = new FakeRecFence(_runtime);
        _runtime.Serve(_proof.Incumbent);
    }

    private CandidateRecommendationService Service(Action<string>? crash = null, TimeSpan? health = null,
        ICandidateRecommendationStore? store = null, IRecommendationRuntime? runtime = null,
        Func<long, TimeSpan>? healthRecoveryBudgetFor = null) =>
        new(store ?? _store, runtime ?? _runtime, _proofs, _fence, RecFx.Models, crash,
            health ?? TimeSpan.FromMilliseconds(300), _root, healthRecoveryBudgetFor: healthRecoveryBudgetFor);

    private Task<RecommendationTransitionResult> Promote(CandidateRecommendationService service, long generation = 0,
        bool consent = true, CancellationToken ct = default) =>
        service.PromoteAsync(_proof.Challenger.Identity.CandidateKey, "challenger.gguf", generation, consent, ct);


    private CandidateRecommendationService PolicyService(string? policy) =>
        new(_store, _runtime, _proofs, _fence, RecFx.Models, null, TimeSpan.FromMilliseconds(300), _root,
            promotionPolicy: policy is null ? null : () => policy);

    private Task<RecommendationTransitionResult> AutoPromote(CandidateRecommendationService service) =>
        service.TryAutoPromoteAsync(_proof.Challenger.Identity.CandidateKey, "challenger.gguf", CancellationToken.None);

    [Fact]
    public async Task Auto_promotion_under_the_auto_policy_commits_through_the_same_transaction_and_is_observable()
    {
        CandidateRecommendationService service = PolicyService(ModelDiscoveryPolicyValues.PromotionAutoPromoteClearlyBetter);
        RecommendationTransitionResult result = await AutoPromote(service);
        Assert.True(result.IsCommitted, result.Reason);
        Assert.Equal(_proof.ProofSha256, _store.Load().GetActiveRecord()!.Proof.ProofSha256);
        Assert.Equal(RecommendationTransitionResult.Committed, service.LastAutomaticAttempt!.Outcome);
    }

    [Theory]
    [InlineData(ModelDiscoveryPolicyValues.PromotionAskBeforeReplacing)]
    [InlineData(ModelDiscoveryPolicyValues.PromotionNeverReplacePinnedOrManual)]
    [InlineData(null)]
    public async Task Auto_promotion_is_refused_unless_the_policy_pre_approves_it(string? policy)
    {
        CandidateRecommendationService service = PolicyService(policy);
        RecommendationTransitionResult result = await AutoPromote(service);
        Assert.Equal(RecommendationTransitionResult.Refused, result.Outcome);
        Assert.Equal("promotion_policy_requires_confirmation", result.Reason);
        Assert.Empty(_runtime.Loads);
        Assert.Null(_store.Load().Active);
        Assert.Equal("promotion_policy_requires_confirmation", service.LastAutomaticAttempt!.ReasonCode);
    }

    [Theory]
    [InlineData("review-evidence", "intent_rejected")]
    [InlineData("manual-choice", "manual_pin_chat_manual")]
    [InlineData("gaming", "gaming_active")]
    [InlineData("current", "committed")]
    public async Task Current_durable_intent_is_required_at_the_inner_dispatch_boundary(string change, string expectedReason)
    {
        void WhileAwaitingLaunch()
        {
            switch (change)
            {
                case "review-evidence": _proofs.SnapshotCurrent = false; break;
                case "manual-choice":
                    File.WriteAllText(Path.Combine(_root, "chat-model-routing.json"),
                        """{"Mode":"manual","AutoProfile":"balanced","ManualModelFileName":"pinned.gguf"}""");
                    break;
                case "gaming": _runtime.Gaming = true; break;
            }
        }

        var runtime = new RecheckingDispatchRuntime(_runtime, WhileAwaitingLaunch);
        var result = await Promote(Service(runtime: runtime));
        Assert.Equal(expectedReason, result.Reason);
        Assert.Equal(1, runtime.Checks);
        Assert.Equal(change == "current", result.IsCommitted);
        Assert.Equal(change == "current" ? 1 : 0, _runtime.Loads.Count);
        Assert.Equal(0, _runtime.Stops);
        Assert.Equal(change == "current", _store.Load().Active is not null);
        Assert.Null(_store.Load().Pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_owner_choice_retires_only_the_pending_review_and_does_not_replace_the_live_choice_or_active_record(
        bool fileRefusedBeforeNextRead)
    {
        Assert.True((await Promote(Service())).IsCommitted);
        var originalRecommendation = _store.Load().GetActiveRecord();
        var next = RecFx.Proof("org/new", "new.gguf", 'c', "org/challenger", "challenger.gguf", 'a');
        _proofs.Proof = next;
        var owner = RecFx.Proof("org/owner", "owner.gguf", 'd', "org/challenger", "challenger.gguf", 'a').Challenger;
        var runtime = new RecheckingDispatchRuntime(_runtime, () =>
        {
            _runtime.Serve(owner);
            File.WriteAllText(Path.Combine(_root, "chat-model-routing.json"),
                """{"Mode":"manual","AutoProfile":"balanced","ManualModelFileName":"owner.gguf"}""");
        }, fileRefusedBeforeNextRead);
        var result = await Service(runtime: runtime).PromoteAsync(next.Challenger.Identity.CandidateKey,
            next.Challenger.Identity.ManagedFileName, 2, true, CancellationToken.None);
        Assert.Equal("manual_pin_chat_manual", result.Reason);
        Assert.Equal(fileRefusedBeforeNextRead ? 0 : 1, runtime.Checks);
        Assert.Single(_runtime.Loads);
        Assert.Equal(0, _runtime.Stops);
        Assert.Equal((RecFx.PathOf(owner), owner.Identity.LocalSha256), _runtime.Loaded);
        Assert.Null(_store.Load().Pending);
        Assert.Equal(originalRecommendation!.Proof.ProofSha256, _store.Load().GetActiveRecord()?.Proof.ProofSha256);
    }

    [Theory]
    [InlineData("after_load", true)]
    [InlineData("before_commit", true)]
    [InlineData("after_load", false)]
    [InlineData("before_commit", false)]
    public async Task Foreign_runtime_after_a_successful_load_is_never_stopped_or_overwritten_by_failure_recovery(
        string changeAt, bool ownerPin)
    {
        Assert.True((await Promote(Service())).IsCommitted);
        var originalRecommendation = _store.Load().GetActiveRecord();
        var next = RecFx.Proof("org/new", "new.gguf", 'c', "org/challenger", "challenger.gguf", 'a');
        _proofs.Proof = next;
        var owner = RecFx.Proof("org/owner", "owner.gguf", 'd', "org/challenger", "challenger.gguf", 'a').Challenger;
        var result = await Service(point =>
        {
            if (point != changeAt) return;
            _runtime.Serve(owner);
            if (ownerPin)
                File.WriteAllText(Path.Combine(_root, "chat-model-routing.json"),
                    """{"Mode":"manual","AutoProfile":"balanced","ManualModelFileName":"owner.gguf"}""");
        }).PromoteAsync(next.Challenger.Identity.CandidateKey, next.Challenger.Identity.ManagedFileName,
            2, true, CancellationToken.None);
        Assert.Equal(ownerPin ? "manual_pin_chat_manual" : "runtime_recovery_unconfirmed", result.Reason);
        Assert.Equal(2, _runtime.Loads.Count);
        Assert.Equal(0, _runtime.Stops);
        Assert.Equal((RecFx.PathOf(owner), owner.Identity.LocalSha256), _runtime.Loaded);
        Assert.Null(_store.Load().Pending);
        Assert.Equal(originalRecommendation!.Proof.ProofSha256, _store.Load().GetActiveRecord()?.Proof.ProofSha256);
    }

    private sealed class RecheckingDispatchRuntime(FakeRecRuntime inner, Action whileWaiting,
        bool fileRefusedBeforeNextRead = false) : IRecommendationRuntime
    {
        public int Checks { get; private set; }
        public bool GamingActive => inner.GamingActive;
        public bool StopRequested => inner.StopRequested;
        public bool TextRuntimeRunning => inner.TextRuntimeRunning;
        public Task<IAsyncDisposable> AcquireWriterAsync(CancellationToken ct) => inner.AcquireWriterAsync(ct);
        public Task<bool> IsHealthyAsync(CancellationToken ct) => inner.IsHealthyAsync(ct);
        public bool StopText() => inner.StopText();
        public Task<RuntimeLoadResult> LoadExactAsync(IAsyncDisposable writer, string role, string key, string path,
            string sha256, CancellationToken ct) => inner.LoadExactAsync(writer, role, key, path, sha256, ct);

        public async Task<RuntimeLoadResult> LoadReviewedExactAsync(IAsyncDisposable writer, string role, string key, string path,
            string sha256, Func<CancellationToken, Task<bool>> stillReviewed, CancellationToken ct)
        {
            whileWaiting();
            if (fileRefusedBeforeNextRead) return new RuntimeLoadResult { Success = false, Role = role };
            Checks++;
            if (!await stillReviewed(ct)) return new RuntimeLoadResult { Success = false, Role = role };
            return await inner.LoadExactAsync(writer, role, key, path, sha256, ct);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Reviewed_confirmation_is_bound_to_the_independent_proof_before_the_durable_transition(
        bool wrongSha, bool wrongSize)
    {
        var identity = _proof.Challenger.Identity;
        var pin = new CandidateUtilityReviewedPublisherPin(
            wrongSha ? new string('f', 64) : identity.LocalSha256,
            wrongSize ? identity.SizeBytes + 1 : identity.SizeBytes);
        RecommendationTransitionResult result = await Service().PromoteAsync(identity.CandidateKey,
            identity.ManagedFileName, 0, true, CancellationToken.None, reviewedPublisherPin: pin);
        if (wrongSha || wrongSize)
        {
            Assert.Equal("promotion_reviewed_pin_changed", result.Reason);
            Assert.Equal(0, _store.Load().Generation);
            Assert.Null(_store.Load().Pending);
            Assert.Null(_store.Load().Active);
            Assert.Empty(_runtime.Loads);
        }
        else
        {
            Assert.True(result.IsCommitted, result.Reason);
            Assert.Equal(2, _store.Load().Generation);
            Assert.Equal(identity.LocalSha256, _store.Load().GetActiveRecord()!.Proof.Challenger.Identity.LocalSha256);
            Assert.Equal(identity.SizeBytes, _store.Load().GetActiveRecord()!.Proof.Challenger.Identity.SizeBytes);
        }
    }

    [Theory]
    [InlineData("new-digest")]
    [InlineData("different-incumbent")]
    [InlineData("missing-legacy-pin")]
    [InlineData("automatic")]
    [InlineData("different-generation")]
    public async Task Proof_bound_manual_transition_refuses_before_pending_and_without_runtime_load(string change)
    {
        var challenger = _proof.Challenger.Identity;
        var incumbent = _proof.Incumbent.Identity;
        var pin = new CandidateUtilityReviewedPublisherPin(challenger.LocalSha256, challenger.SizeBytes);
        var witness = new CandidatePairRecommendationProofWitness(_proof.ProofSha256, incumbent.CandidateKey,
            incumbent.ManagedFileName, change == "different-incumbent" ? new string('7', 40) : incumbent.Revision,
            new(incumbent.LocalSha256, incumbent.SizeBytes));
        var binding = Assert.IsType<ReviewedProofPromotionBinding>(ReviewedProofPromotionBinding.Capture(
            change == "different-generation" ? 1 : 0, challenger.CandidateKey, challenger.ManagedFileName,
            new(challenger.Revision, challenger.LocalSha256, challenger.SizeBytes), witness));
        if (change == "new-digest")
        {
            var changed = _proof with { EvidenceLedgerSha256 = new string('7', 64) };
            _proofs.Proof = changed with { ProofSha256 = CandidateUtilityProofDigest.Proof(changed) };
        }
        var result = await Service().PromoteAsync(challenger.CandidateKey, challenger.ManagedFileName, 0, true,
            default, automatic: change == "automatic", reviewedPublisherPin: change == "missing-legacy-pin" ? null : pin,
            reviewedProof: binding);
        Assert.Equal("promotion_reviewed_proof_changed", result.Reason);
        Assert.Equal(0, _store.Load().Generation);
        Assert.Null(_store.Load().Pending);
        Assert.Null(_store.Load().Active);
        Assert.Empty(_runtime.Loads);
    }

    [Theory]
    [InlineData(ModelDiscoveryPolicyValues.PromotionAskBeforeReplacing)]
    [InlineData(ModelDiscoveryPolicyValues.PromotionNeverReplacePinnedOrManual)]
    [InlineData(ModelDiscoveryPolicyValues.PromotionAutoPromoteClearlyBetter)]
    public async Task A_confirmed_click_works_under_every_policy(string policy)
    {
        RecommendationTransitionResult result = await Promote(PolicyService(policy));
        Assert.True(result.IsCommitted, result.Reason);
    }

    [Theory]
    [InlineData("pin")]
    [InlineData("gaming")]
    [InlineData("stop")]
    public async Task Auto_policy_never_overrides_a_pin_gaming_or_shutdown(string scenario)
    {
        switch (scenario)
        {
            case "pin":
                CapabilityRoutingPreferenceStore.Set("standard", "balanced", new SetScopedRoutingOverrideRequest
                { Mode = "force", CandidateKey = new string('a', 64), Revision = new string('b', 40), ManagedFileName = "x.gguf" }, _root);
                break;
            case "gaming": _runtime.Gaming = true; break;
            case "stop": _runtime.Stop = true; break;
        }
        RecommendationTransitionResult result = await AutoPromote(
            PolicyService(ModelDiscoveryPolicyValues.PromotionAutoPromoteClearlyBetter));
        Assert.Equal(RecommendationTransitionResult.Refused, result.Outcome);
        Assert.Equal(scenario == "pin" ? "manual_pin_scoped" : scenario == "gaming" ? "gaming_active" : "server_stopping",
            result.Reason);
        Assert.Empty(_runtime.Loads);
        Assert.Null(_store.Load().Active);
    }

    [Fact]
    public async Task Auto_policy_without_a_positive_proof_changes_nothing()
    {
        _proofs.Proof = null;
        RecommendationTransitionResult result = await AutoPromote(
            PolicyService(ModelDiscoveryPolicyValues.PromotionAutoPromoteClearlyBetter));
        Assert.Equal(RecommendationTransitionResult.Refused, result.Outcome);
        Assert.StartsWith("proof_", result.Reason);
        Assert.Empty(_runtime.Loads);
    }

    [Fact]
    public async Task A_policy_tightened_while_waiting_for_the_writer_stops_the_automatic_switch()
    {
        string current = ModelDiscoveryPolicyValues.PromotionAutoPromoteClearlyBetter;
        var service = new CandidateRecommendationService(_store, _runtime, _proofs, _fence, RecFx.Models, null,
            TimeSpan.FromMilliseconds(300), _root, promotionPolicy: () => current);
        _runtime.OnAcquireWriter = () => current = ModelDiscoveryPolicyValues.PromotionAskBeforeReplacing;
        RecommendationTransitionResult result = await AutoPromote(service);
        Assert.Equal("promotion_policy_requires_confirmation", result.Reason);
        Assert.Empty(_runtime.Loads);
    }
    [Theory]
    [InlineData("before_pending", 0)]
    [InlineData("after_pending", 0)]
    [InlineData("after_load", 2)]
    [InlineData("before_commit", 2)]
    public async Task Revoked_auto_promotion_never_commits_and_preserves_or_restores_the_incumbent(
        string revokeAt, int expectedLoads)
    {
        string current = ModelDiscoveryPolicyValues.PromotionAutoPromoteClearlyBetter;
        var service = new CandidateRecommendationService(_store, _runtime, _proofs, _fence, RecFx.Models,
            point => { if (point == revokeAt) current = ModelDiscoveryPolicyValues.PromotionAskBeforeReplacing; },
            TimeSpan.FromMilliseconds(300), _root, promotionPolicy: () => current);

        RecommendationTransitionResult result = await AutoPromote(service);

        Assert.False(result.IsCommitted);
        Assert.Equal("promotion_policy_requires_confirmation", result.Reason);
        Assert.Null(_store.Load().Active);
        Assert.Null(_store.Load().Pending);
        Assert.Equal(expectedLoads, _runtime.Loads.Count);
        Assert.True(_fence.IsLiveExactModel(RecFx.PathOf(_proof.Incumbent), _proof.Incumbent.Identity.LocalSha256));
    }

    [Theory]
    [InlineData("pin", "manual_pin_scoped")]
    [InlineData("proof", "intent_rejected")]
    [InlineData("gaming", "gaming_active")]
    [InlineData("stop", "server_stopping")]
    [InlineData("cancel", "cancelled_before_load")]
    [InlineData("foreign_reference", "incumbent_not_admissible")]
    [InlineData("pending_displaced", "stale_generation")]
    public async Task A_new_refusal_after_pending_never_loads_stops_or_restores_a_runtime(string change, string expected)
    {
        using var request = new CancellationTokenSource();
        CandidateProofSide incumbent = _proof.Incumbent;
        CandidateUtilityComparisonProof other = RecFx.Proof("org/second", "second.gguf", 'c',
            "org/baseline", "baseline.gguf", 'b');
        const string pinFile = "user.gguf";
        var service = Service(point =>
        {
            if (point != "after_pending") return;
            switch (change)
            {
                case "pin":
                    CapabilityRoutingPreferenceStore.Set("standard", "balanced", new SetScopedRoutingOverrideRequest
                    {
                        Mode = "force", CandidateKey = new string('a', 64), Revision = new string('b', 40),
                        ManagedFileName = pinFile
                    }, _root);
                    break;
                case "proof": _proofs.SnapshotCurrent = false; break;
                case "gaming": _runtime.Gaming = true; break;
                case "stop": _runtime.Stop = true; break;
                case "cancel": request.Cancel(); break;
                case "foreign_reference": _runtime.Serve(other.Challenger); break;
                case "pending_displaced":
                    CandidateRecommendationPending pending = _store.Load().Pending!;
                    Assert.True(_store.TryAbortPending(1, pending.TransactionId));
                    Assert.True(_store.TryBeginPending(2, Guid.NewGuid(), other, Admission(incumbent), Checks(incumbent)));
                    break;
            }
        });

        RecommendationTransitionResult result = await Promote(service, ct: request.Token);

        Assert.Equal(RecommendationTransitionResult.Refused, result.Outcome);
        Assert.Equal(expected, result.Reason);
        Assert.Null(result.RuntimeRestored);
        Assert.Empty(_runtime.Loads);
        Assert.Equal(0, _runtime.Stops);
        CandidateRecommendationSnapshot after = _store.Load();
        Assert.Null(after.Active);
        if (change == "pending_displaced")
        {
            Assert.Equal(3, after.Generation);
            Assert.Equal(other.ProofSha256, after.Pending?.Proof.ProofSha256);
        }
        else
        {
            Assert.Equal(2, after.Generation);
            Assert.Null(after.Pending);
        }
        CandidateProofSide expectedLive = change == "foreign_reference" ? other.Challenger : incumbent;
        Assert.True(_fence.IsLiveExactModel(RecFx.PathOf(expectedLive), expectedLive.Identity.LocalSha256));
        if (change == "pin")
            Assert.Equal("manual_pin_scoped", ManualSelectionGate.GetUserPinReason("standard", "balanced", _root));
    }

    [Theory]
    [InlineData("proof", "intent_rejected")]
    [InlineData("stop", "server_stopping")]
    [InlineData("cancel", "cancelled_before_load")]
    public async Task Rollback_authority_retired_after_pending_never_dispatches_a_load(string change, string expected)
    {
        using var request = new CancellationTokenSource();
        Assert.True((await Promote(Service())).IsCommitted);
        CandidateUtilityComparisonProof next = RecFx.Proof("org/next", "next.gguf", 'c',
            "org/challenger", "challenger.gguf", 'a');
        _proofs.Proof = next;
        Assert.True((await Service().PromoteAsync(next.Challenger.Identity.CandidateKey, "next.gguf", 2,
            true, CancellationToken.None)).IsCommitted);
        string[] previousLoads = _runtime.Loads.ToArray();
        CandidateRecommendationSnapshot before = _store.Load();

        RecommendationTransitionResult refused = await Service(point =>
        {
            if (point != "after_pending") return;
            if (change == "proof") _proofs.PolicyCurrent = false;
            if (change == "stop") _runtime.Stop = true;
            if (change == "cancel") request.Cancel();
        }).RollbackAsync(before.Generation, true, request.Token);

        Assert.Equal(RecommendationTransitionResult.Refused, refused.Outcome);
        Assert.Equal(expected, refused.Reason);
        Assert.Null(refused.RuntimeRestored);
        Assert.Equal(previousLoads, _runtime.Loads.ToArray());
        Assert.Equal(0, _runtime.Stops);
        CandidateRecommendationSnapshot after = _store.Load();
        Assert.Null(after.Pending);
        Assert.Equal(before.Active!.Proof.ProofSha256, after.Active?.Proof.ProofSha256);
        Assert.Equal(before.Active.PromotedUtc, after.Active?.PromotedUtc);
        Assert.Equal(before.Previous!.Proof.ProofSha256, after.Previous?.Proof.ProofSha256);
        Assert.Equal(before.Previous.PromotedUtc, after.Previous?.PromotedUtc);
        Assert.True(_fence.IsLiveExactModel(RecFx.PathOf(next.Challenger), next.Challenger.Identity.LocalSha256));
    }

    [Fact]
    public async Task Promote_commits_Active_with_the_challenger_live_and_writes_no_pin_or_role_assignment()
    {
        string? roleBefore = LocalAiPaths.GetRoleOverride("standard");
        RecommendationTransitionResult result = await Promote(Service());
        Assert.True(result.IsCommitted, result.Reason);
        Assert.Equal(2, result.Generation);
        CandidateRecommendationSnapshot snapshot = _store.Load();
        Assert.Equal(_proof.ProofSha256, snapshot.GetActiveRecord()!.Proof.ProofSha256);
        Assert.Equal(_proof.Incumbent.Identity, snapshot.Fallback!.Identity);
        Assert.True(_fence.IsLiveExactModel(RecFx.PathOf(_proof.Challenger), _proof.Challenger.Identity.LocalSha256));
        Assert.Equal(1, _runtime.MaxWritersHeld);
        Assert.Equal(0, _runtime.WritersHeld);
        Assert.Equal(roleBefore, LocalAiPaths.GetRoleOverride("standard"));
        Assert.False(ManualSelectionGate.HasUserPin("standard", "balanced", _root) && roleBefore is null);
    }

    [Theory]
    [InlineData("consent")]
    [InlineData("gaming")]
    [InlineData("stop")]
    [InlineData("generation")]
    [InlineData("pending")]
    [InlineData("noproof")]
    [InlineData("pin")]
    public async Task Promote_refuses_without_touching_runtime_or_store(string scenario)
    {
        long generation = 0;
        bool consent = true;
        switch (scenario)
        {
            case "consent": consent = false; break;
            case "gaming": _runtime.Gaming = true; break;
            case "stop": _runtime.Stop = true; break;
            case "generation": generation = 5; break;
            case "pending":
                Assert.True(_store.TryBeginPending(0, Guid.NewGuid(), _proof, Admission(_proof.Incumbent), Checks(_proof.Incumbent)));
                generation = 1; break;
            case "noproof": _proofs.Proof = null; break;
            case "pin":
                CapabilityRoutingPreferenceStore.Set("standard", "balanced", new SetScopedRoutingOverrideRequest
                { Mode = "force", CandidateKey = new string('a', 64), Revision = new string('b', 40), ManagedFileName = "x.gguf" }, _root);
                break;
        }
        long storeGenerationBefore = _store.Load().Generation;
        RecommendationTransitionResult result = await Promote(Service(), generation, consent);
        Assert.Equal(RecommendationTransitionResult.Refused, result.Outcome);
        Assert.Empty(_runtime.Loads);
        Assert.Equal(0, _runtime.Stops);
        Assert.Equal(storeGenerationBefore, _store.Load().Generation);
        Assert.Null(_store.Load().Active);
        if (scenario == "pin") Assert.Equal("manual_pin_scoped", result.Reason);
        if (scenario == "gaming") Assert.Equal("gaming_active", result.Reason);
        if (scenario == "stop") Assert.Equal("server_stopping", result.Reason);
    }

    [Fact]
    public async Task Failed_challenger_load_aborts_Pending_and_restores_the_exact_incumbent()
    {
        _runtime.OnLoad = path => !path.EndsWith("challenger.gguf", StringComparison.OrdinalIgnoreCase);
        RecommendationTransitionResult result = await Promote(Service());
        Assert.Equal(RecommendationTransitionResult.FailedRestored, result.Outcome);
        Assert.Equal("challenger_load_failed", result.Reason);
        Assert.Null(_store.Load().Pending);
        Assert.Null(_store.Load().Active);
        Assert.True(_fence.IsLiveExactModel(RecFx.PathOf(_proof.Incumbent), _proof.Incumbent.Identity.LocalSha256));
    }

    [Fact]
    public async Task Gaming_started_during_the_transition_never_reloads_and_leaves_a_stopped_runtime()
    {
        _runtime.OnLoad = _ => { _runtime.Gaming = true; return false; };
        RecommendationTransitionResult result = await Promote(Service());
        Assert.Equal(RecommendationTransitionResult.FailedRuntimeStopped, result.Outcome);
        Assert.Single(_runtime.Loads); // the incumbent restore was NOT attempted
        Assert.False(_runtime.Running);
        Assert.Null(_store.Load().Pending);
        Assert.Null(_store.Load().Active);
    }

    [Theory]
    [InlineData(FakeHealth.Unhealthy)]
    [InlineData(FakeHealth.Hang)]
    public async Task Unhealthy_or_hung_challenger_fails_activation_phase_B_and_recovers(FakeHealth health)
    {
        // Healthy only for the incumbent restore: the challenger load flips health the moment it starts.
        _runtime.OnLoad = path => { if (path.EndsWith("challenger.gguf", StringComparison.OrdinalIgnoreCase)) _runtime.Health = health; else _runtime.Health = FakeHealth.Healthy; return true; };
        var timer = System.Diagnostics.Stopwatch.StartNew();
        RecommendationTransitionResult result = await Promote(Service(
            healthRecoveryBudgetFor: _ => TimeSpan.FromMilliseconds(300)));
        Assert.Equal("challenger_unhealthy", result.Reason);
        Assert.Equal(RecommendationTransitionResult.FailedRestored, result.Outcome);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), "the hung runtime must not block activation");
        Assert.Null(_store.Load().Active);
        Assert.True(_fence.IsLiveExactModel(RecFx.PathOf(_proof.Incumbent), _proof.Incumbent.Identity.LocalSha256));
    }

    [Fact]
    public async Task Slow_challenger_health_within_size_budget_is_accepted()
    {
        const long largeModelSizeBytes = 256L * 1024 * 1024;
        CandidateProofSide challenger = _proof.Challenger with
        {
            Identity = _proof.Challenger.Identity with { SizeBytes = largeModelSizeBytes }
        };
        CandidateUtilityComparisonProof sizedProof = _proof with { Challenger = challenger };
        _proofs.Proof = sizedProof with { ProofSha256 = CandidateUtilityProofDigest.Proof(sizedProof) };

        TimeSpan configuredBudget = TimeSpan.FromMilliseconds(50);
        TimeSpan probeDelay = TimeSpan.FromMilliseconds(150);
        long? observedSize = null;
        Assert.True(CandidateRecommendationService.RecoveryBudgetFor(largeModelSizeBytes)
            > CandidateRecommendationService.RecoveryBudgetFor(_proof.Challenger.Identity.SizeBytes));
        Assert.True(probeDelay > configuredBudget);
        Assert.True(probeDelay < CandidateRecommendationService.RecoveryBudgetFor(largeModelSizeBytes));

        var runtime = new DelayedHealthRuntime(_runtime, probeDelay);
        RecommendationTransitionResult result = await Promote(Service(health: configuredBudget, runtime: runtime,
            healthRecoveryBudgetFor: size =>
            {
                observedSize = size;
                return size == largeModelSizeBytes ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromMilliseconds(25);
            }));

        Assert.True(result.IsCommitted, result.Reason);
        Assert.Equal(largeModelSizeBytes, observedSize);
    }

    [Fact]
    public async Task A_pin_created_after_Pending_blocks_the_commit_and_is_left_intact()
    {
        _runtime.OnLoad = _ =>
        {
            CapabilityRoutingPreferenceStore.Set("standard", "balanced", new SetScopedRoutingOverrideRequest
            { Mode = "force", CandidateKey = new string('a', 64), Revision = new string('b', 40), ManagedFileName = "x.gguf" }, _root);
            return true;
        };
        RecommendationTransitionResult result = await Promote(Service());
        Assert.Equal("manual_pin_scoped", result.Reason);
        Assert.Null(_store.Load().Active);
        Assert.Null(_store.Load().Pending);
        Assert.NotNull(CapabilityRoutingPreferenceStore.Get("standard", "balanced", _root)); // the user's pin survives
        Assert.Equal(0, _runtime.Stops);
        Assert.Single(_runtime.Loads);
    }

    [Fact]
    public async Task Stale_snapshot_at_commit_refuses_activation()
    {
        _runtime.OnLoad = _ => { _proofs.SnapshotCurrent = false; return true; };
        RecommendationTransitionResult result = await Promote(Service());
        Assert.Equal("commit_rejected", result.Reason);
        Assert.Null(_store.Load().Active);
    }

    [Fact]
    public async Task Cancellation_before_commit_aborts_and_restores_but_after_commit_returns_Committed()
    {
        using var early = new CancellationTokenSource();
        _runtime.OnLoad = path => { if (path.EndsWith("challenger.gguf", StringComparison.OrdinalIgnoreCase)) early.Cancel(); return true; };
        RecommendationTransitionResult cancelled = await Promote(Service(), ct: early.Token);
        Assert.Equal("cancelled", cancelled.Reason);
        Assert.Equal(RecommendationTransitionResult.FailedRestored, cancelled.Outcome);
        Assert.Null(_store.Load().Active);

        _runtime.OnLoad = null;
        using var late = new CancellationTokenSource();
        RecommendationTransitionResult committed = await Promote(
            Service(crash: point => { if (point == "after_commit") late.Cancel(); }),
            generation: _store.Load().Generation, ct: late.Token);
        Assert.True(committed.IsCommitted, committed.Reason);
        Assert.NotNull(_store.Load().GetActiveRecord());
    }

    [Fact]
    public async Task Concurrent_promotions_commit_exactly_one()
    {
        CandidateRecommendationService service = Service();
        RecommendationTransitionResult[] results = await Task.WhenAll(
            Enumerable.Range(0, 4).Select(_ => Task.Run(() => Promote(service))));
        Assert.Single(results, item => item.IsCommitted);
        Assert.Equal(1, _runtime.MaxWritersHeld);
        Assert.NotNull(_store.Load().GetActiveRecord());
    }

    [Fact]
    public async Task Rollback_restores_the_previous_winner_and_a_failed_rollback_keeps_the_current_one()
    {
        // first -> second: two committed promotions so that Previous exists.
        CandidateUtilityComparisonProof second = RecFx.Proof("org/second", "second.gguf", 'c', "org/challenger", "challenger.gguf", 'a');
        Assert.True((await Promote(Service())).IsCommitted);
        _proofs.Proof = second;
        RecommendationTransitionResult promoted = await Service().PromoteAsync(second.Challenger.Identity.CandidateKey,
            "second.gguf", _store.Load().Generation, true, CancellationToken.None);
        Assert.True(promoted.IsCommitted, promoted.Reason);
        Assert.Equal(second.ProofSha256, _store.Load().GetActiveRecord()!.Proof.ProofSha256);

        // failed rollback: target load fails -> restores the current winner, authority unchanged
        _runtime.OnLoad = path => !path.EndsWith("challenger.gguf", StringComparison.OrdinalIgnoreCase);
        RecommendationTransitionResult failed = await Service().RollbackAsync(_store.Load().Generation, true, CancellationToken.None);
        Assert.Equal(RecommendationTransitionResult.FailedRestored, failed.Outcome);
        Assert.Equal(second.ProofSha256, _store.Load().GetActiveRecord()!.Proof.ProofSha256);
        Assert.True(_fence.IsLiveExactModel(RecFx.PathOf(second.Challenger), second.Challenger.Identity.LocalSha256));

        _runtime.OnLoad = null;
        // no consent / stale policy / Gaming all refuse before anything changes
        Assert.Equal("consent_required", (await Service().RollbackAsync(_store.Load().Generation, false, CancellationToken.None)).Reason);
        _proofs.PolicyCurrent = false;
        Assert.Equal("rollback_rejected", (await Service().RollbackAsync(_store.Load().Generation, true, CancellationToken.None)).Reason);
        _proofs.PolicyCurrent = true;
        _runtime.Gaming = true;
        Assert.Equal("gaming_active", (await Service().RollbackAsync(_store.Load().Generation, true, CancellationToken.None)).Reason);
        _runtime.Gaming = false;
        Assert.Equal(second.ProofSha256, _store.Load().GetActiveRecord()!.Proof.ProofSha256);

        RecommendationTransitionResult back = await Service().RollbackAsync(_store.Load().Generation, true, CancellationToken.None);
        Assert.True(back.IsCommitted, back.Reason);
        Assert.Equal(_proof.ProofSha256, _store.Load().GetActiveRecord()!.Proof.ProofSha256);
        Assert.Null(_store.Load().Previous);
        Assert.True(_fence.IsLiveExactModel(RecFx.PathOf(_proof.Challenger), _proof.Challenger.Identity.LocalSha256));
    }

    [Theory]
    [InlineData("file")]
    [InlineData("sha")]
    [InlineData("scope")]
    public async Task Reviewed_previous_target_cannot_be_substituted_at_the_same_generation(string mutation)
    {
        Assert.True((await Promote(Service())).IsCommitted);
        var next = RecFx.Proof("org/second", "second.gguf", 'c', "org/challenger", "challenger.gguf", 'a');
        _proofs.Proof = next;
        Assert.True((await Service().PromoteAsync(next.Challenger.Identity.CandidateKey, "second.gguf",
            _store.Load().Generation, true, CancellationToken.None)).IsCommitted);
        var before = _store.Load();
        var status = CandidateRecommendationEndpoints.BuildStatus(before, null, false);
        CandidateRecommendationRollbackTarget exact = Assert.IsType<CandidateRecommendationRollbackTarget>(status.PreviousTarget);
        Assert.True(status.CanRollback);
        Assert.Equal("challenger.gguf", exact.ManagedFileName);
        Assert.Equal(_proof.Challenger.Identity.LocalSha256, exact.PublisherPin.Sha256);
        var incompatible = mutation switch
        {
            "file" => exact with { ManagedFileName = next.Challenger.Identity.ManagedFileName },
            "sha" => exact with { PublisherPin = exact.PublisherPin with { Sha256 = new string('f', 64) } },
            _ => exact with { Revision = new string('f', 40) }
        };
        int loaded = _runtime.Loads.Count;
        var response = await Service().RollbackAsync(before.Generation, true, CancellationToken.None, incompatible);
        Assert.Equal("rollback_reviewed_previous_changed", response.Reason);
        Assert.Equal(before.Generation, _store.Load().Generation);
        Assert.Null(_store.Load().Pending);
        Assert.Equal(loaded, _runtime.Loads.Count);
    }

    [Fact]
    public async Task Rollback_without_a_previous_winner_is_refused()
    {
        Assert.True((await Promote(Service())).IsCommitted);
        Assert.Equal("no_previous_winner",
            (await Service().RollbackAsync(_store.Load().Generation, true, CancellationToken.None)).Reason);
    }

    [Fact]
    public async Task Withdraw_first_recommendation_is_durable_and_leaves_running_model_and_pin_untouched()
    {
        Assert.True((await Promote(Service())).IsCommitted);
        CandidateRecommendationSnapshot before = _store.Load();
        Assert.Null(before.Previous);
        Assert.NotNull(before.Fallback);
        var consult = new RecommendationRouteConsult(Path.Combine(_root, "state"), _ => true, () => false, _root);
        Assert.Equal("challenger.gguf", consult.Consult().Route?.ManagedFileName);
        var pin = new SetScopedRoutingOverrideRequest
        { Mode = "force", CandidateKey = new string('a', 64), Revision = new string('b', 40), ManagedFileName = "x.gguf" };
        CapabilityRoutingPreferenceStore.Set("standard", "balanced", pin, _root);
        var loads = _runtime.Loads.ToArray();
        int stops = _runtime.Stops;

        RecommendationTransitionResult result = await Service(runtime: new BlockedWriterRuntime(_runtime))
            .WithdrawAsync(before.Generation, true, CancellationToken.None);
        Assert.True(result.IsCommitted, result.Reason);
        Assert.Equal("recommendation_withdrawn", result.Reason);
        Assert.Null(result.RuntimeRestored);
        var reopened = new CandidateRecommendationStore(Path.Combine(_root, "state")).Load();
        Assert.Equal(before.Generation + 1, reopened.Generation);
        Assert.Equal(reopened.Generation, result.Generation);
        Assert.Null(reopened.GetActiveRecord());
        Assert.Null(reopened.Active);
        Assert.Null(reopened.Previous);
        Assert.Null(reopened.Fallback);
        Assert.Null(reopened.Pending);
        Assert.True(_runtime.Running);
        Assert.Equal(loads, _runtime.Loads.ToArray());
        Assert.Equal(stops, _runtime.Stops);
        Assert.Equal("manual_pin_scoped", ManualSelectionGate.GetUserPinReason("standard", "balanced", _root));
        Assert.False(CandidateRecommendationEndpoints.BuildStatus(reopened, null, false).CanWithdraw);
        // Even a pre-existing, warm consult sees the withdrawal on its next routing decision.
        Assert.Equal((null, null), consult.Consult());
        Assert.Equal(2, consult.Parses);
    }

    [Theory]
    [InlineData("unconfirmed", "consent_required")]
    [InlineData("stale", "stale_generation")]
    [InlineData("auto", "withdraw_auto_enabled")]
    [InlineData("invalid_policy", "withdraw_policy_unavailable")]
    [InlineData("policy_read_failed", "withdraw_policy_unavailable")]
    public async Task Withdraw_refuses_without_changing_the_active_record(string condition, string reason)
    {
        Assert.True((await Promote(Service())).IsCommitted);
        CandidateRecommendationSnapshot before = _store.Load();
        string statePath = Path.Combine(_root, "state", CandidateRecommendationStore.FileName);
        byte[] beforeBytes = File.ReadAllBytes(statePath);
        Func<string> policy = condition switch
        {
            "auto" => () => ModelDiscoveryPolicyValues.PromotionAutoPromoteClearlyBetter,
            "invalid_policy" => () => "invalid",
            "policy_read_failed" => () => throw new IOException("fixture"),
            _ => () => ModelDiscoveryPolicyValues.PromotionAskBeforeReplacing
        };
        var service = new CandidateRecommendationService(_store, new BlockedWriterRuntime(_runtime), _proofs, _fence,
            RecFx.Models, pinRoot: _root, promotionPolicy: policy);
        var status = CandidateRecommendationEndpoints.BuildStatus(before, null, false, withdrawPolicyBlock: service.GetWithdrawPolicyBlock());
        Assert.Equal(condition is "unconfirmed" or "stale", status.CanWithdraw);
        RecommendationTransitionResult result = await service.WithdrawAsync(
            condition == "stale" ? before.Generation - 1 : before.Generation, condition != "unconfirmed", CancellationToken.None);
        Assert.False(result.IsCommitted);
        Assert.Equal(reason, result.Reason);
        Assert.Equal(before.Generation, _store.Load().Generation);
        Assert.Equal(beforeBytes, File.ReadAllBytes(statePath));
    }

    [Fact]
    public async Task Withdraw_does_not_treat_an_unreadable_policy_path_as_explicitly_disabled_auto()
    {
        Assert.True((await Promote(Service())).IsCommitted);
        Directory.CreateDirectory(Path.Combine(_root, ModelDiscoveryPolicyStore.FileName));
        var settings = new ModelDiscoveryPolicyStore(_root);
        var service = new CandidateRecommendationService(_store, _runtime, _proofs, _fence, RecFx.Models,
            promotionPolicy: () =>
            {
                var policy = settings.Load();
                if (policy.WarningCode is not null) throw new InvalidDataException(policy.WarningCode);
                return policy.Settings.PromotionPolicy;
            });

        CandidateRecommendationSnapshot before = _store.Load();
        string statePath = Path.Combine(_root, "state", CandidateRecommendationStore.FileName);
        byte[] beforeBytes = File.ReadAllBytes(statePath);
        Assert.Equal("policy_file_corrupt", settings.Load().WarningCode);
        Assert.Equal("withdraw_policy_unavailable", service.GetWithdrawPolicyBlock());
        var result = await service.WithdrawAsync(before.Generation, true, CancellationToken.None);
        Assert.Equal("withdraw_policy_unavailable", result.Reason);
        Assert.Equal(before.Generation, _store.Load().Generation);
        Assert.Equal(beforeBytes, File.ReadAllBytes(statePath));
    }

    [Fact]
    public async Task Withdraw_refuses_to_mutate_pending_even_at_the_current_generation()
    {
        SeedPendingWithChallengerLive();
        CandidateRecommendationSnapshot before = _store.Load();
        string statePath = Path.Combine(_root, "state", CandidateRecommendationStore.FileName);
        byte[] beforeBytes = File.ReadAllBytes(statePath);
        var result = await Service().WithdrawAsync(before.Generation, true, CancellationToken.None);
        Assert.Equal("pending_unreconciled", result.Reason);
        Assert.Equal(before.Generation, _store.Load().Generation);
        Assert.Equal(beforeBytes, File.ReadAllBytes(statePath));
        Assert.False(CandidateRecommendationEndpoints.BuildStatus(before, null, false).CanWithdraw);
    }

    // ---- restart reconciliation ----

    private void SeedPendingWithChallengerLive()
    {
        Assert.True(_store.TryBeginPending(0, Guid.NewGuid(), _proof, Admission(_proof.Incumbent), Checks(_proof.Incumbent)));
        _runtime.Serve(_proof.Challenger); // the half-activated challenger outlived Core
    }

    [Fact]
    public async Task Reconcile_never_infers_success_from_a_live_challenger_and_restores_the_incumbent()
    {
        SeedPendingWithChallengerLive();
        RecommendationTransitionResult result = await Service().ReconcileAsync(CancellationToken.None);
        Assert.Equal(RecommendationTransitionResult.FailedRestored, result.Outcome);
        Assert.Null(_store.Load().Pending);
        Assert.Null(_store.Load().Active);
        Assert.True(_fence.IsLiveExactModel(RecFx.PathOf(_proof.Incumbent), _proof.Incumbent.Identity.LocalSha256));
    }

    [Fact]
    public async Task Reconcile_returns_retry_later_and_preserves_pending_when_store_io_fails_then_resolves_when_healthy()
    {
        SeedPendingWithChallengerLive();
        CandidateRecommendationSnapshot before = _store.Load();
        var flakyStore = new IOExceptionRecommendationStore(_store, failingAbortAttempts: 1);

        RecommendationTransitionResult retry = await Service(store: flakyStore).ReconcileAsync(CancellationToken.None);

        Assert.Equal(RecommendationTransitionResult.RetryLater, retry.Outcome);
        Assert.True(retry.IsRetryLater);
        CandidateRecommendationSnapshot afterTransient = _store.Load();
        Assert.Equal(before.Generation, afterTransient.Generation);
        Assert.Equal(before.Pending?.TransactionId, afterTransient.Pending?.TransactionId);
        Assert.Equal(1, flakyStore.AbortAttempts);

        RecommendationTransitionResult resolved = await Service(store: flakyStore).ReconcileAsync(CancellationToken.None);

        Assert.Equal(RecommendationTransitionResult.FailedRestored, resolved.Outcome);
        Assert.Null(_store.Load().Pending);
        Assert.True(_fence.IsLiveExactModel(RecFx.PathOf(_proof.Incumbent), _proof.Incumbent.Identity.LocalSha256));
    }

    [Fact]
    public async Task Reconcile_preserves_pending_when_clearing_stale_active_authority_hits_store_io()
    {
        Assert.True((await Promote(Service())).IsCommitted);
        CandidateUtilityComparisonProof next =
            RecFx.Proof("org/next", "next.gguf", 'c', "org/challenger", "challenger.gguf", 'a');
        CandidateRecommendationSnapshot beforePending = _store.Load();
        Assert.True(_store.TryBeginPending(beforePending.Generation, Guid.NewGuid(), next,
            Admission(_proof.Challenger), Checks(_proof.Challenger)));
        _proofs.StaleFiles.Add("challenger.gguf");
        CandidateRecommendationSnapshot beforeReconcile = _store.Load();
        var flakyStore = new IOExceptionRecommendationStore(_store, failingClearAttempts: 1);

        RecommendationTransitionResult retry = await Service(store: flakyStore).ReconcileAsync(CancellationToken.None);

        Assert.True(retry.IsRetryLater);
        CandidateRecommendationSnapshot afterTransient = _store.Load();
        Assert.Equal(beforeReconcile.Generation, afterTransient.Generation);
        Assert.Equal(beforeReconcile.Pending?.TransactionId, afterTransient.Pending?.TransactionId);
        Assert.Equal(beforeReconcile.Active?.Proof.ProofSha256, afterTransient.Active?.Proof.ProofSha256);
        Assert.Equal(1, flakyStore.ClearAttempts);
    }

    [Fact]
    public async Task Hosted_reconcile_retries_transient_store_io_five_times_then_logs_and_stops_with_pending()
    {
        SeedPendingWithChallengerLive();
        CandidateRecommendationSnapshot before = _store.Load();
        var flakyStore = new IOExceptionRecommendationStore(_store, failingAbortAttempts: 5);
        var hosted = new RecommendationReconcileHostedService(Service(store: flakyStore));
        using var log = new StringWriter();
        using var listener = new TextWriterTraceListener(log);
        Trace.Listeners.Add(listener);
        try
        {
            await hosted.StartAsync(CancellationToken.None);
            Task completion = Assert.IsAssignableFrom<Task>(hosted.Completion);
            await completion.WaitAsync(TimeSpan.FromSeconds(5));
            await hosted.StopAsync(CancellationToken.None);
            Trace.Flush();

            Assert.Equal(5, flakyStore.AbortAttempts);
            Assert.Contains("retry limit reached after 5 attempts", log.ToString());
            CandidateRecommendationSnapshot afterRetries = _store.Load();
            Assert.Equal(before.Generation, afterRetries.Generation);
            Assert.Equal(before.Pending?.TransactionId, afterRetries.Pending?.TransactionId);
        }
        finally
        {
            Trace.Listeners.Remove(listener);
        }
    }

    [Theory]
    [InlineData(1, 100)]
    [InlineData(2, 200)]
    [InlineData(3, 400)]
    [InlineData(4, 800)]
    [InlineData(5, 800)]
    public void Hosted_reconcile_retry_backoff_is_exponential_and_capped(int attempt, int expectedMilliseconds) =>
        Assert.Equal(TimeSpan.FromMilliseconds(expectedMilliseconds),
            RecommendationReconcileHostedService.RetryDelayForAttempt(attempt));

    [Fact]
    public async Task Reconcile_keeps_pending_and_retries_while_the_active_winner_currency_is_unknown()
    {
        Assert.True((await Promote(Service())).IsCommitted);
        CandidateUtilityComparisonProof next =
            RecFx.Proof("org/next", "next.gguf", 'c', "org/challenger", "challenger.gguf", 'a');
        CandidateRecommendationSnapshot beforePending = _store.Load();
        Assert.True(_store.TryBeginPending(beforePending.Generation, Guid.NewGuid(), next,
            Admission(_proof.Challenger), Checks(_proof.Challenger)));
        CandidateRecommendationSnapshot before = _store.Load();
        _proofs.Transient = true;

        RecommendationTransitionResult retry = await Service().ReconcileAsync(CancellationToken.None);

        Assert.True(retry.IsRetryLater);
        Assert.Equal("active_winner_unverified_pending_kept", retry.Reason);
        CandidateRecommendationSnapshot after = _store.Load();
        Assert.Equal(before.Generation, after.Generation);
        Assert.Equal(before.Pending?.TransactionId, after.Pending?.TransactionId);
        Assert.Equal(before.Active?.Proof.ProofSha256, after.Active?.Proof.ProofSha256);
    }

    [Fact]
    public async Task Reconcile_retries_when_clearing_stale_authority_loses_the_generation_race()
    {
        Assert.True((await Promote(Service())).IsCommitted);
        CandidateUtilityComparisonProof next =
            RecFx.Proof("org/next", "next.gguf", 'c', "org/challenger", "challenger.gguf", 'a');
        CandidateRecommendationSnapshot beforePending = _store.Load();
        Assert.True(_store.TryBeginPending(beforePending.Generation, Guid.NewGuid(), next,
            Admission(_proof.Challenger), Checks(_proof.Challenger)));
        _proofs.StaleFiles.Add("challenger.gguf");
        CandidateRecommendationSnapshot before = _store.Load();
        var refusing = new IOExceptionRecommendationStore(_store, refuseClear: true);

        RecommendationTransitionResult retry = await Service(store: refusing).ReconcileAsync(CancellationToken.None);

        Assert.True(retry.IsRetryLater);
        Assert.Equal("store_changed_during_reconcile", retry.Reason);
        CandidateRecommendationSnapshot after = _store.Load();
        Assert.Equal(before.Generation, after.Generation);
        Assert.Equal(before.Pending?.TransactionId, after.Pending?.TransactionId);
        Assert.Equal(before.Active?.Proof.ProofSha256, after.Active?.Proof.ProofSha256);
    }

    [Fact]
    public async Task Reconcile_during_Gaming_or_stop_stops_the_unverified_runtime_and_never_reloads()
    {
        SeedPendingWithChallengerLive();
        _runtime.Gaming = true;
        RecommendationTransitionResult result = await Service().ReconcileAsync(CancellationToken.None);
        Assert.Equal(RecommendationTransitionResult.FailedRuntimeStopped, result.Outcome);
        Assert.Empty(_runtime.Loads);
        Assert.False(_runtime.Running);
        Assert.Null(_store.Load().Pending);
    }

    [Fact]
    public async Task Reconcile_with_no_runtime_running_does_not_start_one()
    {
        SeedPendingWithChallengerLive();
        _runtime.StopText();
        RecommendationTransitionResult result = await Service().ReconcileAsync(CancellationToken.None);
        Assert.Equal("pending_aborted", result.Reason);
        Assert.Empty(_runtime.Loads);
        Assert.Null(_store.Load().Pending);
    }

    [Fact]
    public async Task Reconcile_clears_authority_of_an_Active_winner_whose_bytes_changed()
    {
        Assert.True((await Promote(Service())).IsCommitted);
        _proofs.StaleFiles.Add("challenger.gguf");
        RecommendationTransitionResult result = await Service().ReconcileAsync(CancellationToken.None);
        Assert.Equal("active_winner_stale_authority_cleared", result.Reason);
        Assert.Null(_store.Load().Active);
        Assert.Null(_store.Load().Previous);
    }

    [Fact]
    public async Task Reconcile_keeps_authority_when_currency_is_unknown_because_of_a_transient_failure()
    {
        Assert.True((await Promote(Service())).IsCommitted);
        _proofs.Transient = true;
        RecommendationTransitionResult result = await Service().ReconcileAsync(CancellationToken.None);
        Assert.Equal("active_winner_unverified_kept", result.Reason);
        Assert.False(result.IsCommitted);
        Assert.NotEqual(RecommendationTransitionResult.Committed, result.Outcome);
        Assert.NotNull(_store.Load().GetActiveRecord());
        Assert.NotNull(_store.Load().Previous is null ? _store.Load().Fallback : _store.Load().Previous);
    }

    [Fact]
    public async Task Reconcile_refuses_when_writer_is_unavailable_and_preserves_pending()
    {
        SeedPendingWithChallengerLive();
        var blocked = new BlockedWriterRuntime(_runtime);
        var service = new CandidateRecommendationService(_store, blocked, _proofs, _fence, RecFx.Models, null,
            TimeSpan.FromMilliseconds(300), _root, TimeSpan.FromMilliseconds(100));
        RecommendationTransitionResult result = await service.ReconcileAsync(CancellationToken.None);
        Assert.Equal(RecommendationTransitionResult.Refused, result.Outcome);
        Assert.Equal("reconcile_writer_busy", result.Reason);
        Assert.True(_runtime.Running);
        Assert.Empty(_runtime.Loads);
        Assert.Equal(0, _runtime.Stops);
        Assert.NotNull(_store.Load().Pending);
    }

    [Theory]
    [InlineData(0L, 60)]
    [InlineData(2_000_000_000L, 60 + 95)]
    [InlineData(long.MaxValue, 900)]
    public void Recovery_budget_scales_with_model_size_and_is_bounded(long size, int expectedSeconds) =>
        Assert.Equal(expectedSeconds, (int)CandidateRecommendationService.RecoveryBudgetFor(size).TotalSeconds);

    [Fact]
    public void Challenger_health_budget_uses_the_larger_configured_or_size_budget()
    {
        long smallSize = _proof.Challenger.Identity.SizeBytes;
        const long largeSize = 2_000_000_000L;
        TimeSpan configured = CandidateRecommendationService.HealthBudget;
        TimeSpan smallBudget = CandidateRecommendationService.ChallengerHealthBudgetFor(smallSize, configured);
        TimeSpan largeBudget = CandidateRecommendationService.ChallengerHealthBudgetFor(largeSize, configured);

        Assert.Equal(CandidateRecommendationService.RecoveryBudgetFor(smallSize), smallBudget);
        Assert.Equal(CandidateRecommendationService.RecoveryBudgetFor(largeSize), largeBudget);
        Assert.True(largeBudget > smallBudget);

        TimeSpan injectedBudget = TimeSpan.FromSeconds(200);
        Assert.Equal(injectedBudget,
            CandidateRecommendationService.ChallengerHealthBudgetFor(largeSize, injectedBudget));
    }

    private sealed class BlockedWriterRuntime(FakeRecRuntime inner) : IRecommendationRuntime
    {
        public bool GamingActive => inner.GamingActive;
        public bool StopRequested => inner.StopRequested;
        public bool TextRuntimeRunning => inner.TextRuntimeRunning;
        public Task<IAsyncDisposable> AcquireWriterAsync(CancellationToken cancellationToken) =>
            throw new OperationCanceledException("writer wait timed out");
        public Task<RuntimeLoadResult> LoadExactAsync(IAsyncDisposable writer, string role, string candidateKey, string path,
            string sha256, CancellationToken cancellationToken) => inner.LoadExactAsync(writer, role, candidateKey, path, sha256, cancellationToken);
        public Task<bool> IsHealthyAsync(CancellationToken cancellationToken) => inner.IsHealthyAsync(cancellationToken);
        public bool StopText() => inner.StopText();
    }

    private sealed class IOExceptionRecommendationStore(ICandidateRecommendationStore inner,
        int failingAbortAttempts = 0, int failingClearAttempts = 0, bool refuseClear = false)
        : ICandidateRecommendationStore
    {
        private int _abortAttempts;
        private int _clearAttempts;
        internal int AbortAttempts => Volatile.Read(ref _abortAttempts);
        internal int ClearAttempts => Volatile.Read(ref _clearAttempts);

        public CandidateRecommendationSnapshot Load() => inner.Load();
        public bool TryBeginPending(long expectedGeneration, Guid transactionId, CandidateUtilityComparisonProof proof,
            CandidateLaunchAdmission admission, RecommendationTransitionChecks checks) =>
            inner.TryBeginPending(expectedGeneration, transactionId, proof, admission, checks);
        public bool TryCommitPending(long expectedGeneration, Guid transactionId, CandidateLaunchAdmission admission,
            RecommendationTransitionChecks checks) => inner.TryCommitPending(expectedGeneration, transactionId, admission, checks);
        public bool TryBeginRollback(long expectedGeneration, Guid transactionId, CandidateLaunchAdmission liveAdmission,
            RecommendationTransitionChecks checks) => inner.TryBeginRollback(expectedGeneration, transactionId, liveAdmission, checks);
        public RecommendationTransitionResult WithdrawActive(long expectedGeneration, Func<string?> readPolicyBlock,
            CancellationToken cancellationToken) => inner.WithdrawActive(expectedGeneration, readPolicyBlock, cancellationToken);

        public bool TryClearAuthority(long expectedGeneration)
        {
            int attempt = Interlocked.Increment(ref _clearAttempts);
            if (attempt <= failingClearAttempts) throw new IOException("Transient recommendation store I/O.");
            if (refuseClear) return false; // another writer won the generation CAS
            return inner.TryClearAuthority(expectedGeneration);
        }
        public bool TryAbortPending(long expectedGeneration, Guid transactionId)
        {
            int attempt = Interlocked.Increment(ref _abortAttempts);
            if (attempt <= failingAbortAttempts) throw new IOException("Transient recommendation store I/O.");
            return inner.TryAbortPending(expectedGeneration, transactionId);
        }
    }

    private sealed class DelayedHealthRuntime(FakeRecRuntime inner, TimeSpan delay) : IRecommendationRuntime
    {
        public bool GamingActive => inner.GamingActive;
        public bool StopRequested => inner.StopRequested;
        public bool TextRuntimeRunning => inner.TextRuntimeRunning;
        public Task<IAsyncDisposable> AcquireWriterAsync(CancellationToken cancellationToken) => inner.AcquireWriterAsync(cancellationToken);
        public Task<RuntimeLoadResult> LoadExactAsync(IAsyncDisposable writer, string role, string candidateKey, string path,
            string sha256, CancellationToken cancellationToken) => inner.LoadExactAsync(writer, role, candidateKey, path, sha256, cancellationToken);
        public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken)
        {
            if (inner.Loaded?.Path.EndsWith("challenger.gguf", StringComparison.OrdinalIgnoreCase) == true)
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            return await inner.IsHealthyAsync(cancellationToken).ConfigureAwait(false);
        }
        public bool StopText() => inner.StopText();
    }

    // ---- helpers ----

    private CandidateLaunchAdmission Admission(CandidateProofSide side) => new(RecFx.ActualConfig, "text-cuda",
        RecFx.Host.HardwareFingerprint, RecFx.Host.RuntimeFingerprint, RecFx.Host.BinaryFingerprint,
        RecFx.PathOf(side), DateTime.UtcNow);

    private RecommendationTransitionChecks Checks(CandidateProofSide liveSide) => new(
        () => new TextLaunchDescriptor(1, "text-cuda", System.Collections.Immutable.ImmutableArray<string>.Empty,
            System.Collections.Immutable.ImmutableArray<string>.Empty, RecFx.ActualConfig, RecFx.PathOf(liveSide)),
        (_, _) => true, _ => true, () => true);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }
}
