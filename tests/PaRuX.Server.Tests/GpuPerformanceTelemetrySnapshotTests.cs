using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GpuPerformanceTelemetrySnapshotTests
{
    private const long Mib = 1024L * 1024;
    private const long Gib = 1024L * Mib;

    private static DateTime Now => new(2026, 9, 26, 12, 0, 0, DateTimeKind.Utc);

    private static GpuPerformanceTelemetryDto Nvidia(
        string name = "NVIDIA GeForce RTX 5080",
        int totalMib = 16384,
        int freeMib = 8192,
        DateTime? sampledUtc = null,
        int index = 0) => new()
    {
        Index = index,
        Name = name,
        MemoryTotalMib = totalMib,
        MemoryUsedMib = totalMib - freeMib,
        MemoryFreeMib = freeMib,
        SampledUtc = sampledUtc ?? Now
    };

    private static RuntimeHardwareProfile RtxProfile(long totalBytes = 16 * Gib) => new(
        GpuPresent: true,
        AcceleratorEligible: true,
        Backend: "text-cuda",
        Vendor: "nvidia",
        AdapterName: "NVIDIA GeForce RTX 5080",
        DedicatedVideoMemoryBytes: totalBytes,
        SharedSystemMemoryLimitBytes: 0,
        SystemRamBytes: 64 * Gib,
        SharedMemoryPrimary: false,
        InventorySource: "dxgi") { SelectedNvidiaNameUnique = true };

    [Fact]
    public void Telemetry_parser_reads_device_free_memory_in_both_driver_shapes()
    {
        List<GpuPerformanceTelemetryDto> rich = GpuPerformanceTelemetryService.ParseRows(
            "0, NVIDIA GeForce RTX 5080, 16384, 4096, 12288, 23, 48, 255, 2400, 12.0",
            hasComputeCapability: true, Now);
        List<GpuPerformanceTelemetryDto> common = GpuPerformanceTelemetryService.ParseRows(
            "0, NVIDIA GeForce RTX 5080, 16384, 4096, 12288, 23, 48, 255, 2400",
            hasComputeCapability: false, Now);

        Assert.Single(rich);
        Assert.Equal(12288, rich[0].MemoryFreeMib);
        Assert.Equal(12.0, rich[0].ComputeCapability);
        Assert.Single(common);
        Assert.Equal(12288, common[0].MemoryFreeMib);
        Assert.Null(common[0].ComputeCapability);
    }

    [Theory]
    [InlineData("-1, GPU", false)]
    [InlineData("+1, GPU", false)]
    [InlineData("1, ", false)]
    [InlineData("1, GPU, shifted", false)]
    [InlineData("1, GPU, shifted", true)]
    public void Malformed_identity_or_shifted_fields_do_not_produce_a_device(string identity, bool rich)
    {
        string suffix = rich ? ", 12.0" : "";
        Assert.Empty(GpuPerformanceTelemetryService.ParseRows(
            identity + ", 16384, 4096, 12288, 23, 48, 255, 2400" + suffix, rich, Now));
    }

    [Theory]
    [InlineData("16384, -1, 20000", 16384, null, null)]
    [InlineData("16384, 20000, 0", 16384, null, 0)]
    [InlineData("16384, 100, -1", 16384, 100, null)]
    [InlineData("-1, N/A, 0", null, null, 0)]
    [InlineData("0, 0, N/A", null, 0, null)]
    [InlineData("16384, 4096, 10000", 16384, 4096, 10000)]
    public void Impossible_memory_fields_are_unknown_without_erasing_identity_or_valid_counters(
        string memory, int? total, int? used, int? free)
    {
        var device = Assert.Single(GpuPerformanceTelemetryService.ParseRows(
            "4, GPU, " + memory + ", 23, 48, 255, 2400", false, Now));

        Assert.Equal(4, device.Index);
        Assert.Equal("GPU", device.Name);
        Assert.Equal(total, device.MemoryTotalMib);
        Assert.Equal(used, device.MemoryUsedMib);
        Assert.Equal(free, device.MemoryFreeMib);
        Assert.Equal(Now, device.SampledUtc);
    }

    [Theory]
    [InlineData("amd", 0x1002u)]
    [InlineData("intel", 0x8086u)]
    public async Task A_consumer_cannot_replace_the_cached_adapter_reading(string vendor, uint vendorId)
    {
        var original = new GpuAdapterMemorySample(vendorId, 3, "Discrete fixture", 8 * Gib, 6 * Gib,
            1 * Gib, Now, Luid: 2, SystemDedicatedUsageBytes: 2 * Gib);
        var provider = new CachedGpuPerformanceTelemetrySnapshotProvider(
            _ => Task.FromResult(new List<GpuPerformanceTelemetryDto>()), () => Now,
            new RecordedAdapterSampler([original]));
        var status = Assert.IsType<GpuPerformanceTelemetrySnapshot>(await provider.GetSnapshotAsync(default));
        var entries = Assert.IsAssignableFrom<IList<GpuAdapterMemorySample>>(status.AdapterMemory);
        GpuAdapterMemorySample replacement = original with { CurrentUsageBytes = 0, SystemDedicatedUsageBytes = 0 };
        Assert.Throws<NotSupportedException>(() => entries[0] = replacement);

        var guard = Assert.IsType<GpuPerformanceTelemetrySnapshot>(
            await provider.GetLatestForResourceGuardAsync(default));
        Assert.Same(original, Assert.Single(guard.AdapterMemory!));
        RuntimeHardwareProfile hardware = RtxProfile(8 * Gib) with
        { Vendor = vendor, AdapterName = "Discrete fixture", SelectedDxgiLuid = 2, SelectedDxgiDeviceId = 3 };
        Assert.Equal(4 * Gib, RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(hardware, guard, Now));
    }

    private sealed class RecordedAdapterSampler(IReadOnlyList<GpuAdapterMemorySample> samples)
        : IGpuAdapterMemorySampler
    {
        public IReadOnlyList<GpuAdapterMemorySample> Sample() => samples;
    }

    [Fact]
    public async Task Snapshot_refresh_is_single_flight_cached_and_expires_quickly()
    {
        DateTime now = Now;
        int queries = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishQuery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new CachedGpuPerformanceTelemetrySnapshotProvider(async ct =>
        {
            Interlocked.Increment(ref queries);
            started.TrySetResult();
            await finishQuery.Task.WaitAsync(ct);
            return new List<GpuPerformanceTelemetryDto> { Nvidia(sampledUtc: now) };
        }, () => now);

        Task<GpuPerformanceTelemetrySnapshot?>[] concurrent = Enumerable.Range(0, 12)
            .Select(_ => provider.GetSnapshotAsync(CancellationToken.None)).ToArray();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        finishQuery.SetResult();
        GpuPerformanceTelemetrySnapshot?[] snapshots = await Task.WhenAll(concurrent);

        Assert.Equal(1, queries);
        Assert.All(snapshots, sample => Assert.NotNull(sample));
        Assert.Equal(1, (await provider.GetSnapshotAsync(CancellationToken.None))!.Devices.Count);
        Assert.Equal(1, queries);

        now += CachedGpuPerformanceTelemetrySnapshotProvider.CacheDuration + TimeSpan.FromMilliseconds(1);
        await provider.GetSnapshotAsync(CancellationToken.None);
        Assert.Equal(2, queries);
    }

    [Fact]
    public async Task Resource_guard_gets_no_wait_snapshot_while_a_refresh_runs_in_background()
    {
        int queries = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishQuery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new CachedGpuPerformanceTelemetrySnapshotProvider(async ct =>
        {
            Interlocked.Increment(ref queries);
            started.TrySetResult();
            await finishQuery.Task.WaitAsync(ct);
            return new List<GpuPerformanceTelemetryDto> { Nvidia() };
        }, () => Now);

        Task<GpuPerformanceTelemetrySnapshot?> immediate = provider.GetLatestForResourceGuardAsync(CancellationToken.None);
        Assert.True(immediate.IsCompleted);
        Assert.Null(await immediate);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        finishQuery.SetResult();

        GpuPerformanceTelemetrySnapshot? refreshed = await provider.GetSnapshotAsync(CancellationToken.None);
        Assert.NotNull(refreshed);
        Assert.Equal(1, queries);
    }

    [Fact]
    public async Task Candidate_discovery_obeys_cancellation_and_can_retry_after_an_interrupted_probe()
    {
        int probes = 0;
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverFinish = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new CachedCommandCandidateResolver(new[] { "nvidia-smi" }, async (_, ct) =>
        {
            if (Interlocked.Increment(ref probes) == 1)
            {
                probeStarted.TrySetResult();
                return await neverFinish.Task.WaitAsync(ct);
            }
            return "index\n";
        }, TimeSpan.FromSeconds(30));
        using var cancellation = new CancellationTokenSource();

        Task<string?> pending = resolver.ResolveAsync(cancellation.Token);
        await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal("nvidia-smi", await resolver.ResolveAsync(CancellationToken.None));
        Assert.Equal(2, probes);
    }

    [Fact]
    public async Task Missing_candidate_is_negatively_cached_briefly_then_retried()
    {
        DateTime now = Now;
        bool commandAvailable = false;
        int probes = 0;
        var resolver = new CachedCommandCandidateResolver(new[] { "nvidia-smi", "fallback" },
            (candidate, _) =>
            {
                Interlocked.Increment(ref probes);
                return Task.FromResult(commandAvailable && candidate == "nvidia-smi" ? "index\n" : null);
            }, TimeSpan.FromSeconds(30), () => now);

        Assert.Null(await resolver.ResolveAsync(CancellationToken.None));
        Assert.Null(await resolver.ResolveAsync(CancellationToken.None));
        Assert.Equal(2, probes);

        commandAvailable = true;
        now += TimeSpan.FromSeconds(30) + TimeSpan.FromMilliseconds(1);
        Assert.Equal("nvidia-smi", await resolver.ResolveAsync(CancellationToken.None));
        Assert.Equal(3, probes);
    }

    [Fact]
    public void Admission_matches_only_one_exact_selected_NVIDIA_adapter_and_never_uses_indices()
    {
        var sample = new GpuPerformanceTelemetrySnapshot(Now, new[]
        {
            Nvidia(freeMib: 4096, index: 7),
            Nvidia(name: "NVIDIA GeForce RTX 4090", totalMib: 24576, freeMib: 20000, index: 0)
        });

        long available = RuntimeGpuMemoryBudget.ResolveAvailableDedicatedGpuBytes(RtxProfile(), sample, Now);

        Assert.Equal(4 * Gib, available);
    }

    [Fact]
    public void Ambiguous_stale_invalid_or_wrong_device_samples_fail_closed()
    {
        Assert.Equal(0, RuntimeGpuMemoryBudget.ResolveAvailableDedicatedGpuBytes(
            RtxProfile(), new GpuPerformanceTelemetrySnapshot(Now, new[]
            {
                Nvidia(freeMib: 4096, index: 0), Nvidia(freeMib: 2048, index: 1)
            }), Now));

        Assert.Equal(0, RuntimeGpuMemoryBudget.ResolveAvailableDedicatedGpuBytes(
            RtxProfile(), new GpuPerformanceTelemetrySnapshot(Now - TimeSpan.FromSeconds(4),
                new[] { Nvidia(sampledUtc: Now - TimeSpan.FromSeconds(4)) }), Now));

        Assert.Equal(0, RuntimeGpuMemoryBudget.ResolveAvailableDedicatedGpuBytes(
            RtxProfile(), new GpuPerformanceTelemetrySnapshot(Now, new[] { Nvidia(freeMib: 17000) }), Now));

        RuntimeHardwareProfile amdDiscrete = RtxProfile() with { Vendor = "amd", AdapterName = "AMD Radeon" };
        Assert.Equal(0, RuntimeGpuMemoryBudget.ResolveAvailableDedicatedGpuBytes(
            amdDiscrete, new GpuPerformanceTelemetrySnapshot(Now, new[] { Nvidia() }), Now));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1940, 1940)]
    [InlineData(9000, null)]
    [InlineData(null, null)]
    public void Nvidia_used_is_reported_directly_not_inferred_from_free(int? used, int? expectedMiB)
    {
        RuntimeHardwareProfile hardware = RtxProfile();
        var gpu = Nvidia(freeMib: 8192);
        gpu.MemoryUsedMib = used;
        var sample = new GpuPerformanceTelemetrySnapshot(Now, new[] { gpu });

        Assert.Equal(8 * Gib, RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(hardware, sample, Now, out long? observed));
        Assert.Equal((long?)expectedMiB * Mib, observed);
        Assert.Equal(8 * Gib, RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(hardware with
        { SelectedNvidiaNameUnique = false }, sample, Now, out observed));
        Assert.Null(observed);
        Assert.Equal(8 * Gib, RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(hardware with
        { Vendor = "nvidia-legacy", AdapterName = null }, sample, Now, out observed));
        Assert.Null(observed);
    }

    [Fact]
    public void Same_name_DXGI_adapters_never_supply_the_usage_observation_witness()
    {
        var runtime = new RuntimeManagerStatus { Backends = [new RuntimeBackendStatus { Backend = "text-cuda", Installed = true }] };
        var inventory = new GpuInventoryStatus { Available = true, Source = "dxgi", Adapters =
            [new GpuAdapterStatus { Name = "Fixture GPU", VendorId = 0x10de, DedicatedVideoMemoryBytes = 16 * Gib }] };
        Assert.True(RuntimeHardwareProfileResolver.ResolveForDedicatedVramStatus(runtime, inventory, systemRamBytes: 32 * Gib).SelectedNvidiaNameUnique);
        inventory.Adapters.Add(new GpuAdapterStatus
        {
            Name = "  fixture   gpu ", VendorId = 0x10de, DedicatedVideoMemoryBytes = 8 * Gib
        });
        Assert.False(RuntimeHardwareProfileResolver.ResolveForDedicatedVramStatus(runtime, inventory, systemRamBytes: 32 * Gib).SelectedNvidiaNameUnique);
        inventory.Adapters.RemoveAt(1);
        inventory.Error = "fixture incomplete";
        Assert.False(RuntimeHardwareProfileResolver.ResolveForDedicatedVramStatus(runtime, inventory, systemRamBytes: 32 * Gib).SelectedNvidiaNameUnique);
    }

    [Theory]
    [InlineData(false, 0, true)]
    [InlineData(false, 16, true)]
    [InlineData(true, 16, true)]
    [InlineData(false, 16, false)]
    [InlineData(true, 16, false)]
    public void One_nvidia_cli_row_cannot_supply_headroom_when_the_observed_dxgi_label_collides(
        bool reportingStatus, int otherGib, bool sameLabel)
    {
        var runtime = new RuntimeManagerStatus { Backends = [new RuntimeBackendStatus { Backend = "text-cuda", Installed = true }] };
        var inventory = new GpuInventoryStatus
        {
            Available = true, Source = "dxgi",
            Adapters =
            [
                new GpuAdapterStatus { Name = "Fixture GPU", VendorId = 0x10de, DedicatedVideoMemoryBytes = 16 * Gib, DxgiLuid = 11 },
                new GpuAdapterStatus { Name = sameLabel ? "  fixture   gpu " : "Other GPU", VendorId = 0x10de,
                    DedicatedVideoMemoryBytes = otherGib * Gib, DxgiLuid = 22 }
            ]
        };
        var hardware = reportingStatus
            ? RuntimeHardwareProfileResolver.ResolveForDedicatedVramStatus(runtime, inventory, 32 * Gib)
            : RuntimeHardwareProfileResolver.Resolve(runtime, inventory, 32 * Gib);
        var telemetry = new GpuPerformanceTelemetrySnapshot(Now, [Nvidia(name: "Fixture GPU")]);

        Assert.Equal(11L, hardware.SelectedDxgiLuid);
        Assert.Equal(sameLabel ? null : 8 * Gib,
            RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(hardware, telemetry, Now, out long? measuredUsed));
        Assert.Equal(reportingStatus && !sameLabel ? 8 * Gib : null, measuredUsed);
        Assert.Equal(sameLabel ? 0L : 8 * Gib, RuntimeGpuMemoryBudget.ResolveAvailableDedicatedGpuBytes(hardware, telemetry, Now));
    }

    [Theory]
    [InlineData("amd", 0x1002u)]
    [InlineData("intel", 0x8086u)]
    public void Whole_adapter_use_is_the_exact_system_counter_not_budget_minus_headroom(string vendor, uint vendorId)
    {
        RuntimeHardwareProfile hardware = RtxProfile(8 * Gib) with
        { Vendor = vendor, AdapterName = "Discrete fixture", SelectedDxgiLuid = 2, SelectedDxgiDeviceId = 3 };
        var adapter = new GpuAdapterMemorySample(vendorId, 3, "Discrete fixture", 8 * Gib, 6 * Gib, 1 * Gib, Now,
            Luid: 2, SystemDedicatedUsageBytes: 2 * Gib);
        var sample = new GpuPerformanceTelemetrySnapshot(Now, Array.Empty<GpuPerformanceTelemetryDto>(), new[] { adapter });

        Assert.Equal(4 * Gib, RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(hardware, sample, Now, out long? observed));
        Assert.Equal(2 * Gib, observed);
        var later = sample with { AdapterMemory = new[] { adapter with { CurrentUsageBytes = 3 * Gib } } };
        Assert.Equal(3 * Gib, RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(hardware, later, Now, out observed));
        Assert.Null(observed);
        var replacement = sample with { AdapterMemory = new[] { adapter with { Luid = 4 } } };
        Assert.Null(RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(hardware, replacement, Now, out observed));
        Assert.Null(observed);
    }

    [Fact]
    public void NVIDIA_memory_total_mismatch_does_not_borrow_another_adapters_free_memory()
    {
        RuntimeHardwareProfile largerAdapter = RtxProfile(totalBytes: 24 * Gib);
        var sample = new GpuPerformanceTelemetrySnapshot(Now, new[] { Nvidia(totalMib: 16384, freeMib: 12000) });

        Assert.Equal(0, RuntimeGpuMemoryBudget.ResolveAvailableDedicatedGpuBytes(largerAdapter, sample, Now));
    }
}
