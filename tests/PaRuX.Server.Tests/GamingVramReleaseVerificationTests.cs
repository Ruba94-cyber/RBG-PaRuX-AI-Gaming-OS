using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Server.Orchestration.Gaming;
using PaRuX.Server.Orchestration.Gaming.Providers;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Game start -> AI released: the release must be measured, not assumed. Fake telemetry, no hardware.</summary>
public sealed class GamingVramReleaseVerificationTests
{
    private static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(5);

    private static Func<CancellationToken, Task<int?>> Sequence(params int?[] values)
    {
        int i = 0;
        return _ => Task.FromResult(values[Math.Min(Interlocked.Increment(ref i) - 1, values.Length - 1)]);
    }

    [Fact]
    public async Task Verifier_Verified_WhenOwnedProcessesGoneAndMemorySettles()
    {
        var report = await GamingVramReleaseVerifier.VerifyAsync(
            14_000, Sequence(9_000, 2_000, 1_000, 990), () => Array.Empty<int>(), CancellationToken.None,
            TimeSpan.FromSeconds(2), Fast);

        Assert.Equal(GamingVramReleaseOutcome.Verified, report.Outcome);
        Assert.Equal(990, report.AfterUsedMib);
        Assert.Equal(13_010, report.ReleasedMib);
    }

    [Fact]
    public async Task Verifier_NotReleased_WhenOwnedProcessSurvivesBoundedWait()
    {
        var report = await GamingVramReleaseVerifier.VerifyAsync(
            14_000, Sequence(14_000), () => new[] { 4242 }, CancellationToken.None, TimeSpan.FromMilliseconds(60), Fast);

        Assert.Equal(GamingVramReleaseOutcome.NotReleased, report.Outcome);
        Assert.Contains(4242, report.OwnedProcessesStillAlive);
        Assert.True(report.Waited >= TimeSpan.FromMilliseconds(50));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Provider_cancellation_does_not_cancel_gaming_release(bool synchronous)
    {
        using var provider = new CancellationTokenSource();
        provider.Cancel();
        var report = await GamingVramReleaseVerifier.VerifyAsync(100,
            _ => synchronous
                ? throw new OperationCanceledException(provider.Token)
                : Task.FromCanceled<int?>(provider.Token),
            () => Array.Empty<int>(), CancellationToken.None);

        Assert.Equal(GamingVramReleaseOutcome.Unverified, report.Outcome);
        Assert.Null(report.AfterUsedMib);
        Assert.Empty(report.OwnedProcessesStillAlive);
    }

    [Fact]
    public async Task Verifier_Unverified_WhenTelemetryUnavailable_NeverClaimsVerified()
    {
        var report = await GamingVramReleaseVerifier.VerifyAsync(
            null, Sequence((int?)null), () => Array.Empty<int>(), CancellationToken.None, TimeSpan.FromSeconds(1), Fast);

        Assert.Equal(GamingVramReleaseOutcome.Unverified, report.Outcome);
        Assert.Null(report.ReleasedMib);
    }

    [Fact]
    public async Task Verifier_Unverified_WhenMemoryNeverSettles()
    {
        int value = 20_000;
        var report = await GamingVramReleaseVerifier.VerifyAsync(
            20_000, _ => Task.FromResult<int?>(value -= 1_000), () => Array.Empty<int>(), CancellationToken.None,
            TimeSpan.FromMilliseconds(60), Fast);

        Assert.Equal(GamingVramReleaseOutcome.Unverified, report.Outcome);
    }

    [Fact]
    public async Task Verifier_SamplerFault_IsTreatedAsUnknown_NotAsFailure()
    {
        var report = await GamingVramReleaseVerifier.VerifyAsync(
            1_000, _ => throw new InvalidOperationException("nvml"), () => Array.Empty<int>(), CancellationToken.None,
            TimeSpan.FromMilliseconds(40), Fast);

        Assert.Equal(GamingVramReleaseOutcome.Unverified, report.Outcome);
    }

    [Fact]
    public async Task Verifier_HonoursCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GamingVramReleaseVerifier.VerifyAsync(
            1, Sequence(1), () => new[] { 1 }, cts.Token, TimeSpan.FromSeconds(5), Fast));
    }

    [Fact]
    public async Task Verifier_never_probes_gpu_when_the_first_owned_check_has_already_exhausted_the_budget()
    {
        int ownedReads = 0, telemetryReads = 0;
        var report = await GamingVramReleaseVerifier.VerifyAsync(1000,
            _ => { telemetryReads++; return Task.FromResult<int?>(1); },
            () => { ownedReads++; return new[] { 404 }; },
            CancellationToken.None, TimeSpan.Zero);

        Assert.Equal(1, ownedReads);
        Assert.Equal(0, telemetryReads);
        Assert.Equal(GamingVramReleaseOutcome.NotReleased, report.Outcome);
        Assert.Null(report.AfterUsedMib);
        Assert.Null(report.ReleasedMib);
    }

    [Fact]
    public async Task Verifier_defers_two_gpu_samples_until_owned_processes_exit()
    {
        int ownedReads = 0, telemetryReads = 0;
        var report = await GamingVramReleaseVerifier.VerifyAsync(1000,
            _ => { Assert.True(ownedReads >= 2); telemetryReads++; return Task.FromResult<int?>(200); },
            () => ++ownedReads == 1 ? new[] { 404 } : Array.Empty<int>(),
            CancellationToken.None, TimeSpan.FromSeconds(2), TimeSpan.Zero);

        Assert.Equal(4, ownedReads); // survivor, before each GPU read, and one final check
        Assert.Equal(2, telemetryReads);
        Assert.Equal(GamingVramReleaseOutcome.Verified, report.Outcome);
        Assert.Equal(800, report.ReleasedMib);
    }

    [Fact]
    public async Task Verifier_discards_apparent_stability_if_ownership_reappears_during_the_gpu_sample()
    {
        int telemetryReads = 0;
        bool reappeared = false;
        var report = await GamingVramReleaseVerifier.VerifyAsync(1000,
            _ => Task.FromResult<int?>(++telemetryReads <= 2 ? 200 : 205),
            () =>
            {
                if (telemetryReads != 2 || reappeared) return Array.Empty<int>();
                reappeared = true;
                return new[] { 404 };
            },
            CancellationToken.None, TimeSpan.FromSeconds(2), TimeSpan.Zero);

        Assert.True(reappeared);
        Assert.Equal(4, telemetryReads);
        Assert.Equal(205, report.AfterUsedMib);
        Assert.Equal(GamingVramReleaseOutcome.Verified, report.Outcome);
    }

    [Fact]
    public async Task Verifier_rechecks_ownership_after_even_an_unavailable_final_gpu_sample()
    {
        int ownedReads = 0;
        var report = await GamingVramReleaseVerifier.VerifyAsync(1000,
            _ => Task.FromResult<int?>(null),
            () => ++ownedReads == 1 ? Array.Empty<int>() : new[] { 404 },
            CancellationToken.None, TimeSpan.Zero);

        Assert.Equal(2, ownedReads);
        Assert.Equal(GamingVramReleaseOutcome.NotReleased, report.Outcome);
        Assert.Null(report.ReleasedMib);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Verifier_deadline_bounds_unresponsive_telemetry_and_confirms_ownership(bool survivor)
    {
        var pending = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int ownedReads = 0;
        var verify = GamingVramReleaseVerifier.VerifyAsync(1000,
            _ => { started.TrySetResult(); return pending.Task; },
            () => ++ownedReads == 1 || !survivor ? Array.Empty<int>() : new[] { 404 },
            CancellationToken.None, TimeSpan.FromMilliseconds(100), Fast);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var report = await verify.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(survivor ? GamingVramReleaseOutcome.NotReleased : GamingVramReleaseOutcome.Unverified,
                report.Outcome);
            Assert.Equal(2, ownedReads);
            Assert.Null(report.AfterUsedMib);
            Assert.Null(report.ReleasedMib);
        }
        finally { pending.TrySetResult(500); }
    }

    [Fact]
    public async Task Verifier_step_cannot_outlive_deadline_or_start_another_probe_after_it()
    {
        int probes = 0;
        var report = await GamingVramReleaseVerifier.VerifyAsync(1000,
            _ => { probes++; return Task.FromResult<int?>(200); }, () => Array.Empty<int>(),
            CancellationToken.None, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5))
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, probes);
        Assert.Equal(GamingVramReleaseOutcome.Unverified, report.Outcome);
        Assert.Null(report.ReleasedMib);
    }

    [Fact]
    public async Task Verifier_outer_cancellation_can_leave_an_unresponsive_telemetry_wait()
    {
        var pending = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var owner = new CancellationTokenSource();
        var verify = GamingVramReleaseVerifier.VerifyAsync(1000,
            _ => { started.TrySetResult(); return pending.Task; }, () => Array.Empty<int>(),
            owner.Token, TimeSpan.FromSeconds(20), Fast);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            owner.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => verify.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally { pending.TrySetResult(500); }
    }

    private sealed class OkInput : IInputProvider
    {
        public string Id => "vram-test-input";
        public string Name => "Test";
        public bool IsInstalled => true;
        public string? ExecutablePath => null;
        public Task<bool> StartAsync(GamingProfileDto profile, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> StopAsync(GamingProfileDto profile, CancellationToken ct) => Task.FromResult(true);
    }

    private static async Task<(WorkloadOrchestrator Orchestrator, bool Entered)> EnterAsync(
        Func<CancellationToken, Task<int?>> sampler, Func<IReadOnlyList<int>> owned,
        Func<CancellationToken, Task<bool>>? evaluations = null,
        Func<CancellationToken, Task<bool>>? quantization = null)
    {
        string profiles = Path.Combine(Path.GetTempPath(), "parux-vram-profiles-" + Guid.NewGuid().ToString("N") + ".json");
        string state = Path.Combine(Path.GetTempPath(), "parux-vram-state-" + Guid.NewGuid().ToString("N"));
        using var scope = LocalAiPaths.UseStateDirForTests(state);
        try
        {
            new GamingProfileStore(profiles).Save(new GamingProfileDto
            {
                Name = "Vram Verify", SessionType = "local", LauncherProvider = "none",
                InputProvider = "vram-test-input", SuspendProvider = "none", RestoreAiOnExit = false
            });
            var env = new TestHostEnvironment { EnvironmentName = "Testing" };
            var pm = new LocalAiProcessManager();
            var runtime = new LocalRuntimeService(env, pm, new ExternalTextProviderService());
            var orchestrator = new WorkloadOrchestrator(runtime, pm, new MediaJobService(null!), new SpeechService(runtime),
                new GamingProfileStore(profiles),
                inputProviders: new[] { new OkInput() },
                gpuUsedMibSampler: sampler, ownedInferenceProbe: owned,
                stopEvaluationsForGaming: evaluations, stopQuantizationForGaming: quantization);
            orchestrator.VramVerifyMaxWait = TimeSpan.FromMilliseconds(400);
            orchestrator.VramVerifyInterval = Fast;
            bool entered = await orchestrator.EnterGamingSessionAsync("Vram Verify", CancellationToken.None);
            return (orchestrator, entered);
        }
        finally
        {
            try { if (File.Exists(profiles)) File.Delete(profiles); } catch { }
            try { if (Directory.Exists(state)) Directory.Delete(state, true); } catch { }
        }
    }

    [Fact]
    public async Task Enter_ReportsVerifiedRelease_WithMeasuredMib()
    {
        var (o, entered) = await EnterAsync(Sequence(12_000, 3_000, 800, 790, 790), () => Array.Empty<int>());

        Assert.True(entered);
        var status = o.GetStatus();
        Assert.Equal("verified", status.AiReleaseVerification);
        Assert.Equal(11_210, status.AiVramReleasedMib);
        Assert.Contains(status.SuspendedAiWorkloads, w => w.StartsWith("GPU release:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Enter_WithoutTelemetry_StillEntersButIsHonestlyUnverified()
    {
        var (o, entered) = await EnterAsync(Sequence((int?)null), () => Array.Empty<int>());

        Assert.True(entered);
        var status = o.GetStatus();
        Assert.Equal("unverified", status.AiReleaseVerification);
        Assert.Null(status.AiVramReleasedMib);
    }

    [Fact]
    public async Task Enter_waits_for_candidate_drain_and_refuses_before_vram_verification_even_with_static_samples()
    {
        var quantizerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var candidateDrained = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int telemetrySamples = 0, ownedProbes = 0;
        var entry = EnterAsync(
            _ => { Interlocked.Increment(ref telemetrySamples); return Task.FromResult<int?>(700); },
            () => { Interlocked.Increment(ref ownedProbes); return Array.Empty<int>(); },
            _ => candidateDrained.Task,
            _ => { quantizerEntered.TrySetResult(); return Task.FromResult(true); });
        try
        {
            await quantizerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(entry.IsCompleted);
        }
        finally { candidateDrained.TrySetResult(false); }

        var (orchestrator, entered) = await entry.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(entered);
        Assert.NotEqual("GamingLocal", orchestrator.CurrentState);
        Assert.Contains("Candidate evaluation did not confirm shutdown", orchestrator.GetStatus().Message ?? "");
        Assert.NotEqual("verified", orchestrator.GetStatus().AiReleaseVerification);
        Assert.Equal(1, telemetrySamples); // baseline only
        Assert.Equal(0, ownedProbes);
    }

    [Fact]
    public async Task Enter_FailsHonestly_WhenOwnedInferenceProcessSurvives_AndRollsBackWithoutGaming()
    {
        var (o, entered) = await EnterAsync(Sequence(12_000), () => new[] { 31337 });

        Assert.False(entered);
        Assert.NotEqual("GamingLocal", o.CurrentState);
        Assert.Contains("not released", o.GetStatus().Message ?? "", StringComparison.OrdinalIgnoreCase);
    }
}
