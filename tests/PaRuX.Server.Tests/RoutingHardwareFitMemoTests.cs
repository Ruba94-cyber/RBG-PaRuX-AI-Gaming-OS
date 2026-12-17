using System.Diagnostics;
using PaRuX.Server;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RoutingHardwareFitMemoTests
{
    private static readonly RoutingHardwareFitMemoKey Key = new("candidate.gguf", 100, 1, true, 2, 3);

    [Fact]
    public void Expiry_is_strictly_monotonic_and_exactly_thirty_seconds()
    {
        long captured = Stopwatch.Frequency;
        long now = captured;
        var memo = new RoutingHardwareFitMemo(() => now);
        var scope = memo.Capture();
        HardwareFitEstimate fit = new(true, 512, 1024);
        memo.Complete(scope, Key, memo.BeginProbe(), fit);

        now = captured - 1;
        Assert.False(memo.TryGet(scope, Key, out _));

        now = captured + 30 * Stopwatch.Frequency - Math.Max(1, Stopwatch.Frequency / 100);
        Assert.True(memo.TryGet(scope, Key, out var reused));
        Assert.Same(fit, reused);

        now = captured + 30 * Stopwatch.Frequency;
        Assert.False(memo.TryGet(scope, Key, out _));
    }

    [Fact]
    public void Retired_scope_cannot_overwrite_the_post_reclaim_estimate()
    {
        var memo = new RoutingHardwareFitMemo();
        var retired = memo.Capture();
        HardwareFitEstimate low = new(false, 1024, 512);
        memo.Complete(retired, Key, memo.BeginProbe(), low);
        memo.Invalidate();

        var current = memo.Capture();
        Assert.False(memo.IsCurrent(retired));
        Assert.False(memo.TryGet(retired, Key, out _));
        Assert.False(memo.TryGet(current, Key, out _));

        HardwareFitEstimate recovered = new(true, 1024, 2048);
        memo.Complete(current, Key, memo.BeginProbe(), recovered);
        memo.Complete(retired, Key, memo.BeginProbe(), low);

        Assert.True(memo.TryGet(current, Key, out var reused));
        Assert.Same(recovered, reused);
    }

    [Fact]
    public async Task Invalidation_while_publishing_cannot_repopulate_the_new_generation()
    {
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        var memo = new RoutingHardwareFitMemo(() =>
        {
            if (Interlocked.Increment(ref reads) == 2)
            {
                publishing.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            }
            return Stopwatch.GetTimestamp();
        });
        var retired = memo.Capture();
        var probe = memo.BeginProbe();
        Task write = Task.Run(() => memo.Complete(retired, Key, probe, new(false, 1024, 512)));

        try
        {
            await publishing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            memo.Invalidate();
        }
        finally
        {
            release.TrySetResult();
            await write;
        }

        Assert.False(memo.TryGet(memo.Capture(), Key, out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_late_positive_cannot_overwrite_or_return_over_a_newer_negative_or_unknown(bool unknown)
    {
        long now = Stopwatch.Frequency;
        var memo = new RoutingHardwareFitMemo(() => now);
        var scope = memo.Capture();
        var older = memo.BeginProbe();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<HardwareFitEstimate?> FinishOlder()
        {
            await release.Task;
            return memo.Complete(scope, Key, older, new(true, 512, 1024));
        }
        Task<HardwareFitEstimate?> pending = FinishOlder();
        var newer = memo.BeginProbe(); // Same clock tick, deliberately distinct observation.
        HardwareFitEstimate? expected = unknown ? null : new(false, 1024, 0);
        memo.Complete(scope, Key, newer, expected);
        release.SetResult();
        Assert.Equal(expected, await pending);
        Assert.True(memo.TryGet(scope, Key, out var cached));
        Assert.Equal(expected, cached);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(30)]
    [InlineData(45)]
    public void Overdue_or_backward_probe_cannot_gain_a_fresh_window(int seconds)
    {
        long now = Stopwatch.Frequency * 50L;
        var memo = new RoutingHardwareFitMemo(() => now);
        var scope = memo.Capture();
        var probe = memo.BeginProbe();
        now += Stopwatch.Frequency * seconds;
        Assert.Null(memo.Complete(scope, Key, probe, new(true, 512, 1024)));
        Assert.False(memo.TryGet(scope, Key, out _));
    }

    [Fact]
    public void Capacity_does_not_evict_a_fresh_result_that_protects_a_key_from_older_probes()
    {
        long now = Stopwatch.Frequency * 50L;
        var memo = new RoutingHardwareFitMemo(() => now);
        var scope = memo.Capture();
        var old = memo.BeginProbe();
        now += Stopwatch.Frequency;
        HardwareFitEstimate current = new(false, 1024, 0);
        memo.Complete(scope, Key, memo.BeginProbe(), current);
        for (int i = 0; i < 260; i++)
            memo.Complete(scope, Key with { LastWriteUtcTicks = i + 2 }, memo.BeginProbe(), current);
        Assert.Equal(256, scope.Entries.Count);
        Assert.Same(current, memo.Complete(scope, Key, old, new(true, 0, 1024)));
        now += Stopwatch.Frequency * 30L;
        Assert.Same(current, memo.Complete(scope, Key with { FileLength = 700 }, memo.BeginProbe(), current));
        Assert.Equal(1, scope.Entries.Count);
    }

    [Fact]
    public void Keys_preserve_file_runtime_stamp_and_profile_boundaries()
    {
        var memo = new RoutingHardwareFitMemo();
        var scope = memo.Capture();
        memo.Complete(scope, Key, memo.BeginProbe(), null);
        Assert.True(memo.TryGet(scope, Key, out var unavailable));
        Assert.Null(unavailable);
        foreach (var changed in new[]
        {
            Key with { NormalizedPath = "replacement.gguf" },
            Key with { FileLength = 200 },
            Key with { LastWriteUtcTicks = 10 },
            Key with { GpuDetected = false },
            Key with { RoutingInputsStamp = 20 },
            Key with { ExecutionProfileRevision = 30 }
        })
            Assert.False(memo.TryGet(scope, changed, out _));
    }
    private const long GiB = 1L << 30;

    private static RuntimeHardwareProfile Dedicated(string backend, string vendor, long luid, long gib) =>
        new RuntimeHardwareProfile(true, true, backend, vendor, "fixture GPU",
            gib * GiB, 16 * GiB, 32 * GiB, false, "dxgi") { SelectedDxgiLuid = luid };

    private static RoutingFitBudget Budget(RuntimeHardwareProfile hardware, long gib = 12) =>
        RoutingFitObservation.Capture(hardware, new SystemRamSnapshot(32UL << 30, 24UL << 30),
            new GpuInventoryStatus { Available = true, Source = "dxgi",
                Adapters = [new GpuAdapterStatus { DxgiLuid = hardware.SelectedDxgiLuid }] })
        .WithRamBudget(gib * GiB);

    [Theory]
    [InlineData("smaller-nvidia", true, 24)]
    [InlineData("same-capacity-nvidia-replacement", true, 28)]
    [InlineData("amd-to-uma", false, 8)]
    [InlineData("intel-to-uma", false, 8)]
    [InlineData("lower-ram-headroom", true, 20)]
    [InlineData("runtime-config", true, 28)]
    public void A_distinct_fit_basis_is_a_miss_even_with_the_same_legacy_gpu_flag(
        string change, bool heavyGpu, int newGiB)
    {
        RuntimeHardwareProfile hardware = change switch
        {
            "amd-to-uma" => Dedicated("text-vulkan", "amd", 101, 16),
            "intel-to-uma" => Dedicated("text-vulkan", "intel", 101, 16),
            _ => Dedicated("text-cuda", "nvidia", 101, 16)
        };
        RoutingFitBudget original = Budget(hardware);
        RoutingFitBudget current = change switch
        {
            "smaller-nvidia" => Budget(hardware with { DedicatedVideoMemoryBytes = 12 * GiB }),
            "same-capacity-nvidia-replacement" => Budget(hardware with { SelectedDxgiLuid = 102 }),
            "amd-to-uma" or "intel-to-uma" => Budget(hardware with
            {
                SharedMemoryPrimary = true, DedicatedVideoMemoryBytes = GiB, SharedSystemMemoryLimitBytes = 8 * GiB,
                SelectedDxgiLuid = 102
            }),
            "lower-ram-headroom" => Budget(hardware, gib: 4),
            _ => Budget(hardware with { Backend = "text-vulkan" })
        };
        Assert.True(original.Cacheable);
        Assert.True(current.Cacheable);
        Assert.Equal(28 * 1024d, original.CapacityMib);
        Assert.Equal(newGiB * 1024d, current.CapacityMib);

        var memo = new RoutingHardwareFitMemo();
        var scope = memo.Capture();
        var before = Key with { GpuDetected = heavyGpu, Budget = original };
        var fresh = before with { Budget = current };
        var fit = new HardwareFitEstimate(true, 26 * 1024d, original.CapacityMib);
        memo.Complete(scope, before, memo.BeginProbe(), fit);
        Assert.False(memo.TryGet(scope, fresh, out _));
        Assert.True(memo.TryGet(scope, before with { Budget = Budget(hardware) }, out var same));
        Assert.Same(fit, same);
    }

    [Theory]
    [InlineData("missing inventory")]
    [InlineData("missing RAM")]
    [InlineData("unknown adapter")]
    [InlineData("duplicate adapter")]
    public void Incomplete_observation_can_still_supply_an_estimate_but_is_not_cacheable(string reason)
    {
        var hardware = Dedicated("text-vulkan", "amd", 101, 16);
        if (reason == "unknown adapter") hardware = hardware with { SelectedDxgiLuid = null };
        GpuAdapterStatus found = new() { DxgiLuid = hardware.SelectedDxgiLuid };
        var inventory = new GpuInventoryStatus { Source = "dxgi", Available = reason != "missing inventory",
            Adapters = reason == "duplicate adapter" ? [found, found] : [found] };
        RoutingFitBudget budget = RoutingFitObservation.Capture(hardware,
            reason == "missing RAM" ? null : new SystemRamSnapshot(32UL << 30, 24UL << 30), inventory)
            .WithRamBudget(reason == "missing RAM" ? 0 : 12 * GiB);
        Assert.True(budget.CanEstimate);
        Assert.False(budget.Cacheable);
    }

    [Fact]
    public void Changing_ram_does_not_hide_the_current_estimate_when_the_cache_is_full()
    {
        var hardware = Dedicated("text-cuda", "nvidia", 101, 16);
        var memo = new RoutingHardwareFitMemo();
        var scope = memo.Capture();
        var protectedKey = Key with { Budget = Budget(hardware) };
        var protectedFit = new HardwareFitEstimate(true, 20 * 1024d, 28 * 1024d);
        memo.Complete(scope, protectedKey, memo.BeginProbe(), protectedFit);
        for (int i = 1; i < 256; i++)
            memo.Complete(scope, protectedKey with { LastWriteUtcTicks = i + 1 }, memo.BeginProbe(), protectedFit);

        var freshKey = protectedKey with { Budget = Budget(hardware, gib: 4) };
        var freshFit = new HardwareFitEstimate(false, 24 * 1024d, 20 * 1024d);
        Assert.Same(freshFit, memo.Complete(scope, freshKey, memo.BeginProbe(), freshFit));
        Assert.Equal(256, scope.Entries.Count);
        Assert.False(memo.TryGet(scope, freshKey, out _));
        Assert.True(memo.TryGet(scope, protectedKey, out var same));
        Assert.Same(protectedFit, same);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public void Edition_gate_refuses_only_a_captured_ordinary_fit_when_Corporate_is_now_active(
        bool captured, bool corporate, bool allowed)
    {
        RoutingFitObservation? observation = captured
            ? new(Dedicated("text-cuda", "nvidia", 101, 16), new SystemRamSnapshot(32UL << 30, 24UL << 30), true)
            : null;
        Assert.Equal(allowed, RoutingFitObservation.ModeAllows(observation, corporate));
    }

}
