using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CandidateIdentityRevalidationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-identity-revalidation", Guid.NewGuid().ToString("N"));
    private readonly string _state;
    private readonly string _models;
    private readonly IDisposable _localRootScope;
    private readonly IDisposable _stateScope;

    public CandidateIdentityRevalidationTests()
    {
        Directory.CreateDirectory(_root);
        _state = Path.Combine(_root, "state");
        _models = Path.Combine(_root, "models");
        _localRootScope = LocalAiPaths.UseRootForTests(Path.Combine(_root, "localai"));
        _stateScope = LocalAiPaths.UseStateDirForTests(Path.Combine(_root, "state-root"));
    }

    [Theory]
    [InlineData("candidateKey", "CandidateKey", "ignored")]
    [InlineData("state", "STATE", "ignored")]
    [InlineData("managedFileName", "ManagedFileName", "ignored.gguf")]
    public void Passive_request_rejects_case_aliases_even_when_the_canonical_last_value_matches(
        string canonical, string alias, string firstValue)
    {
        CandidateUtilityComparisonProof proof = Proof();
        var previous = CandidateRecommendationEvaluationIdentity.From(proof.QualityEnvironment);
        var current = previous with { HardwareFingerprint = Fingerprint(EvaluationHardwareFingerprint.CurrentPrefix, 'e') };
        var store = new CandidateIdentityRevalidationRequestStore(_state);
        CandidateIdentityRevalidationRequest request = CandidateIdentityRevalidationRequestStore.Create(
            proof.Challenger.Identity, previous, current);
        Assert.True(store.TryCreate(request));
        Assert.Equal(request, store.Load(request.RequestId));

        string path = store.PathFor(request.RequestId);
        File.WriteAllText(path, File.ReadAllText(path).Replace(
            $"\"{canonical}\":", $"\"{alias}\":\"{firstValue}\",\"{canonical}\":", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => store.Load(request.RequestId));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Identity_change_bypasses_active_and_creates_one_passive_request(bool hardwareChanged)
    {
        CandidateUtilityComparisonProof proof = Proof();
        SeedActive(proof);
        string activePath = Path.Combine(_state, CandidateRecommendationStore.FileName);
        byte[] activeBefore = File.ReadAllBytes(activePath);
        CandidateRecommendationEvaluationIdentity previous = CandidateRecommendationEvaluationIdentity.From(proof.QualityEnvironment);
        CandidateRecommendationEvaluationIdentity current = hardwareChanged
            ? previous with { HardwareFingerprint = Fingerprint(EvaluationHardwareFingerprint.CurrentPrefix, 'c') }
            : previous with { RuntimeFingerprint = Fingerprint(RuntimeDependencyFingerprint.Prefix, 'd') };
        var consult = Consult(() => current);

        (RecommendedRoute? route, string? reason) = await consult.ConsultAsync();

        Assert.Null(route);
        Assert.Equal("active_identity_changed", reason);
        Assert.Equal(activeBefore, File.ReadAllBytes(activePath));
        string[] requestPaths = Directory.GetFiles(Path.Combine(_state, CandidateIdentityRevalidationRequestStore.DirectoryName), "*.json");
        string requestPath = Assert.Single(requestPaths);
        byte[] requestBefore = File.ReadAllBytes(requestPath);
        string requestId = Path.GetFileNameWithoutExtension(requestPath)[CandidateIdentityRevalidationRequestStore.RequestFilePrefix.Length..];
        CandidateIdentityRevalidationRequest request = Assert.IsType<CandidateIdentityRevalidationRequest>(
            new CandidateIdentityRevalidationRequestStore(_state).Load(requestId));
        Assert.Equal("AwaitingPolicy", request.State);
        Assert.Equal("active_identity_changed", request.Reason);
        Assert.Null(request.EvaluationJobId);

        (route, reason) = await consult.ConsultAsync();

        Assert.Null(route);
        Assert.Equal("active_identity_changed", reason);
        Assert.Equal(1, Directory.GetFiles(Path.Combine(_state, CandidateIdentityRevalidationRequestStore.DirectoryName), "*.json").Length);
        Assert.Equal(requestBefore, File.ReadAllBytes(requestPath));
        Assert.Equal(activeBefore, File.ReadAllBytes(activePath));
    }

    [Fact]
    public async Task Active_winner_is_automatically_used_again_when_identity_matches()
    {
        CandidateUtilityComparisonProof proof = Proof();
        SeedActive(proof);
        CandidateRecommendationEvaluationIdentity previous = CandidateRecommendationEvaluationIdentity.From(proof.QualityEnvironment);
        CandidateRecommendationEvaluationIdentity current = previous with
        { HardwareFingerprint = Fingerprint(EvaluationHardwareFingerprint.CurrentPrefix, 'e') };
        var consult = Consult(() => current);

        (RecommendedRoute? staleRoute, string? staleReason) = await consult.ConsultAsync();
        Assert.Null(staleRoute);
        Assert.Equal("active_identity_changed", staleReason);

        current = previous;
        (RecommendedRoute? restoredRoute, string? restoredReason) = await consult.ConsultAsync();

        Assert.Null(restoredReason);
        Assert.Equal(proof.Challenger.Identity.CandidateKey, restoredRoute!.CandidateKey);
        Assert.Equal(proof.Challenger.Identity.Revision, restoredRoute.Revision);
        Assert.Equal(proof.Challenger.Identity.ManagedFileName, restoredRoute.ManagedFileName);
    }

    [Theory]
    [InlineData("gaming", "gaming_active", false)]
    [InlineData("gaming", "gaming_active", true)]
    [InlineData("manual", "manual_pin_scoped", false)]
    [InlineData("manual", "manual_pin_scoped", true)]
    [InlineData("policy", "recommendation_policy_changed", false)]
    [InlineData("policy", "recommendation_policy_changed", true)]
    [InlineData("withdrawn", "recommendation_changed_during_identity_check", false)]
    [InlineData("withdrawn", "recommendation_changed_during_identity_check", true)]
    [InlineData("repromoted", "recommendation_changed_during_identity_check", false)]
    [InlineData("repromoted", "recommendation_changed_during_identity_check", true)]
    public async Task Held_identity_probe_cannot_return_retired_recommendation_or_write_passive_offer(
        string change, string expected, bool identityChanged)
    {
        CandidateUtilityComparisonProof proof = Proof();
        var store = new CandidateRecommendationStore(_state);
        bool gaming = false, policy = true;
        SeedActive(proof);
        string path = Path.Combine(_state, CandidateRecommendationStore.FileName);
        // Keep the synthetic documents the same length even if the serializer
        // emits different numbers of fractional digits for their timestamps.
        const int matchedLength = 16_384;
        if (change == "repromoted") PadDocument(path, matchedLength);
        DateTime stamp = File.GetLastWriteTimeUtc(path);
        var held = new TaskCompletionSource<CandidateRecommendationEvaluationIdentity?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var consult = new RecommendationRouteConsult(_state, _ => policy, () => gaming, _root,
            (_, _) => held.Task);

        Task<(RecommendedRoute? Route, string? SkipReason)> pending = consult.ConsultAsync();
        Assert.False(pending.IsCompleted);

        switch (change)
        {
            case "gaming": gaming = true; break;
            case "policy": policy = false; break;
            case "manual":
                CapabilityRoutingPreferenceStore.Set("standard", "balanced", new SetScopedRoutingOverrideRequest
                {
                    Mode = "prefer", CandidateKey = new string('a', 64), Revision = new string('b', 40),
                    ManagedFileName = "owner.gguf"
                }, _root);
                break;
            default:
                Assert.True(store.WithdrawActive(store.Load().Generation, () => null, CancellationToken.None).IsCommitted);
                if (change == "repromoted")
                {
                    SeedActive(proof, store.Load().Generation);
                    PadDocument(path, matchedLength);
                    File.SetLastWriteTimeUtc(path, stamp);
                    Assert.Equal(matchedLength, new FileInfo(path).Length);
                    Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
                }
                break;
        }

        var identity = CandidateRecommendationEvaluationIdentity.From(proof.QualityEnvironment);
        held.SetResult(identityChanged
            ? identity with { HardwareFingerprint = Fingerprint(EvaluationHardwareFingerprint.CurrentPrefix, 'e') }
            : identity);

        (RecommendedRoute? route, string? reason) = await pending;
        Assert.Null(route);
        Assert.Equal(expected, reason);
        Assert.False(Directory.Exists(Path.Combine(_state, CandidateIdentityRevalidationRequestStore.DirectoryName)));

        static void PadDocument(string path, int length)
        {
            long currentLength = new FileInfo(path).Length;
            Assert.True(currentLength <= length);
            File.AppendAllText(path, new string(' ', length - (int)currentLength));
        }
    }

    [Fact]
    public async Task Caller_cancellation_after_a_noncooperative_identity_probe_cannot_publish_route()
    {
        CandidateUtilityComparisonProof proof = Proof();
        SeedActive(proof);
        var held = new TaskCompletionSource<CandidateRecommendationEvaluationIdentity?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var consult = new RecommendationRouteConsult(_state, _ => true, () => false, _root, (_, _) => held.Task);
        using var cts = new CancellationTokenSource();
        Task<(RecommendedRoute? Route, string? SkipReason)> pending = consult.ConsultAsync(cts.Token);
        Assert.False(pending.IsCompleted);
        cts.Cancel();
        held.SetResult(CandidateRecommendationEvaluationIdentity.From(proof.QualityEnvironment));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.False(Directory.Exists(Path.Combine(_state, CandidateIdentityRevalidationRequestStore.DirectoryName)));
    }

    [Theory]
    [InlineData("same", true)]
    [InlineData("key", false)]
    [InlineData("revision", false)]
    [InlineData("file", false)]
    [InlineData("digest", false)]
    [InlineData("size", false)]
    public async Task Active_recommendation_carries_and_matches_the_exact_proof_bytes(string changed, bool expected)
    {
        CandidateUtilityComparisonProof proof = Proof();
        SeedActive(proof);
        var (route, reason) = await Consult(() =>
            CandidateRecommendationEvaluationIdentity.From(proof.QualityEnvironment)).ConsultAsync();
        Assert.Null(reason);
        Assert.NotNull(route);
        CandidateProofIdentity winner = proof.Challenger.Identity;
        Assert.Equal(2, route!.Generation);
        Assert.Equal(proof.ProofSha256, route.ProofSha256);
        Assert.Equal(winner.SizeBytes, route.SizeBytes);

        var captured = new CandidateEvidenceIdentity
        {
            CandidateKey = winner.CandidateKey, Revision = winner.Revision, ManagedFileName = winner.ManagedFileName,
            LocalSha256 = winner.LocalSha256, SizeBytes = winner.SizeBytes
        };
        switch (changed)
        {
            case "key": captured.CandidateKey = new string('f', 64); break;
            case "revision": captured.Revision = new string('f', 40); break;
            case "file": captured.ManagedFileName = "other.gguf"; break;
            case "digest": captured.LocalSha256 = new string('f', 64); break;
            case "size": captured.SizeBytes++; break;
        }
        Assert.Equal(expected, route.MatchesCandidate(captured));
    }

    [Fact]
    public async Task Same_model_identity_does_not_make_two_distinct_active_comparisons_interchangeable()
    {
        var proof = Proof();
        SeedActive(proof);
        RecommendationRouteConsult consult = Consult(() =>
            CandidateRecommendationEvaluationIdentity.From(proof.QualityEnvironment));
        RecommendedRoute route = (await consult.ConsultAsync()).Route!;
        Assert.NotNull(route);
        Assert.Equal(route, (await consult.ConsultAsync()).Route);
        Assert.NotEqual(route, route with { Generation = route.Generation + 1 });
        Assert.NotEqual(route, route with { ProofSha256 = new string('f', 64) });
    }

    [Fact]
    public async Task Router_uses_ordinary_ranker_and_does_not_load_stale_active_winner()
    {
        CandidateUtilityComparisonProof proof = Proof();
        SeedActive(proof);
        CandidateRecommendationEvaluationIdentity previous = CandidateRecommendationEvaluationIdentity.From(proof.QualityEnvironment);
        CandidateRecommendationEvaluationIdentity current = previous with
        { RuntimeFingerprint = Fingerprint(RuntimeDependencyFingerprint.Prefix, 'f') };
        var process = new LocalAiProcessManager();
        using IDisposable vram = process.OverrideVramMibForTests(0);
        using IDisposable models = ModelDownloadService.UseModelsDirectoryForTests(_models);
        var router = new SmartRouterService(
            new RuntimeManagerService(process),
            new ModelBenchmarkService(new ModelBenchmarkStore(_state), new NeverRunBenchmark()),
            new PaRuX.Server.CapabilityProfiler.CapabilityProfilerStore(_state),
            new CandidateEvidenceService(new ModelDiscoveryCatalogStore(_state), new CandidateEvidenceStore(_state), _models),
            Consult(() => current));

        RouteDecisionDto decision = await router.ResolveAsync(new RouteRequest
        {
            Mode = RouteMode.Auto,
            AutoProfile = AutoIntelligenceProfile.Balanced,
            PromptText = "test identity revalidation"
        }, CancellationToken.None);

        Assert.False(decision.Success);
        Assert.Equal(0, decision.CandidatesConsidered);
        Assert.Null(decision.ModelPath);
        Assert.StartsWith("No candidate pool exists", decision.SelectionReason);
        Assert.Contains("recommendation not used: active_identity_changed", decision.SelectionReason);
        Assert.Null(process.GetTextProcessId());
    }

    private RecommendationRouteConsult Consult(Func<CandidateRecommendationEvaluationIdentity> current) =>
        new(_state, _ => true, () => false, _root,
            (_, _) => Task.FromResult<CandidateRecommendationEvaluationIdentity?>(current()));

    private void SeedActive(CandidateUtilityComparisonProof proof, long generation = 0)
    {
        var store = new CandidateRecommendationStore(_state);
        CandidateLaunchAdmission Admission(CandidateProofSide side) => new(RecFx.ActualConfig, "text-cuda",
            proof.QualityEnvironment.HardwareFingerprint, proof.QualityEnvironment.RuntimeFingerprint,
            proof.QualityEnvironment.BinaryFingerprint, RecFx.PathOf(side), DateTime.UtcNow);
        RecommendationTransitionChecks Checks(CandidateProofSide side) => new(
            () => new TextLaunchDescriptor(1, "text-cuda", System.Collections.Immutable.ImmutableArray<string>.Empty,
                System.Collections.Immutable.ImmutableArray<string>.Empty, RecFx.ActualConfig, RecFx.PathOf(side)),
            (_, _) => true, _ => true, () => true);
        Guid transaction = Guid.NewGuid();
        Assert.True(store.TryBeginPending(generation, transaction, proof, Admission(proof.Incumbent), Checks(proof.Incumbent)));
        Assert.True(store.TryCommitPending(generation + 1, transaction, Admission(proof.Challenger), Checks(proof.Challenger)));
    }

    private static CandidateUtilityComparisonProof Proof()
    {
        CandidateUtilityComparisonProof proof = RecFx.Proof(
            "org/challenger", "challenger.gguf", 'a', "org/baseline", "baseline.gguf", 'b');
        string hardware = Fingerprint(EvaluationHardwareFingerprint.CurrentPrefix, 'a');
        string runtime = Fingerprint(RuntimeDependencyFingerprint.Prefix, 'b');
        CandidateProofEnvironment quality = proof.QualityEnvironment with
        { HardwareFingerprint = hardware, BinaryFingerprint = runtime };
        CandidateProofEnvironment performance = proof.PerformanceEnvironment with
        { HardwareFingerprint = hardware, BinaryFingerprint = runtime };
        proof = proof with
        { QualityEnvironment = quality, PerformanceEnvironment = performance, ProofSha256 = string.Empty };
        return proof with { ProofSha256 = CandidateUtilityProofDigest.Proof(proof) };
    }

    private static string Fingerprint(string prefix, char value) => prefix + new string(value, 64);

    private sealed class NeverRunBenchmark : IModelBenchmarkRunner
    {
        public Task<ModelBenchmarkMeasurement> RunAsync(string modelPath, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The empty ordinary candidate pool must not run a benchmark.");
    }

    public void Dispose()
    {
        _stateScope.Dispose();
        _localRootScope.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
