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

    private static readonly Guid Gpu = new("947881b1-0526-4d15-b0f2-f90cb1d2b11d");
    private static readonly Guid ReplacementGpu = new("a57899d3-bc92-4528-9d51-46464dee9be1");
    private static GamingVramSample Sample(int mib) => new(Gpu, mib);
    private static Task<GamingVramSample?> Used(int? mib) => Task.FromResult<GamingVramSample?>(
        mib is int value ? Sample(value) : null);

    private static Func<CancellationToken, Task<GamingVramSample?>> Sequence(params int?[] values)
    {
        int i = 0;
        return _ => Used(values[Math.Min(Interlocked.Increment(ref i) - 1, values.Length - 1)]);
    }

    [Fact]
    public async Task Verifier_Verified_WhenOwnedProcessesGoneAndMemorySettles()
    {
        var report = await GamingVramReleaseVerifier.VerifyAsync(
            Sample(14_000), Sequence(9_000, 2_000, 1_000, 990), () => Array.Empty<int>(), CancellationToken.None,
            TimeSpan.FromSeconds(2), Fast);

        Assert.Equal(GamingVramReleaseOutcome.Verified, report.Outcome);
        Assert.Equal(990, report.AfterUsedMib);
        Assert.Equal(-13_010, report.ObservedUsedChangeMib);
    }

    [Fact]
    public async Task Verifier_NotReleased_WhenOwnedProcessSurvivesBoundedWait()
    {
        var report = await GamingVramReleaseVerifier.VerifyAsync(
            Sample(14_000), Sequence(14_000), () => new[] { 4242 }, CancellationToken.None, TimeSpan.FromMilliseconds(60), Fast);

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
        var report = await GamingVramReleaseVerifier.VerifyAsync(Sample(100),
            _ => synchronous
                ? throw new OperationCanceledException(provider.Token)
                : Task.FromCanceled<GamingVramSample?>(provider.Token),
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
        Assert.Null(report.ObservedUsedChangeMib);
    }

    [Fact]
    public async Task Verifier_Unverified_WhenMemoryNeverSettles()
    {
        int value = 20_000;
        var report = await GamingVramReleaseVerifier.VerifyAsync(
            Sample(20_000), _ => Used(value -= 1_000), () => Array.Empty<int>(), CancellationToken.None,
            TimeSpan.FromMilliseconds(60), Fast);

        Assert.Equal(GamingVramReleaseOutcome.Unverified, report.Outcome);
    }

    [Fact]
    public async Task Verifier_SamplerFault_IsTreatedAsUnknown_NotAsFailure()
    {
        var report = await GamingVramReleaseVerifier.VerifyAsync(
            Sample(1_000), _ => throw new InvalidOperationException("nvml"), () => Array.Empty<int>(), CancellationToken.None,
            TimeSpan.FromMilliseconds(40), Fast);

        Assert.Equal(GamingVramReleaseOutcome.Unverified, report.Outcome);
    }

    [Fact]
    public async Task Verifier_HonoursCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GamingVramReleaseVerifier.VerifyAsync(
            Sample(1), Sequence(1), () => new[] { 1 }, cts.Token, TimeSpan.FromSeconds(5), Fast));
    }

    [Fact]
    public async Task Verifier_never_probes_gpu_when_the_first_owned_check_has_already_exhausted_the_budget()
    {
        int ownedReads = 0, telemetryReads = 0;
        var report = await GamingVramReleaseVerifier.VerifyAsync(Sample(1000),
            _ => { telemetryReads++; return Used(1); },
            () => { ownedReads++; return new[] { 404 }; },
            CancellationToken.None, TimeSpan.Zero);

        Assert.Equal(1, ownedReads);
        Assert.Equal(0, telemetryReads);
        Assert.Equal(GamingVramReleaseOutcome.NotReleased, report.Outcome);
        Assert.Null(report.AfterUsedMib);
        Assert.Null(report.ObservedUsedChangeMib);
    }

    [Fact]
    public async Task Verifier_defers_two_gpu_samples_until_owned_processes_exit()
    {
        int ownedReads = 0, telemetryReads = 0;
        var report = await GamingVramReleaseVerifier.VerifyAsync(Sample(1000),
            _ => { Assert.True(ownedReads >= 2); telemetryReads++; return Used(200); },
            () => ++ownedReads == 1 ? new[] { 404 } : Array.Empty<int>(),
            CancellationToken.None, TimeSpan.FromSeconds(2), TimeSpan.Zero);

        Assert.Equal(4, ownedReads); // survivor, before each GPU read, and one final check
        Assert.Equal(2, telemetryReads);
        Assert.Equal(GamingVramReleaseOutcome.Verified, report.Outcome);
        Assert.Equal(-800, report.ObservedUsedChangeMib);
    }

    [Fact]
    public async Task Verifier_discards_apparent_stability_if_ownership_reappears_during_the_gpu_sample()
    {
        int telemetryReads = 0;
        bool reappeared = false;
        var report = await GamingVramReleaseVerifier.VerifyAsync(Sample(1000),
            _ => Used(++telemetryReads <= 2 ? 200 : 205),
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
        var report = await GamingVramReleaseVerifier.VerifyAsync(Sample(1000),
            _ => Used(null),
            () => ++ownedReads == 1 ? Array.Empty<int>() : new[] { 404 },
            CancellationToken.None, TimeSpan.Zero);

        Assert.Equal(2, ownedReads);
        Assert.Equal(GamingVramReleaseOutcome.NotReleased, report.Outcome);
        Assert.Null(report.ObservedUsedChangeMib);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Verifier_deadline_bounds_unresponsive_telemetry_and_confirms_ownership(bool survivor)
    {
        var pending = new TaskCompletionSource<GamingVramSample?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int ownedReads = 0;
        var verify = GamingVramReleaseVerifier.VerifyAsync(Sample(1000),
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
            Assert.Null(report.ObservedUsedChangeMib);
        }
        finally { pending.TrySetResult(Sample(500)); }
    }

    [Fact]
    public async Task Verifier_step_cannot_outlive_deadline_or_start_another_probe_after_it()
    {
        int probes = 0;
        var report = await GamingVramReleaseVerifier.VerifyAsync(Sample(1000),
            _ => { probes++; return Used(200); }, () => Array.Empty<int>(),
            CancellationToken.None, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5))
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, probes);
        Assert.Equal(GamingVramReleaseOutcome.Unverified, report.Outcome);
        Assert.Null(report.ObservedUsedChangeMib);
    }

    [Fact]
    public async Task Verifier_outer_cancellation_can_leave_an_unresponsive_telemetry_wait()
    {
        var pending = new TaskCompletionSource<GamingVramSample?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var owner = new CancellationTokenSource();
        var verify = GamingVramReleaseVerifier.VerifyAsync(Sample(1000),
            _ => { started.TrySetResult(); return pending.Task; }, () => Array.Empty<int>(),
            owner.Token, TimeSpan.FromSeconds(20), Fast);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            owner.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => verify.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally { pending.TrySetResult(Sample(500)); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replaced_adapter_cannot_reuse_the_same_reading_or_a_prior_stable_sample(bool replacedAfterOne)
    {
        int samples = 0;
        var report = await GamingVramReleaseVerifier.VerifyAsync(Sample(1_000), _ =>
        {
            Guid observed = ++samples == 1 && replacedAfterOne ? Gpu : ReplacementGpu;
            return Task.FromResult<GamingVramSample?>(new(observed, 100));
        }, () => Array.Empty<int>(), default, TimeSpan.FromSeconds(2), TimeSpan.Zero);

        Assert.Equal(replacedAfterOne ? 2 : 1, samples);
        Assert.Equal(GamingVramReleaseOutcome.Unverified, report.Outcome);
        Assert.Null(report.AfterUsedMib);
        Assert.Null(report.ObservedUsedChangeMib);
    }

    [Fact]
    public async Task Observed_whole_card_increase_is_not_rewritten_as_zero_freed()
    {
        var report = await GamingVramReleaseVerifier.VerifyAsync(Sample(1_000), Sequence(1_500, 1_500),
            () => Array.Empty<int>(), default, TimeSpan.FromSeconds(2), TimeSpan.Zero);
        Assert.Equal(GamingVramReleaseOutcome.Verified, report.Outcome);
        Assert.Equal(500, report.ObservedUsedChangeMib);
    }

    [Fact]
    public async Task Missing_baseline_never_starts_another_optional_probe_but_still_checks_owned_exit()
    {
        int post = 0, owned = 0;
        var report = await GamingVramReleaseVerifier.VerifyAsync(null, _ =>
        {
            post++;
            return Used(100);
        }, () =>
        {
            owned++;
            return Array.Empty<int>();
        }, default, TimeSpan.FromSeconds(2), TimeSpan.Zero);
        Assert.Equal(0, post);
        Assert.Equal(2, owned);
        Assert.Equal(GamingVramReleaseOutcome.Unverified, report.Outcome);
        Assert.Null(report.ObservedUsedChangeMib);
    }

    [Fact]
    public async Task Optional_baseline_deadline_returns_unknown_even_if_telemetry_does_not_cancel()
    {
        var pending = new TaskCompletionSource<GamingVramSample?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observed = default;
        var timed = GamingVramReleaseVerifier.ReadBaselineAsync(ct => { observed = ct; return pending.Task; },
            default, TimeSpan.FromMilliseconds(50));
        Assert.Null(await timed.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(observed.IsCancellationRequested);
        pending.TrySetResult(Sample(1_000));
        Assert.Null(await timed);
    }

    [Fact]
    public async Task Baseline_deadline_does_not_swallow_owner_cancellation()
    {
        using var owner = new CancellationTokenSource();
        var pending = new TaskCompletionSource<GamingVramSample?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timed = GamingVramReleaseVerifier.ReadBaselineAsync(_ => pending.Task, owner.Token);
        owner.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => timed);
        pending.TrySetResult(Sample(800));
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("GPU-947881b1-0526-4d15-b0f2-f90cb1d2b11d", "--device=CUDA0", true)]
    [InlineData("GPU-947881b1-0526-4d15-b0f2-f90cb1d2b11d", "--main-gpu=0", true)]
    [InlineData("GPU-a57899d3-bc92-4528-9d51-46464dee9be1", "--device=CUDA0", false)]
    [InlineData("GPU-947881b1-0526-4d15-b0f2-f90cb1d2b11d", "--main-gpu=1", false)]
    [InlineData("GPU-947881b1-0526-4d15-b0f2-f90cb1d2b11d", "--tensor-split=1,1", false)]
    [InlineData(null, "--device=CUDA0", false)]
    [InlineData("0", null, false)]
    [InlineData("GPU-947881b1", null, false)]
    [InlineData("GPU-947881b1-0526-4d15-b0f2-f90cb1d2b11d,1", null, false)]
    [InlineData("", null, false)]
    public void Numeric_evidence_cannot_guess_an_explicit_cuda_device_binding(string? visible, string? argument, bool allowed)
    {
        var scope = GamingVramBinding.FromSelection("text-cuda", argument is string arg ? [arg] : [],
            visible is string selector ? ["CUDA_VISIBLE_DEVICES=" + selector] : []);
        Assert.Equal(allowed, scope.Admits(Sample(0)));
    }

    [Theory]
    [InlineData("GPU-947881b1-0526-4d15-b0f2-f90cb1d2b11d, 0", 0)]
    [InlineData("GPU-947881b1-0526-4d15-b0f2-f90cb1d2b11d, 100\r\n", 100)]
    [InlineData("GPU-947881b1-0526-4d15-b0f2-f90cb1d2b11d, -1", null)]
    [InlineData("GPU-947881b1-0526-4d15-b0f2-f90cb1d2b11d, 2147483648", null)]
    [InlineData("100", null)]
    [InlineData("GPU-947881b1-0526-4d15-b0f2-f90cb1d2b11d, 1\nGPU-a57899d3-bc92-4528-9d51-46464dee9be1, 1", null)]
    [InlineData("GPU-947881b1-0526-4d15-b0f2-f90cb1d2b11d, 1\nGPU-947881b1-0526-4d15-b0f2-f90cb1d2b11d, 1", null)]
    public void Exact_snapshot_requires_a_single_valid_adapter_row(string csv, int? used)
    {
        var sample = GpuMemoryReleaseWaiter.ReadGamingAdapter(csv);
        Assert.Equal(used, sample?.UsedMib);
        Assert.Equal(used.HasValue ? Gpu : (Guid?)null, sample?.Adapter);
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
        Func<CancellationToken, Task<GamingVramSample?>> sampler, Func<IReadOnlyList<int>> owned,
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
        Assert.Equal(-11_210, status.AiVramUsedChangeMib);
        Assert.Contains(status.SuspendedAiWorkloads, w => w.StartsWith("GPU release:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Enter_WithoutTelemetry_StillEntersButIsHonestlyUnverified()
    {
        var (o, entered) = await EnterAsync(Sequence((int?)null), () => Array.Empty<int>());

        Assert.True(entered);
        var status = o.GetStatus();
        Assert.Equal("unverified", status.AiReleaseVerification);
        Assert.Null(status.AiVramUsedChangeMib);
    }

    [Fact]
    public async Task Enter_waits_for_candidate_drain_and_refuses_before_vram_verification_even_with_static_samples()
    {
        var quantizerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var candidateDrained = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int telemetrySamples = 0, ownedProbes = 0;
        var entry = EnterAsync(
            _ => { Interlocked.Increment(ref telemetrySamples); return Used(700); },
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
