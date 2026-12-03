using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateMemoryPreflightRecoveryTests
{
    private static readonly HardwareFitEstimate Refused = new(false, 1900, 1300);
    private static readonly HardwareFitEstimate Recovered = new(true, 1900, 2150);

    [Fact]
    public async Task Measured_refusal_retries_the_same_fit_once_after_idle_release_and_observation()
    {
        var steps = new List<string>();
        using var stop = new CancellationTokenSource();
        HardwareFitEstimate? fit = await CorporateMemoryPreflightRecovery.RetryOnceAsync(Refused,
            () => { steps.Add("idle release"); return 2; },
            token =>
            {
                Assert.Equal(stop.Token, token);
                steps.Add("fresh fit");
                return Task.FromResult<HardwareFitEstimate?>(Recovered);
            },
            stop.Token,
            (duration, token) =>
            {
                Assert.Equal(TimeSpan.FromMilliseconds(150), duration);
                Assert.Equal(stop.Token, token);
                steps.Add("observation");
                return Task.CompletedTask;
            });

        Assert.Same(Recovered, fit);
        Assert.Equal(new[] { "idle release", "observation", "fresh fit" }, steps);
    }

    [Fact]
    public async Task A_fit_that_succeeds_or_cannot_be_measured_does_not_release_retrieval()
    {
        foreach (HardwareFitEstimate? initial in new[] { Recovered, null, Refused with { NeededMib = double.NaN } })
        {
            int releaseCalls = 0;
            Assert.Same(initial, await CorporateMemoryPreflightRecovery.RetryOnceAsync(initial,
                () => { releaseCalls++; return 0; }, UnexpectedReread, CancellationToken.None, UnexpectedDelay));
            Assert.Equal(0, releaseCalls);
        }
    }

    [Fact]
    public async Task Nothing_idle_or_a_recoverable_release_error_does_not_retry_or_override_admission()
    {
        Assert.Same(Refused, await CorporateMemoryPreflightRecovery.RetryOnceAsync(
            Refused, () => 0, UnexpectedReread, CancellationToken.None, UnexpectedDelay));
        Assert.Same(Refused, await CorporateMemoryPreflightRecovery.RetryOnceAsync(
            Refused, () => throw new IOException("Synthetic unavailable cache"), UnexpectedReread,
            CancellationToken.None, UnexpectedDelay));
    }

    [Fact]
    public async Task Release_is_not_an_admission_when_a_fresh_sample_still_refuses_or_is_unknown()
    {
        HardwareFitEstimate fresh = Refused with { AvailableMib = 1500 };
        foreach (HardwareFitEstimate? observed in new[] { fresh, null })
        {
            int rereads = 0;
            HardwareFitEstimate? result = await CorporateMemoryPreflightRecovery.RetryOnceAsync(
                Refused, () => 1,
                _ => { rereads++; return Task.FromResult(observed); },
                CancellationToken.None, SkipDelay);
            Assert.Same(observed ?? Refused, result);
            Assert.Equal(1, rereads);
            Assert.False(result?.Compatible);
        }
    }

    [Fact]
    public async Task Stop_before_release_or_during_observation_never_returns_a_fit()
    {
        using var before = new CancellationTokenSource();
        before.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CorporateMemoryPreflightRecovery.RetryOnceAsync(
            Refused, () => throw new InvalidOperationException("No release expected"), UnexpectedReread,
            before.Token, UnexpectedDelay));

        using var during = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CorporateMemoryPreflightRecovery.RetryOnceAsync(
            Refused, () => 1, UnexpectedReread, during.Token, (_, _) =>
            {
                during.Cancel();
                return Task.CompletedTask;
            }));
    }

    [Fact]
    public void Runtime_manager_uses_the_recovery_only_at_the_exclusive_preflight_not_status_or_candidate_checks()
    {
        string source = RuntimeManagerSource();
        var enable = "CheckHardwareCompatibilityAsync(path, role, ct, allowCorporatePreflightReclaim: true)";
        int exclusive = source.IndexOf("private async Task<RuntimeLoadResult?> PrepareAndCheckTextModelStartAsync(", StringComparison.Ordinal);
        int lease = source.IndexOf("IsCurrentMediaWriter(transition", exclusive, StringComparison.Ordinal);
        int enabled = source.IndexOf(enable, lease, StringComparison.Ordinal);
        int nextMethod = source.IndexOf("private async Task PrepareExclusiveTextTransitionAsync(", lease, StringComparison.Ordinal);
        Assert.True(exclusive >= 0 && lease > exclusive && enabled > lease && enabled < nextMethod);
        Assert.Equal(source.IndexOf(enable, StringComparison.Ordinal), source.LastIndexOf(enable, StringComparison.Ordinal));
        Assert.Contains("bool allowCorporatePreflightReclaim = false", source);
        Assert.Contains("allowCorporatePreflightReclaim && CorporateMode.IsActive", source);
        Assert.Contains("token => EstimateHardwareFitForAdmissionAsync(path, token)", source);
        Assert.Contains("CheckHardwareCompatibilityAsync(alt, normalizedRole, ct)", source);
    }

    private static Task<HardwareFitEstimate?> UnexpectedReread(CancellationToken _) =>
        throw new InvalidOperationException("No reread expected.");
    private static Task UnexpectedDelay(TimeSpan _, CancellationToken __) =>
        throw new InvalidOperationException("No wait expected.");
    private static Task SkipDelay(TimeSpan _, CancellationToken __) => Task.CompletedTask;

    private static string RuntimeManagerSource()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string fileName = Path.Combine(directory.FullName, "src", "PaRuX.Server", "RuntimeManagerService.cs");
            if (File.Exists(fileName)) return File.ReadAllText(fileName);
        }
        throw new FileNotFoundException("Production RuntimeManagerService.cs was not found.");
    }
}
