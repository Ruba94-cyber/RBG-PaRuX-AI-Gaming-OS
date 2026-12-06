using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RoutingRetrievalMemoryRecoveryTests
{
    private static CandidateEvidenceDto Candidate(bool? fits) =>
        new() { FilePath = "fixture.gguf", FileName = "fixture.gguf", IsCurrentAssignment = false, HardwareCompatible = fits };

    [Theory]
    [InlineData(false, true, false, 1)]
    [InlineData(true, false, false, 1)]
    [InlineData(true, true, true, 1)]
    [InlineData(true, true, false, 0)]
    public async Task Ineligible_checks_never_release_owned_idle_caches(
        bool allow, bool usable, bool fits, int count)
    {
        int releaseCalls = 0;
        Assert.False(await RoutingRetrievalMemoryRecovery.WaitForFreshFitAsync(
            allow, usable, Enumerable.Repeat(Candidate(fits), count).ToArray(),
            () => { releaseCalls++; return 0; }, default, NoDelay));
        Assert.Equal(0, releaseCalls);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(1, true)]
    public async Task Positive_owned_release_requests_one_fresh_fit_without_changing_candidate(
        int released, bool expected)
    {
        var candidate = Candidate(false);
        var calls = new List<string>();
        using var owner = new CancellationTokenSource();
        Assert.Equal(expected, await RoutingRetrievalMemoryRecovery.WaitForFreshFitAsync(
            true, true, [candidate, Candidate(null)],
            () => { calls.Add("release"); return released; }, owner.Token,
            (time, ct) =>
            {
                Assert.Equal(CorporateMemoryPreflightRecovery.ObservationDelay, time);
                Assert.Equal(owner.Token, ct);
                calls.Add("observe");
                return Task.CompletedTask;
            }));
        Assert.Equal<string>(expected ? new[] { "release", "observe" } : new[] { "release" }, calls.ToArray());
        Assert.False(candidate.HardwareCompatible);
    }

    [Fact]
    public async Task Cancellation_before_and_after_release_prevents_fresh_fit()
    {
        using var owner = new CancellationTokenSource();
        owner.Cancel();
        int releaseCalls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RoutingRetrievalMemoryRecovery.WaitForFreshFitAsync(
            true, true, [Candidate(false)], () => { releaseCalls++; return 0; }, owner.Token, NoDelay));
        Assert.Equal(0, releaseCalls);

        using var during = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RoutingRetrievalMemoryRecovery.WaitForFreshFitAsync(
            true, true, [Candidate(false)], () => { during.Cancel(); return 1; }, during.Token, NoDelay));

        using var observing = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RoutingRetrievalMemoryRecovery.WaitForFreshFitAsync(
            true, true, [Candidate(false)], () => 1, observing.Token,
            (_, _) => { observing.Cancel(); return Task.CompletedTask; }));
    }

    [Fact]
    public async Task Ordinary_cache_error_leaves_fit_unchanged_but_cancel_and_oom_propagate()
    {
        Assert.False(await RoutingRetrievalMemoryRecovery.WaitForFreshFitAsync(
            true, true, [Candidate(false)], () => throw new IOException("Fixture"), default, NoDelay));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RoutingRetrievalMemoryRecovery.WaitForFreshFitAsync(
            true, true, [Candidate(false)], () => throw new OperationCanceledException(), default, NoDelay));
        await Assert.ThrowsAsync<OutOfMemoryException>(() => RoutingRetrievalMemoryRecovery.WaitForFreshFitAsync(
            true, true, [Candidate(false)], () => throw new OutOfMemoryException(), default, NoDelay));
    }

    [Fact]
    public void Router_passes_the_explicit_opt_in_and_resamples_corporate_memory_after_observation()
    {
        DirectoryInfo? root = new DirectoryInfo(AppContext.BaseDirectory);
        string relative = Path.Combine("src", "PaRuX.Server", "SmartRouterService.cs");
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int recovery = source.IndexOf("RoutingRetrievalMemoryRecovery.WaitForFreshFitAsync(", StringComparison.Ordinal);
        Assert.True(recovery >= 0);
        string slice = source[recovery..];
        Assert.Contains("allowRetrievalReclaim, !corporateAuto || corporateRam?.IsValid == true, results", slice);
        Assert.Contains("corporateRam = _runtimeManager.SampleCorporateAutoRam()", slice);
        Assert.Contains("EstimateCorporateAutoFit(candidate.FilePath, corporateRam)", slice);
        Assert.Equal(1, source.Split("ReleaseIdleRetrievalModelsForMemoryPressure()", StringSplitOptions.None).Length - 1);
    }

    private static Task NoDelay(TimeSpan _, CancellationToken __) => throw new InvalidOperationException("Unexpected delay");
}
