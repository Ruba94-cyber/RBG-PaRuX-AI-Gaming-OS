using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Hermetic: planner is pure; the optimizer runs against a fake ComfyUI harness with scripted timings and images.</summary>
public sealed class ComfyMediaOptimizerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-comfyopt-" + Guid.NewGuid().ToString("N"));
    private DateTime _now = new(2026, 10, 25, 12, 0, 0, DateTimeKind.Utc);
    public ComfyMediaOptimizerTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private const string Help = @"
usage: main.py [--cuda-malloc | --disable-cuda-malloc] [--use-pytorch-cross-attention | --use-sage-attention]
  --gpu-only
  --highvram
  --lowvram
  --novram
  --reserve-vram RESERVE_VRAM
  --disable-dynamic-vram
  --enable-dynamic-vram
  --fast [FAST ...]     Enable some untested and potentially quality
                        deteriorating optimizations. Current valid optimizations:
                        fp16_accumulation fp8_matrix_mult cublas_ops autotune
  --debug-hang          Enable stack trace dumps
";

    private static ComfyCapabilities Caps => ComfyHelpParser.Parse(Help);
    private static ComfyGpuFacts Blackwell16(long free = 15L << 30) =>
        new("NVIDIA GeForce RTX 5080", 16L << 30, free, 12.0, "617.14", true, true);
    private static readonly ComfyModelFootprint Small = new(4L << 30, 2L << 30, 335_000_000, 1024, 1024);
    private static readonly ComfyModelFootprint Huge = new(14L << 30, 8L << 30, 335_000_000, 1024, 1024);
    private static readonly ComfyEnvironmentFacts Cuda = new(true, false, false, false);

    // ---- help parsing / planner ---------------------------------------------------------------------------------

    [Fact]
    public void Help_parser_reads_flags_and_fast_options()
    {
        ComfyCapabilities c = Caps;
        Assert.True(c.Supports("--cuda-malloc"));
        Assert.True(c.Supports("--use-pytorch-cross-attention"));
        Assert.False(c.Supports("--use-flash-attention"));
        Assert.Equal(new[] { "autotune", "cublas_ops", "fp16_accumulation", "fp8_matrix_mult" }, c.FastOptions.OrderBy(x => x).ToArray());
        Assert.Empty(ComfyHelpParser.Parse("").Flags);
    }

    [Fact]
    public void Plan_is_deterministic_and_every_choice_has_a_reason()
    {
        var a = ComfyLaunchPlanner.Plan(Blackwell16(), Small, Cuda, Caps, ComfyPlanTier.Aggressive);
        var b = ComfyLaunchPlanner.Plan(Blackwell16(), Small, Cuda, Caps, ComfyPlanTier.Aggressive);
        Assert.Equal(a.Key, b.Key);
        Assert.All(a.Decisions, d => Assert.False(string.IsNullOrWhiteSpace(d.Reason)));
    }

    [Fact]
    public void Model_that_fits_stays_resident_without_dynamic_streaming()
    {
        var p = ComfyLaunchPlanner.Plan(Blackwell16(), Small, Cuda, Caps, ComfyPlanTier.Safe);
        Assert.Contains("--disable-dynamic-vram", p.Arguments);
        Assert.Contains("--gpu-only", p.Arguments);
        Assert.DoesNotContain("--enable-dynamic-vram", p.Arguments);
        Assert.Equal("default", p.TextEncoderDevice);
    }

    [Fact]
    public void Model_that_does_not_fit_streams_and_offloads_the_text_encoder()
    {
        var p = ComfyLaunchPlanner.Plan(Blackwell16(), Huge, Cuda, Caps, ComfyPlanTier.Safe);
        Assert.Contains("--enable-dynamic-vram", p.Arguments);
        Assert.Contains("--lowvram", p.Arguments);
        Assert.Equal("cpu", p.TextEncoderDevice);
        Assert.DoesNotContain("--gpu-only", p.Arguments);
    }

    [Fact]
    public void Flags_the_installed_comfyui_does_not_list_are_never_emitted()
    {
        ComfyCapabilities old = ComfyHelpParser.Parse("--reserve-vram X\n--highvram\n--lowvram");
        var p = ComfyLaunchPlanner.Plan(Blackwell16(), Small, Cuda, old, ComfyPlanTier.Aggressive);
        Assert.All(p.Arguments.Where(a => a.StartsWith("--", StringComparison.Ordinal)), a => Assert.True(old.Supports(a), a));
        Assert.DoesNotContain("--fast", p.Arguments);
        Assert.DoesNotContain("--cuda-malloc", p.Arguments);
    }

    [Fact]
    public void Fast_is_aggressive_tier_only_and_marked_as_changing_numerics()
    {
        Assert.DoesNotContain("--fast", ComfyLaunchPlanner.Plan(Blackwell16(), Small, Cuda, Caps, ComfyPlanTier.Safe).Arguments);
        var p = ComfyLaunchPlanner.Plan(Blackwell16(), Small, Cuda, Caps, ComfyPlanTier.Aggressive);
        Assert.Contains("--fast", p.Arguments);
        Assert.True(p.ChangesNumerics);
        Assert.False(ComfyLaunchPlanner.Plan(Blackwell16(), Small, Cuda, Caps, ComfyPlanTier.Safe).ChangesNumerics);
    }

    [Fact]
    public void Pre_ada_gpu_gets_no_fast_options_and_sage_only_when_it_works()
    {
        var turing = new ComfyGpuFacts("RTX 2070", 8L << 30, 7L << 30, 7.5, "560", true, true);
        Assert.DoesNotContain("--fast", ComfyLaunchPlanner.Plan(turing, Small, Cuda, Caps, ComfyPlanTier.Aggressive).Arguments);
        var withSage = new ComfyEnvironmentFacts(true, true, false, false);
        Assert.Contains("--use-sage-attention", ComfyLaunchPlanner.Plan(Blackwell16(), Small, withSage, Caps, ComfyPlanTier.Aggressive).Arguments);
        Assert.DoesNotContain("--use-sage-attention", ComfyLaunchPlanner.Plan(Blackwell16(), Small, withSage, Caps, ComfyPlanTier.Safe).Arguments);
    }

    [Fact]
    public void CPU_only_pytorch_yields_no_tuning_and_says_why()
    {
        var p = ComfyLaunchPlanner.Plan(Blackwell16(), Small, new ComfyEnvironmentFacts(false, false, false, false), Caps, ComfyPlanTier.Aggressive);
        Assert.Empty(p.Arguments);
        Assert.Contains("no CUDA", p.Decisions[0].Reason);
    }

    // ---- optimizer ------------------------------------------------------------------------------------------------

    private sealed class FakeHarness : IComfyCalibrationHarness
    {
        public bool Gaming, Busy;
        public ComfyEngineSnapshot Snapshot = new("hw1", "0.37.0", "2.14.1+cu130", "model1", "z-image-turbo",
            Blackwell16(), Small, Cuda, Caps);
        /// <summary>args key -> (cold, warm, peakMiB, ssim vs baseline). Missing key = failure.</summary>
        public Dictionary<string, (double Cold, double Warm, long PeakMib, double Ssim, bool Identical)> Script = new();
        public List<string> Runs = new();
        public Func<IReadOnlyList<string>, Task>? OnRun;
        public Func<string, ComfyCandidateRun, ComfyCandidateRun>? TransformRun;
        public Action<ComfyEngineSnapshot>? OnConfirm;
        public Func<CancellationToken, Task<ComfyCalibrationInputLease?>>? CaptureInputs;
        public int InputCaptures;

        public Task<ComfyCalibrationInputLease?> CaptureInputsAsync(ComfyEngineSnapshot expected, CancellationToken ct)
        {
            InputCaptures++;
            return CaptureInputs?.Invoke(ct) ?? Task.FromResult<ComfyCalibrationInputLease?>(null);
        }

        public bool IsGamingActive() => Gaming;
        public bool IsBusy() => Busy;
        public Task<ComfyEngineSnapshot> InspectAsync(CancellationToken ct) => Task.FromResult(Snapshot);
        public async Task<ComfyCandidateRun> RunAsync(IReadOnlyList<string> args, int warmRuns, CancellationToken ct,
            ComfyEngineSnapshot? expected = null)
        {
            ct.ThrowIfCancellationRequested();
            string key = string.Join(' ', args);
            Runs.Add(key);
            if (OnRun is not null) await OnRun(args);
            if (!Script.TryGetValue(key, out var s)) throw new InvalidOperationException("scripted failure for: " + key);
            var samples = new List<ComfyRunSample> { new(ComfyMediaOptimizer.SeedFor(0), s.Cold, key + "#0") };
            for (int i = 1; i <= warmRuns; i++) samples.Add(new(ComfyMediaOptimizer.SeedFor(i), s.Warm, key + "#" + i));
            var run = new ComfyCandidateRun(samples, s.PeakMib << 20, 4.0);
            return TransformRun?.Invoke(key, run) ?? run;
        }
        public void EnsureCurrentTarget(ComfyEngineSnapshot expected) => OnConfirm?.Invoke(expected);
        public Task<ComfyImageComparison> CompareAsync(string reference, string candidate, CancellationToken ct)
        {
            string key = candidate[..candidate.LastIndexOf('#')];
            var s = Script[key];
            return Task.FromResult(new ComfyImageComparison(s.Identical, s.Ssim));
        }
    }

    private (ComfyMediaOptimizer Opt, ComfyOptimizationStore Store, LocalBenchmarkHistoryStore History) Make(FakeHarness h)
    {
        var store = new ComfyOptimizationStore(_dir);
        var hist = new LocalBenchmarkHistoryStore(_dir);
        return (new ComfyMediaOptimizer(h, store, hist, () => _now), store, hist);
    }

    private static string Key(ComfyEngineSnapshot s, string id) =>
        ComfyMediaOptimizer.BuildCandidates(s).First(c => c.Id == id).Plan.Key;

    private FakeHarness Scripted(Action<FakeHarness, Func<string, string>>? tweak = null)
    {
        var h = new FakeHarness();
        string K(string id) => Key(h.Snapshot, id);
        h.Script[K("legacy")] = (30, 10.0, 9000, 1, true);
        h.Script[K("planned-safe")] = (30, 9.9, 9000, 1, true);       // inside the 3% noise margin
        h.Script[K("planned-alt-memory")] = (30, 10.1, 9000, 1, true);
        h.Script[K("planned-fp16acc")] = (31, 9.0, 9100, 0.995, false);
        h.Script[K("planned-fp8")] = (31, 8.2, 8000, 0.990, false);
        h.Script[K("planned-fast")] = (31, 8.0, 8000, 0.970, false);   // fastest but the picture changed too much
        tweak?.Invoke(h, K);
        return h;
    }

    [Fact]
    public void Race_includes_the_other_memory_strategy_only_when_it_could_physically_fit()
    {
        var snap = new FakeHarness().Snapshot;
        var fits = ComfyMediaOptimizer.BuildCandidates(snap);
        Assert.Equal("legacy", fits[0].Id);
        string alt = fits.Single(c => c.Id == "planned-alt-memory").Plan.Key;
        Assert.Contains("--enable-dynamic-vram", alt);          // planner chose resident, so the alternative streams
        Assert.DoesNotContain("--gpu-only", alt);

        var tooBig = snap with { Footprint = new ComfyModelFootprint(20L << 30, 8L << 30, 0, 1024, 1024) };
        Assert.DoesNotContain(ComfyMediaOptimizer.BuildCandidates(tooBig), c => c.Id == "planned-alt-memory");
        Assert.True(ComfyMediaOptimizer.BuildCandidates(snap).Count <= ComfyMediaOptimizer.MaximumCandidates);
    }

    [Fact]
    public async Task Fastest_equivalent_candidate_wins_and_non_equivalent_is_refused()
    {
        FakeHarness h = Scripted();
        var (opt, store, hist) = Make(h);
        ComfyOptimizationRecord r = await opt.RunAsync(false, default);

        Assert.Equal("improved", r.Outcome);
        Assert.Equal("planned-fp8", r.ChosenId);
        Assert.Contains("--fast", r.ChosenArguments);
        Assert.Equal("not_equivalent", r.Candidates.Single(c => c.Id == "planned-fast").Status);
        Assert.Contains("measured locally", r.Summary);
        Assert.Equal("measured_locally", r.Provenance);
        Assert.Equal(r.ChosenId, store.Find(h.Snapshot.Fingerprint)!.ChosenId);
        LocalBenchmarkEntry adopted = hist.List().Single(e => e.LaunchPlan.Contains("[adopted]"));
        Assert.Equal(8200, adopted.WarmMs!.Value, 1);
        Assert.Equal(31000, adopted.LoadMs!.Value, 1);
        Assert.Equal("measured_locally", adopted.Provenance);
    }

    [Fact]
    public async Task Gaming_interruption_at_the_final_candidate_cannot_promote_an_earlier_winner()
    {
        FakeHarness h = Scripted();
        string final = Key(h.Snapshot, "planned-fast");
        h.OnRun = arguments => string.Join(' ', arguments) == final
            // The marker can already be clear again by the time the interrupted
            // calibration reports its owned child stop.
            ? Task.FromException(new UnavailableDuringGamingException("Gaming Mode interrupted the candidate."))
            : Task.CompletedTask;
        var (optimizer, store, history) = Make(h);

        ComfyOptimizationRecord result = await optimizer.RunAsync(false, default);

        Assert.Contains(Key(h.Snapshot, "planned-fp8"), h.Runs);
        Assert.Equal(final, h.Runs[^1]);
        Assert.Equal("deferred", result.Outcome);
        Assert.Null(store.Find(h.Snapshot.Fingerprint));
        Assert.Empty(history.List());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_equal_warm_time_keeps_the_earlier_candidate_without_using_diagnostic_vram(bool unknown)
    {
        FakeHarness h = Scripted((fixture, key) =>
        {
            fixture.Script[key("planned-fp16acc")] = (31, 8.2, 9000, 0.995, false);
            if (unknown)
                fixture.TransformRun = (route, run) => route == key("planned-fp8") ? run with { PeakVramBytes = null } : run;
        });
        var (optimizer, _, history) = Make(h);

        ComfyOptimizationRecord result = await optimizer.RunAsync(false, default);

        Assert.Equal("planned-fp16acc", result.ChosenId);
        var other = Assert.Single(result.Candidates, row => row.Id == "planned-fp8");
        Assert.Equal(unknown ? (long?)null : 8000L << 20, other.PeakVramBytes);
        Assert.Equal(unknown ? (long?)null : 8000L << 20,
            Assert.Single(history.List(), row => row.LaunchPlan.StartsWith("planned-fp8", StringComparison.Ordinal))
                .PeakMemoryBytes);
    }

    [Fact]
    public async Task Input_hashing_only_runs_by_request_and_is_saved_only_with_calibration()
    {
        var target = ComfyCalibrationInputLeaseTests.FixtureAt(_dir);
        FakeHarness h = Scripted();
        h.CaptureInputs = async ct => await ComfyCalibrationInputLease.OpenAsync(target, ct);
        var (opt, store, hist) = Make(h);

        ComfyOptimizationRecord regular = await opt.RunAsync(true, default);
        Assert.Null(regular.InputReceipt);
        Assert.Equal(0, h.InputCaptures);
        Assert.All(hist.List(), row => Assert.Null(row.CalibrationInputsObserved));

        ComfyOptimizationRecord verified = await opt.RunAsync(true, default, verifyInputs: true);
        Assert.Equal("improved", verified.Outcome);
        Assert.Equal(1, h.InputCaptures);
        Assert.Equal(3, verified.InputReceipt!.Files.Count);
        Assert.Equal(verified.InputReceipt.GraphSha256, store.Find(h.Snapshot.Fingerprint)!.InputReceipt!.GraphSha256);
        Assert.Equal("done", opt.Status.Phase);
        Assert.Contains("SHA-256 receipt saved", opt.Status.Message, StringComparison.Ordinal);
        var measuredWithInputs = hist.List().Where(row => row.CalibrationInputsObserved is not null).ToArray();
        Assert.NotEmpty(measuredWithInputs);
        Assert.All(measuredWithInputs, row =>
        {
            Assert.Equal(verified.InputReceipt.GraphSha256.ToLowerInvariant(), row.CalibrationInputsObserved!.GraphSha256);
            Assert.Equal(3, row.CalibrationInputsObserved.Files.Count);
            Assert.Equal("comfy-calibration:" + ComfyMediaOptimizer.TimingWorkloadId, row.Workload);
            Assert.True(row.LoadMs is > 0 && row.WarmMs is > 0);
        });

        await opt.RunAsync(true, default); // Replaces the latest optimization record, not earlier measurements.
        Assert.Null(store.Find(h.Snapshot.Fingerprint)!.InputReceipt);
        Assert.Equal(measuredWithInputs.Select(row => row.Id), hist.List()
            .Where(row => row.CalibrationInputsObserved is not null).Select(row => row.Id));
    }

    [Fact]
    public async Task A_competing_request_cannot_erase_the_active_or_finished_calibration_status()
    {
        FakeHarness h = Scripted();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnRun = _ => { entered.TrySetResult(); return proceed.Task; };
        var (opt, _, _) = Make(h);
        Task<ComfyOptimizationRecord> original = opt.RunAsync(true, default);

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("racing", opt.Status.Phase);
            Assert.Equal("deferred", (await opt.RunAsync(true, default)).Outcome);
            Assert.Equal("racing", opt.Status.Phase);
        }
        finally { proceed.TrySetResult(); }

        ComfyOptimizationRecord result = await original.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("done", opt.Status.Phase);
        Assert.Equal(result.Summary, opt.Status.Message);
    }

    [Fact]
    public async Task A_second_manual_submission_does_not_cancel_the_running_job()
    {
        FakeHarness h = Scripted();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.OnRun = _ => { entered.TrySetResult(); return proceed.Task; };
        var store = new ComfyOptimizationStore(_dir);
        var history = new LocalBenchmarkHistoryStore(_dir);
        var opt = new ComfyMediaOptimizer(h, store, history, () => _now,
            onFinished: () => { finished.TrySetResult(); return Task.CompletedTask; });

        Assert.True(MediaOptimizationRun.TryStart(opt, force: true));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(MediaOptimizationRun.TryStart(opt, force: true));
        }
        finally { proceed.TrySetResult(); }

        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("done", opt.Status.Phase);
        Assert.NotEmpty(store.List());
    }

    [Fact]
    public async Task Requested_but_unavailable_file_receipt_stops_before_a_gpu_candidate()
    {
        FakeHarness h = Scripted();
        var (opt, store, hist) = Make(h);
        ComfyOptimizationRecord result = await opt.RunAsync(true, default, verifyInputs: true);
        Assert.Equal("deferred", result.Outcome);
        Assert.Empty(h.Runs);
        Assert.Empty(store.List());
        Assert.Empty(hist.List());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Target_drift_abandons_all_results_and_never_adopts_flags(bool afterComparison)
    {
        FakeHarness h = Scripted();
        h.OnRun = _ => h.Runs.Count == 2 && !afterComparison
            ? Task.FromException(new ComfyCalibrationTargetChangedException()) : Task.CompletedTask;
        if (afterComparison)
            h.OnConfirm = _ => throw new ComfyCalibrationTargetChangedException();
        var (opt, store, hist) = Make(h);

        ComfyOptimizationRecord r = await opt.RunAsync(false, default);

        Assert.Equal("deferred", r.Outcome);
        Assert.Empty(r.ChosenArguments);
        Assert.Empty(store.List());
        Assert.Empty(hist.List());
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("wrong-seed")]
    [InlineData("zero-time")]
    [InlineData("non-finite")]
    [InlineData("startup-missing")]
    [InlineData("bad-similarity")]
    public async Task Incomplete_or_invalid_observations_do_not_win_or_enter_benchmark_history(string defect)
    {
        FakeHarness h = Scripted();
        string key = Key(h.Snapshot, "planned-fp8");
        h.Script[key] = (30, 2, 8000, defect == "bad-similarity" ? double.NaN : 0.999, false);
        h.TransformRun = (route, run) =>
        {
            if (route != key) return run;
            var samples = run.Samples.ToArray();
            switch (defect)
            {
                case "partial": return run with { Samples = samples[..^1] };
                case "wrong-seed": samples[1] = samples[1] with { Seed = samples[0].Seed }; break;
                case "zero-time": samples[1] = samples[1] with { Seconds = 0 }; break;
                case "non-finite": samples[1] = samples[1] with { Seconds = double.PositiveInfinity }; break;
                case "startup-missing": return run with { StartupSeconds = samples[0].Seconds + 1 };
            }
            return run with { Samples = samples };
        };
        var (opt, _, hist) = Make(h);

        ComfyOptimizationRecord r = await opt.RunAsync(false, default);

        Assert.Equal("planned-fp16acc", r.ChosenId);
        Assert.Equal("failed", r.Candidates.Single(c => c.Id == "planned-fp8").Status);
        Assert.DoesNotContain(hist.List(), e => e.LaunchPlan.StartsWith("planned-fp8", StringComparison.Ordinal));
        Assert.DoesNotContain(hist.List(), e => e.LaunchPlan.StartsWith("planned-fast", StringComparison.Ordinal));
        Assert.All(hist.List(), e => Assert.Equal("comfy-calibration:" + ComfyMediaOptimizer.TimingWorkloadId, e.Workload));
    }

    [Fact]
    public void The_old_startup_blind_record_remains_in_history_but_cannot_supply_launch_flags()
    {
        var (_, store, _) = Make(new FakeHarness());
        store.Save(new ComfyOptimizationRecord
        {
            StackKey = "stack", Fingerprint = "old", Outcome = "improved", CompletedUtc = _now,
            ChosenArguments = ["--lowvram"]
        });

        Assert.Single(store.List());
        Assert.Null(store.FindForStack("stack"));
        Assert.Equal("balanced-default", ComfyLaunchArguments.Resolve(store, "stack", null).Source);
    }

    [Fact]
    public async Task Gains_inside_the_noise_margin_keep_the_defaults()
    {
        FakeHarness h = Scripted((hh, K) =>
        {
            hh.Script[K("planned-fp16acc")] = (30, 9.8, 9000, 1, true);
            hh.Script[K("planned-fp8")] = (30, 9.9, 9000, 1, true);
            hh.Script[K("planned-fast")] = (30, 9.75, 9000, 1, true);
        });
        var (opt, store, _) = Make(h);
        ComfyOptimizationRecord r = await opt.RunAsync(false, default);
        Assert.Equal("no_improvement", r.Outcome);
        Assert.Equal("legacy", r.ChosenId);
        Assert.Null(store.FindForStack(h.Snapshot.StackKey)); // not "improved": launch keeps the defaults
    }

    [Fact]
    public async Task A_candidate_that_wins_warm_but_costs_a_much_slower_cold_start_is_rejected()
    {
        FakeHarness h = Scripted((hh, K) => hh.Script[K("planned-fp8")] = (45, 8.0, 8000, 0.99, false));
        var (opt, _, _) = Make(h);
        ComfyOptimizationRecord r = await opt.RunAsync(false, default);
        Assert.NotEqual("planned-fp8", r.ChosenId);
        Assert.Contains("cold", r.Candidates.Single(c => c.Id == "planned-fp8").Detail);
    }

    [Fact]
    public async Task A_failing_candidate_is_recorded_and_the_race_continues()
    {
        FakeHarness h = Scripted((hh, K) => hh.Script.Remove(K("planned-fp16acc")));
        var (opt, _, _) = Make(h);
        ComfyOptimizationRecord r = await opt.RunAsync(false, default);
        Assert.Equal("failed", r.Candidates.Single(c => c.Id == "planned-fp16acc").Status);
        Assert.Equal("improved", r.Outcome);
    }

    [Fact]
    public async Task Failing_baseline_changes_nothing_and_stores_no_launch_override()
    {
        FakeHarness h = Scripted((hh, K) => hh.Script.Remove(K("legacy")));
        var (opt, store, _) = Make(h);
        ComfyOptimizationRecord r = await opt.RunAsync(false, default);
        Assert.Equal("failed", r.Outcome);
        Assert.Null(store.FindForStack(h.Snapshot.StackKey));
        Assert.Single(h.Runs); // the rest of the candidates were not even started
    }

    [Fact]
    public async Task Gaming_mode_defers_before_and_during_the_race()
    {
        FakeHarness h = Scripted();
        h.Gaming = true;
        var (opt, store, _) = Make(h);
        Assert.Equal("deferred", (await opt.RunAsync(false, default)).Outcome);
        Assert.Empty(h.Runs);

        h.Gaming = false;
        h.OnRun = _ => { h.Gaming = true; return Task.CompletedTask; };
        ComfyOptimizationRecord r = await opt.RunAsync(false, default);
        Assert.Equal("deferred", r.Outcome);
        Assert.Single(h.Runs);
        Assert.Empty(store.List());
    }

    [Fact]
    public async Task Cancellation_stops_the_race_and_persists_nothing()
    {
        FakeHarness h = Scripted();
        using var cts = new CancellationTokenSource();
        h.OnRun = _ => { cts.Cancel(); return Task.CompletedTask; };
        var (opt, store, _) = Make(h);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opt.RunAsync(false, cts.Token));
        Assert.Empty(store.List());
        Assert.Equal("cancelled", opt.Status.Phase);
    }

    [Fact]
    public async Task CPU_only_torch_is_reported_not_tuned()
    {
        FakeHarness h = Scripted();
        h.Snapshot = h.Snapshot with { Env = new ComfyEnvironmentFacts(false, false, false, false) };
        var (opt, _, _) = Make(h);
        ComfyOptimizationRecord r = await opt.RunAsync(false, default);
        Assert.Equal("not_applicable", r.Outcome);
        Assert.Contains("CPU", r.Summary);
        Assert.Empty(h.Runs);
    }

    [Fact]
    public async Task Existing_result_for_the_same_fingerprint_is_not_remeasured_unless_forced()
    {
        FakeHarness h = Scripted();
        var (opt, _, _) = Make(h);
        await opt.RunAsync(false, default);
        int runs = h.Runs.Count;
        await opt.RunAsync(false, default);
        Assert.Equal(runs, h.Runs.Count);
        await opt.RunAsync(true, default);
        Assert.True(h.Runs.Count > runs);
    }

    [Fact]
    public async Task A_new_comfyui_version_or_model_invalidates_the_stored_result()
    {
        FakeHarness h = Scripted();
        var (opt, store, _) = Make(h);
        await opt.RunAsync(false, default);
        Assert.NotNull(store.FindForStack(h.Snapshot.StackKey));
        ComfyEngineSnapshot upgraded = h.Snapshot with { ComfyVersion = "0.38.0" };
        Assert.Null(store.FindForStack(upgraded.StackKey));
        Assert.Null(store.Find(h.Snapshot with { ModelId = "other" } is { } m ? m.Fingerprint : ""));
    }

    [Fact]
    public async Task Idle_tick_runs_only_when_enabled_idle_not_gaming_and_unmeasured()
    {
        FakeHarness h = Scripted();
        var (opt, _, _) = Make(h);
        Assert.Null(await opt.TickAsync(false, default));
        h.Busy = true;
        Assert.Null(await opt.TickAsync(true, default));
        h.Busy = false; h.Gaming = true;
        Assert.Null(await opt.TickAsync(true, default));
        Assert.Empty(h.Runs);
        h.Gaming = false;
        Assert.NotNull(await opt.TickAsync(true, default));
        int runs = h.Runs.Count;
        Assert.Null(await opt.TickAsync(true, default)); // already measured for this fingerprint
        Assert.Equal(runs, h.Runs.Count);
    }

    [Fact]
    public async Task Idle_tick_backs_off_for_a_day_after_a_failure()
    {
        FakeHarness h = Scripted((hh, K) => hh.Script.Remove(K("legacy")));
        var (opt, _, _) = Make(h);
        Assert.Equal("failed", (await opt.TickAsync(true, default))!.Outcome);
        int runs = h.Runs.Count;
        Assert.Null(await opt.TickAsync(true, default));
        Assert.Equal(runs, h.Runs.Count);
        _now = _now.AddHours(25);
        Assert.NotNull(await opt.TickAsync(true, default));
    }

    // ---- launch resolution ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Launch_uses_measured_flags_only_while_the_installed_comfyui_still_supports_them()
    {
        FakeHarness h = Scripted();
        var (opt, store, _) = Make(h);
        await opt.RunAsync(false, default);

        var ok = ComfyLaunchArguments.Resolve(store, h.Snapshot.StackKey, Caps);
        Assert.Equal("measured", ok.Source);
        Assert.Contains("--fast", ok.Arguments);

        var downgraded = ComfyLaunchArguments.Resolve(store, h.Snapshot.StackKey, ComfyHelpParser.Parse("--reserve-vram X"));
        Assert.Equal("default", downgraded.Source);
        Assert.Equal(ComfyLaunchArguments.Legacy, downgraded.Arguments);

        var unmeasured = ComfyLaunchArguments.Resolve(store, "other-stack", Caps);
        Assert.Equal("balanced-default", unmeasured.Source);
        Assert.Equal(ComfyLaunchArguments.Balanced, unmeasured.Arguments);
        Assert.Null(unmeasured.Fingerprint);
        Assert.Equal("default", ComfyLaunchArguments.Resolve(store, "other-stack", ComfyHelpParser.Parse("--reserve-vram X --enable-dynamic-vram")).Source);
        Assert.Equal("default", ComfyLaunchArguments.Resolve(store, null, null).Source);
    }

    [Fact]
    public void Balanced_default_keeps_the_measured_streaming_strategy_and_never_forces_resident_placement()
    {
        Assert.Equal(ComfyLaunchArguments.Legacy.Concat(new[] { "--cuda-malloc" }), ComfyLaunchArguments.Balanced);
        Assert.DoesNotContain("--highvram", ComfyLaunchArguments.Balanced);
        Assert.DoesNotContain("--gpu-only", ComfyLaunchArguments.Balanced);
        Assert.DoesNotContain("--disable-dynamic-vram", ComfyLaunchArguments.Balanced);
        Assert.DoesNotContain("--fast", ComfyLaunchArguments.Balanced);
    }

    [Fact]
    public void Resident_placement_is_never_planned_unless_the_whole_graph_fits_with_margin()
    {
        // Z-Image bf16 (12.3 GB unet + 8.0 GB Qwen text encoder + VAE) on a 16 GB card: measured --gpu-only ~965 s/image.
        var bf16 = new ComfyModelFootprint(12_309_866_400, 8_044_982_048, 335_304_388, 1024, 1024);
        foreach (var tier in new[] { ComfyPlanTier.Safe, ComfyPlanTier.Aggressive })
        {
            var p = ComfyLaunchPlanner.Plan(Blackwell16(), bf16, Cuda, Caps, tier);
            Assert.DoesNotContain("--gpu-only", p.Arguments);
            Assert.DoesNotContain("--highvram", p.Arguments);
            Assert.DoesNotContain("--disable-dynamic-vram", p.Arguments);
            Assert.Contains("--enable-dynamic-vram", p.Arguments);
        }

        // Exactly weights + activations + 1.5 GiB spare is not enough; weights + activations + margin is.
        long reserve = ComfyLaunchPlanner.ActivationReserveBytes(new ComfyModelFootprint(1, 0, 0, 1024, 1024));
        long weights = 6L << 30;
        var m = new ComfyModelFootprint(weights, 0, 0, 1024, 1024);
        var tight = ComfyLaunchPlanner.Plan(Blackwell16(weights + reserve + (3L << 29)), m, Cuda, Caps, ComfyPlanTier.Safe);
        Assert.DoesNotContain("--highvram", tight.Arguments);
        Assert.Contains("--enable-dynamic-vram", tight.Arguments);
        var roomy = ComfyLaunchPlanner.Plan(Blackwell16(weights + reserve + ComfyLaunchPlanner.ResidentMarginBytes), m, Cuda, Caps, ComfyPlanTier.Safe);
        Assert.Contains("--disable-dynamic-vram", roomy.Arguments);
        Assert.Contains("--highvram", roomy.Arguments);
        Assert.DoesNotContain("--gpu-only", roomy.Arguments); // gpu-only needs 3 GiB spare
    }

    [Fact]
    public void Fast_video_preset_is_a_few_step_cfg1_variant_of_the_default_graph_with_the_same_node_ids()
    {
        string dir = Path.GetDirectoryName(typeof(ConfigAssets).Assembly.Location)!;
        string asm = typeof(ConfigAssets).Assembly.GetManifestResourceNames().Single(n => n.EndsWith("wan-video-fast-api.json", StringComparison.Ordinal));
        using var st = typeof(ConfigAssets).Assembly.GetManifestResourceStream(asm)!;
        var fast = System.Text.Json.Nodes.JsonNode.Parse(st)!["prompt"]!.AsObject();
        string smokeName = typeof(ConfigAssets).Assembly.GetManifestResourceNames().Single(n => n.EndsWith("wan-video-smoke-api.json", StringComparison.Ordinal));
        using var st2 = typeof(ConfigAssets).Assembly.GetManifestResourceStream(smokeName)!;
        var smoke = System.Text.Json.Nodes.JsonNode.Parse(st2)!["prompt"]!.AsObject();
        Assert.Equal(smoke.Select(k => k.Key).OrderBy(x => x), fast.Select(k => k.Key).OrderBy(x => x));
        var k8 = fast["8"]!["inputs"]!;
        Assert.Equal(4, (int)k8["steps"]!);
        Assert.Equal(1.0, (double)k8["cfg"]!);
        Assert.Equal("KSampler", (string)fast["8"]!["class_type"]!);
        Assert.Contains("FastWan", (string)fast["1"]!["inputs"]!["unet_name"]!);
        Assert.Contains("wan-video-fast-api.json", ConfigAssets.FileNames);
        Assert.Equal(20, (int)smoke["8"]!["inputs"]!["steps"]!); // the quality default is untouched
        Assert.False(string.IsNullOrEmpty(dir));
    }

    [Fact]
    public async Task A_failed_launch_with_measured_flags_reverts_to_defaults()
    {
        FakeHarness h = Scripted();
        var (opt, store, _) = Make(h);
        await opt.RunAsync(false, default);
        string fp = ComfyLaunchArguments.Resolve(store, h.Snapshot.StackKey, Caps).Fingerprint!;
        store.Invalidate(fp, "exited with code 1");
        Assert.Equal("balanced-default", ComfyLaunchArguments.Resolve(store, h.Snapshot.StackKey, Caps).Source);
    }

    // ---- automatic tuning right after a checkpoint download (visible state) -------------------------------------

    private static ModelTuningItemDto Only(ModelTuningTracker t) => Assert.Single(t.Snapshot().Items);

    [Fact]
    public async Task A_downloaded_checkpoint_is_queued_visibly_and_measured_after_the_short_grace()
    {
        FakeHarness h = Scripted();
        var (opt, _, _) = Make(h);
        var tuning = new ModelTuningTracker();
        opt.Tuning = tuning;

        opt.QueueCheckpoint("C:/models/z_image_turbo.safetensors", "z_image_turbo");
        Assert.Equal(ModelTuningStates.Queued, Only(tuning).State);
        Assert.Equal("media", Only(tuning).Kind);

        Assert.Null(await opt.TickAsync(true, default));      // still inside the grace
        Assert.Empty(h.Runs);
        _now = _now.AddSeconds(25);
        Assert.NotNull(await opt.TickAsync(true, default));

        ModelTuningItemDto item = Only(tuning);
        Assert.Equal(ModelTuningStates.Applied, item.State);
        Assert.Equal(22, item.GainPercent!.Value, 1);          // warm 10.0 s -> 8.2 s
        Assert.Equal(0, opt.PendingCount);
        Assert.Equal("z_image_turbo", item.ModelLabel);
    }

    [Fact]
    public async Task A_queued_checkpoint_is_held_back_by_gaming_generation_and_battery_and_never_runs_then()
    {
        FakeHarness h = Scripted();
        var (opt, _, _) = Make(h);
        var tuning = new ModelTuningTracker();
        opt.Tuning = tuning;
        opt.QueueCheckpoint("C:/models/a.safetensors", "a");
        _now = _now.AddMinutes(1);

        h.Gaming = true;
        Assert.Null(await opt.TickAsync(true, default));
        Assert.Contains("Gaming", Only(tuning).Reason);
        h.Gaming = false; h.Busy = true;
        Assert.Null(await opt.TickAsync(true, default));
        Assert.Contains("busy", Only(tuning).Reason);
        h.Busy = false; opt.IsOnBattery = () => true;
        Assert.Null(await opt.TickAsync(true, default));
        Assert.Contains("battery", Only(tuning).Reason);

        Assert.Empty(h.Runs);
        Assert.Equal(ModelTuningStates.Queued, Only(tuning).State);
        Assert.Equal(1, opt.PendingCount);
    }

    [Fact]
    public async Task With_automatic_media_tuning_off_a_queued_checkpoint_is_skipped_not_left_waiting()
    {
        FakeHarness h = Scripted();
        var (opt, _, _) = Make(h);
        var tuning = new ModelTuningTracker();
        opt.Tuning = tuning;
        opt.QueueCheckpoint("C:/models/a.safetensors", "a");

        Assert.Null(await opt.TickAsync(false, default));

        Assert.Equal(ModelTuningStates.Skipped, Only(tuning).State);
        Assert.Contains("Settings", Only(tuning).Reason);
        Assert.Empty(h.Runs);
    }

    [Fact]
    public async Task Cancelling_a_running_media_tuning_stops_it_cleanly_and_reports_it()
    {
        FakeHarness h = Scripted();
        var (opt, _, _) = Make(h);
        var tuning = new ModelTuningTracker();
        opt.Tuning = tuning;
        h.OnRun = _ => { opt.CancelCurrent(); return Task.CompletedTask; };
        opt.QueueCheckpoint("C:/models/a.safetensors", "a");
        _now = _now.AddMinutes(1);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opt.TickAsync(true, default));

        Assert.Equal(ModelTuningStates.Skipped, Only(tuning).State);
        Assert.Equal("Cancelled by you", Only(tuning).Reason);
        Assert.Equal(0, opt.PendingCount);
    }

    [Fact]
    public async Task A_checkpoint_on_an_already_tuned_stack_is_reported_as_already_tuned()
    {
        FakeHarness h = Scripted();
        var (opt, _, _) = Make(h);
        await opt.RunAsync(false, default);
        var tuning = new ModelTuningTracker();
        opt.Tuning = tuning;
        opt.QueueCheckpoint("C:/models/b.safetensors", "b");
        _now = _now.AddMinutes(1);
        int runs = h.Runs.Count;

        Assert.Null(await opt.TickAsync(true, default));

        Assert.Equal(ModelTuningStates.Skipped, Only(tuning).State);
        Assert.Contains("Already tuned", Only(tuning).Reason);
        Assert.Equal(runs, h.Runs.Count);
    }

    [Fact]
    public async Task A_measurement_without_a_faster_flag_set_is_reported_as_no_faster_profile()
    {
        FakeHarness h = Scripted((hh, K) =>
        {
            hh.Script[K("planned-fp16acc")] = (30, 9.9, 9000, 1, true);
            hh.Script[K("planned-fp8")] = (30, 9.9, 9000, 1, true);
            hh.Script[K("planned-fast")] = (30, 9.9, 9000, 1, true);
        });
        var (opt, _, _) = Make(h);
        var tuning = new ModelTuningTracker();
        opt.Tuning = tuning;
        opt.QueueCheckpoint("C:/models/a.safetensors", "a");
        _now = _now.AddMinutes(1);

        await opt.TickAsync(true, default);

        Assert.Equal(ModelTuningStates.Skipped, Only(tuning).State);
        Assert.StartsWith("Already optimal for this PC (measured", Only(tuning).Reason);
        Assert.NotEmpty(Only(tuning).Suggestions);
    }
}
