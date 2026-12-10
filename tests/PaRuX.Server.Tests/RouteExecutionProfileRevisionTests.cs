using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RouteExecutionProfileRevisionTests
{
    [Fact]
    public void Successful_profile_change_retires_both_ranked_and_shared_warm_route_keys()
    {
        var store = new ExecutionProfileStore(_ => { });
        var independent = new ExecutionProfileStore(_ => { });
        var prior = Key(store);
        var memo = new RouteDecisionMemo();
        Remember(memo, prior);
        Remember(memo, prior.WithoutPromptFeatures());
        Assert.True(memo.TryGet(Key(store), 1, out _));

        store.SetQuality(ExecutionQualityProfile.Fast);

        Assert.NotEqual(prior, Key(store));
        Assert.False(memo.TryGet(Key(store), 1, out _));
        Assert.False(memo.TryGet(Key(store).WithoutPromptFeatures(), 1, out _));
        Assert.Equal(prior, Key(independent));
        store.SetQuality(ExecutionQualityProfile.Balanced);
        Assert.NotEqual(prior, Key(store)); // Restoring a value does not revive earlier in-flight advice.
    }

    [Fact]
    public void Noop_and_failed_profile_write_leave_current_budget_and_revision_intact()
    {
        bool refuse = false;
        var store = new ExecutionProfileStore(_ => { if (refuse) throw new IOException("Synthetic store failure."); });
        var prior = Key(store);
        store.SetQuality(ExecutionQualityProfile.Balanced);
        Assert.Equal(prior, Key(store));
        refuse = true;
        Assert.Throws<IOException>(() => store.SetQuality(ExecutionQualityProfile.Fast));
        Assert.Equal(ExecutionQualityProfile.Balanced, store.Get().ActiveQualityProfile);
        Assert.Equal(prior, Key(store));
    }

    [Fact]
    public void Effective_model_ram_override_and_removal_retire_ranking_not_other_tuning()
    {
        var store = new ExecutionProfileStore(_ => { });
        const string model = "example.gguf";
        var profile = ExecutionProfileStore.BuildDefault(model, ExecutionQualityProfile.Balanced);
        profile.EvidenceSource = "Synthetic evidence";
        var prior = Key(store);
        store.SetModelOverride(profile);
        Assert.Equal(prior, Key(store));

        profile.Budget.MaxSystemRamPercent = 65;
        store.SetModelOverride(profile);
        var restricted = Key(store);
        Assert.NotEqual(prior, restricted);
        Assert.Equal(65, store.Get(model).Effective.Budget.MaxSystemRamPercent);
        Assert.True(store.DeleteModelOverride(model));
        Assert.NotEqual(restricted, Key(store));
        Assert.Equal(86, store.Get(model).Effective.Budget.MaxSystemRamPercent);
        var restored = Key(store);
        Assert.False(store.DeleteModelOverride(model));
        Assert.Equal(restored, Key(store));
    }

    [Fact]
    public async Task Warm_advice_observed_before_a_delayed_check_cannot_admit_a_revised_profile()
    {
        var store = new ExecutionProfileStore(_ => { });
        var pendingHealth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RouteMemoKey before = Key(store);
        var pending = CheckAfterAwait();
        Assert.False(pending.IsCompleted);

        store.SetQuality(ExecutionQualityProfile.Fast);
        pendingHealth.SetResult();

        Assert.False(await pending);
        Assert.True(Key(store).MatchesExecutionProfile(store.RoutingRevision));

        async Task<bool> CheckAfterAwait()
        {
            await pendingHealth.Task;
            return before.MatchesExecutionProfile(store.RoutingRevision);
        }
    }

    [Fact]
    public void Restore_and_inactive_override_only_retire_the_current_effective_envelope_when_it_changes()
    {
        var store = new ExecutionProfileStore(_ => { });
        var original = store.ExportForBackup();
        var profile = ExecutionProfileStore.BuildDefault("example.gguf", ExecutionQualityProfile.Fast);
        profile.EvidenceSource = "Synthetic evidence";
        profile.Budget.MaxSystemRamPercent = 65;
        RouteMemoKey before = Key(store);
        store.SetModelOverride(profile);
        Assert.Equal(before, Key(store)); // Inactive Fast override, Balanced envelope still wins.
        store.SetQuality(ExecutionQualityProfile.Fast);
        Assert.Equal(65, store.Get(profile.ModelKey).Effective.Budget.MaxSystemRamPercent);
        RouteMemoKey fast = Key(store);
        store.ImportForBackup(original);
        Assert.False(fast.MatchesExecutionProfile(store.RoutingRevision));
        Assert.False(before.MatchesExecutionProfile(store.RoutingRevision));
        Assert.Empty(store.Get().ModelOverrides);
        RouteMemoKey restored = Key(store);
        store.ImportForBackup(original);
        Assert.Equal(restored, Key(store));
    }

    [Fact]
    public async Task Delayed_positive_fresh_fit_is_discarded_and_complete_current_cohort_is_retried()
    {
        var store = new ExecutionProfileStore(_ => { });
        var pendingFit = new TaskCompletionSource<HardwareFitEstimate?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var priorFit = new HardwareFitEstimate(true, 150, 200);
        var freshFit = new HardwareFitEstimate(false, 150, 100);
        int probes = 0;
        var pending = SmartRouterService.RetryRoutingFitCohortAsync(
            () => store.RoutingRevision, (revision, ct) => SmartRouterService.ObserveRoutingFitAsync(
                revision, () => store.RoutingRevision, _ => ++probes == 1
                    ? pendingFit.Task : Task.FromResult<HardwareFitEstimate?>(freshFit), ct),
            CancellationToken.None);
        Assert.False(pending.IsCompleted);

        store.SetQuality(ExecutionQualityProfile.Fast);
        pendingFit.SetResult(priorFit);

        var result = await pending;
        Assert.True(result.Current);
        Assert.True(result.Observation.Current);
        Assert.Same(freshFit, result.Observation.Fit);
        Assert.Equal(2, probes);
    }

    [Fact]
    public async Task Repeated_profile_changes_withdraw_fresh_eligibility_without_a_third_probe()
    {
        var store = new ExecutionProfileStore(_ => { });
        int probes = 0;
        var result = await SmartRouterService.RetryRoutingFitCohortAsync(
            () => store.RoutingRevision, (revision, ct) => SmartRouterService.ObserveRoutingFitAsync(
                revision, () => store.RoutingRevision, _ =>
                {
                    store.SetQuality(++probes == 1 ? ExecutionQualityProfile.Fast : ExecutionQualityProfile.Balanced);
                    return Task.FromResult<HardwareFitEstimate?>(new(true, 150, 200));
                }, ct),
            CancellationToken.None);
        Assert.False(result.Current);
        Assert.False(result.Observation.Current);
        Assert.Null(result.Observation.Fit);
        Assert.Equal(2, probes);
    }

    [Fact]
    public async Task Stable_unknown_fit_is_not_a_profile_change_or_retry()
    {
        var store = new ExecutionProfileStore(_ => { });
        int probes = 0;
        var result = await SmartRouterService.RetryRoutingFitCohortAsync(
            () => store.RoutingRevision, (revision, ct) => SmartRouterService.ObserveRoutingFitAsync(
                revision, () => store.RoutingRevision, _ =>
                {
                    probes++;
                    return Task.FromResult<HardwareFitEstimate?>(null);
                }, ct),
            CancellationToken.None);
        Assert.True(result.Current);
        Assert.True(result.Observation.Current);
        Assert.Null(result.Observation.Fit);
        Assert.Equal(1, probes);
    }

    private static RouteMemoKey Key(ExecutionProfileStore store) =>
        new(RouteMode.Auto, "coding", "coding", "balanced", 0.8, false, true, store.RoutingRevision);

    private static void Remember(RouteDecisionMemo memo, RouteMemoKey key)
    {
        var evidence = new CandidateEvidenceDto
        {
            FileName = "example.gguf", FilePath = "example.gguf", IsCurrentAssignment = false
        };
        memo.Store(new RouteMemoEntry
        {
            Key = key, Stamp = 1, CreatedTicks = memo.NowTicks, SelectedPath = evidence.FilePath, Role = key.NormalizedRole,
            Candidates = [evidence], Selected = evidence
        });
    }
}
