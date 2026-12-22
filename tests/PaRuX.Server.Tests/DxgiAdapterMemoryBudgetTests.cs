using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DxgiAdapterMemoryBudgetTests
{
    private const long Gib = 1L << 30;
    private static DateTime Now => new(2026, 10, 3, 12, 0, 0, DateTimeKind.Utc);

    private static RuntimeHardwareProfile Amd(long dedicated = 16 * Gib, string vendor = "amd",
        string name = "AMD Radeon RX 9070", bool eligible = true, bool shared = false) => new(
        GpuPresent: true, AcceleratorEligible: eligible, Backend: "text-vulkan", Vendor: vendor,
        AdapterName: name, DedicatedVideoMemoryBytes: dedicated, SharedSystemMemoryLimitBytes: 0,
        SystemRamBytes: 64 * Gib, SharedMemoryPrimary: shared, InventorySource: "dxgi")
        { SelectedDxgiLuid = 0x1234, SelectedDxgiDeviceId = 0x7550 };

    private static GpuAdapterMemorySample Sample(uint vendor = 0x1002, string name = "AMD Radeon RX 9070",
        long dedicated = 16 * Gib, long budget = 15 * Gib, long usage = 3 * Gib, DateTime? at = null,
        long? system = -2) =>
        new(vendor, 0x7550, name, dedicated, budget, usage, at ?? Now, 0x1234, system == -2 ? usage : system);

    private static GpuPerformanceTelemetrySnapshot Snap(params GpuAdapterMemorySample[] s) =>
        new(Now, Array.Empty<GpuPerformanceTelemetryDto>(), s);

    private static long Free(RuntimeHardwareProfile p, GpuPerformanceTelemetrySnapshot? s, DateTime? now = null) =>
        RuntimeGpuMemoryBudget.ResolveAvailableDedicatedGpuBytes(p, s, now ?? Now);

    [Fact]
    public void Amd_discrete_free_is_budget_minus_usage_capped_by_dedicated()
    {
        Assert.Equal(12 * Gib, Free(Amd(), Snap(Sample())));
        Assert.Equal(16 * Gib, Free(Amd(), Snap(Sample(budget: 20 * Gib, usage: 0)))); // budget > dedicated -> cap
    }

    [Fact]
    public void Other_process_vram_is_subtracted_via_system_wide_usage()
    {
        // This process uses 1 GiB, but a llama-server child + other apps push system usage to 9 GiB.
        Assert.Equal(6 * Gib, Free(Amd(), Snap(Sample(usage: 1 * Gib, system: 9 * Gib))));
        // Per-process usage is only a floor if the counter reads lower.
        Assert.Equal(12 * Gib, Free(Amd(), Snap(Sample(usage: 3 * Gib, system: 1 * Gib))));
    }

    [Fact]
    public void Missing_system_wide_usage_fails_closed_instead_of_using_per_process_usage()
    {
        Assert.Equal(0, Free(Amd(), Snap(Sample(usage: 0, system: null))));
        Assert.Equal(0, Free(Amd(), Snap(Sample(system: -1)))); // negative counter reading
    }

    [Fact]
    public void Pdh_instance_matching_requires_exactly_one_luid_instance()
    {
        long luid = (0x0L << 32) | 0xD2F1;
        var one = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase)
        {
            ["luid_0x00000000_0x0000D2F1_phys_0"] = 7 * Gib,
            ["luid_0x00000000_0x0000AAAA_phys_0"] = 1 * Gib
        };
        Assert.Equal(7 * Gib, PdhMemoryCounterValues.TryMatchLuid(one, luid));
        Assert.Null(PdhMemoryCounterValues.TryMatchLuid(one, 0xBEEF)); // absent
        one["luid_0x00000000_0x0000D2F1_phys_1"] = 2 * Gib;
        Assert.Null(PdhMemoryCounterValues.TryMatchLuid(one, luid)); // multi-phys: ambiguous
        Assert.Equal(3 * Gib, PdhMemoryCounterValues.TryMatchLuid(
            new Dictionary<string, long> { ["luid_0x00000001_0x00000002_phys_0"] = 3 * Gib }, (1L << 32) | 2));
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad")]
    [InlineData("0#1")]
    [InlineData("4294967296")]
    public void A_malformed_physical_instance_does_not_certify_adapter_memory(string suffix)
    {
        var row = new Dictionary<string, long> { ["luid_0x00000000_0x00000001_phys_" + suffix] = 15 };
        Assert.Null(PdhMemoryCounterValues.TryMatchLuid(row, 1));
    }

    [Theory]
    [InlineData("amd", 0x1002u, "AMD Radeon RX 9070", "1")]
    [InlineData("intel", 0x8086u, "Intel Arc B580", "3")]
    [InlineData("intel", 0x8086u, "Intel Arc B580", "00")]
    public void A_lone_noncanonical_counter_for_the_luid_cannot_supply_primary_adapter_headroom(
        string vendor, uint vendorId, string name, string physicalIndex)
    {
        KeyValuePair<string, long>[] counters =
        [
            new("luid_0x00000000_0x00001234_phys_" + physicalIndex, 0),
            new("luid_0x00000000_0x00004321_phys_0", 2 * Gib)
        ];
        long? observed = PdhMemoryCounterValues.TryMatchLuid(counters, 0x1234);
        Assert.Equal(PdhLuidMatch.Invalid, PdhMemoryCounterValues.Match(counters, 0x1234, out _));
        Assert.Null(observed);
        Assert.Null(RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(
            Amd(vendor: vendor, name: name), Snap(Sample(vendorId, name, system: observed)), Now));
        Assert.Equal(2 * Gib, PdhMemoryCounterValues.TryMatchLuid(counters, 0x4321));
    }

    [Fact]
    public void A_zero_luid_is_not_a_physical_adapter_identity_even_with_a_canonical_counter_name()
    {
        KeyValuePair<string, long>[] counters = [new("luid_0x00000000_0x00000000_phys_0", 0)];
        Assert.Equal(PdhLuidMatch.Invalid, PdhMemoryCounterValues.Match(counters, 0, out _));
        Assert.Null(PdhMemoryCounterValues.TryMatchLuid(counters, 0));
    }

    [Theory]
    [InlineData(0u, 0L, 0L)]
    [InlineData(1u, 67108864L, 67108864L)]
    [InlineData(1u, -1L, -1L)]
    [InlineData(0x800007d5u, 67108864L, -1L)]
    public void Pdh_decode_keeps_valid_and_new_data_only(uint status, long bytes, long expected) =>
        Assert.Equal(expected, PdhMemoryCounterValues.Decode(status, bytes));

    [Theory]
    [InlineData(4096u, 1024u, 16u, 24, true)]
    [InlineData(4096u, 1024u, 64u, 24, false)]
    [InlineData(4096u, 4097u, 16u, 24, false)]
    [InlineData(10000u, 10000u, 257u, 24, false)]
    [InlineData(4096u, 1024u, uint.MaxValue, 24, false)]
    [InlineData(4096u, 1024u, 64u, 16, true)]
    public void Pdh_read_neither_truncates_a_snapshot_nor_reads_beyond_its_record_area(
        uint allocated, uint returnedBytes, uint items, int stride, bool expected) =>
        Assert.Equal(expected, PdhMemoryCounterValues.IsCompleteArray(allocated, returnedBytes, items, stride));

    [Fact]
    public void Duplicate_exact_rows_are_ambiguous_even_when_one_value_is_unavailable()
    {
        const string first = "luid_0x00000000_0x00000001_phys_0";
        const string second = "luid_0x00000000_0x00000002_phys_0";
        KeyValuePair<string, long>[] raw = [new(first, 15), new(first.ToUpperInvariant(), -1), new(second, 0)];
        Assert.Equal(PdhLuidMatch.Ambiguous, PdhMemoryCounterValues.Match(raw, 1, out _));
        Assert.Null(PdhMemoryCounterValues.TryMatchLuid(raw, 1));
        Assert.Equal(0L, PdhMemoryCounterValues.TryMatchLuid(raw, 2));
        Assert.Equal(PdhLuidMatch.Invalid, PdhMemoryCounterValues.Match(new[] { raw[1] }, 1, out _));
    }

    [Fact]
    public void Intel_discrete_is_supported_by_vendor_id()
    {
        Assert.Equal(6 * Gib, Free(Amd(8 * Gib, "intel", "Intel Arc B580"),
            Snap(Sample(0x8086, "Intel Arc B580", 8 * Gib, 8 * Gib, 2 * Gib))));
    }

    [Fact]
    public void Non_nvidia_admission_requires_the_exact_selected_adapter()
    {
        GpuAdapterMemorySample sameModelReplacement = Sample(usage: 0) with { Luid = 0x4321 };
        Assert.Null(RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(Amd(), Snap(sameModelReplacement), Now));
        Assert.Null(RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(Amd() with { SelectedDxgiLuid = null }, Snap(Sample()), Now));
        Assert.Null(RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(Amd(), Snap(Sample() with { DeviceId = 0x3111 }), Now));
        Assert.Null(RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(Amd(),
            Snap(Sample(), Sample() with { DeviceId = 0x3111 }), Now));
        Assert.Equal(12 * Gib, Free(Amd(), Snap(sameModelReplacement, Sample())));
    }

    [Fact]
    public void Over_budget_clamps_to_zero_not_negative()
    {
        Assert.Equal(0, Free(Amd(), Snap(Sample(budget: 4 * Gib, usage: 6 * Gib))));
    }

    [Theory]
    [InlineData("amd", 0x1002u)]
    [InlineData("intel", 0x8086u)]
    public void A_usage_counter_above_physical_capacity_is_unknown_not_measured_zero(string vendor, uint vendorId)
    {
        const long capacity = 16 * Gib;
        RuntimeHardwareProfile profile = Amd(vendor: vendor);
        GpuAdapterMemorySample full = Sample(vendorId, budget: capacity, usage: capacity);
        Assert.Equal(0L, RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(profile, Snap(full), Now, out long? used));
        Assert.Equal(capacity, used);

        foreach (var impossible in new[]
        {
            full with { SystemDedicatedUsageBytes = capacity + 1 },
            full with { CurrentUsageBytes = capacity + 1 }
        })
        {
            var snapshot = Snap(impossible);
            Assert.Null(RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(profile, snapshot, Now, out used));
            Assert.Null(used);
            Assert.Equal(0L, Free(profile, snapshot)); // admission still fails closed
        }

        // Valid pressure beyond the advertised budget still represents measured zero headroom.
        var budgetLimited = full with { BudgetBytes = 8 * Gib, SystemDedicatedUsageBytes = 12 * Gib,
            CurrentUsageBytes = 1 * Gib };
        Assert.Equal(0L, RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(profile, Snap(budgetLimited), Now, out used));
        Assert.Equal(12 * Gib, used);
    }

    [Theory]
    [InlineData("amd", 0x1002u, 0, 0, 0)]
    [InlineData("intel", 0x8086u, 0, 3, 1)]
    [InlineData("amd", 0x1002u, -1, 3, 1)]
    [InlineData("intel", 0x8086u, 0, 1, 3)]
    public void Exact_PDH_usage_does_not_need_a_positive_DXGI_budget_to_be_reported(
        string vendor, uint vendorId, int budgetGiB, int systemGiB, int processGiB)
    {
        var snapshot = Snap(Sample(vendorId, budget: budgetGiB * Gib, usage: processGiB * Gib,
            system: systemGiB * Gib));
        var hardware = Amd(vendor: vendor);
        Assert.Null(RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(hardware, snapshot, Now, out long? used));
        Assert.Equal(0L, Free(hardware, snapshot));
        Assert.Equal(budgetGiB == 0 && systemGiB >= processGiB ? systemGiB * Gib : (long?)null, used);
    }

    [Theory]
    [InlineData("amd", 0x1002u, "after-assembly")]
    [InlineData("intel", 0x8086u, "after-assembly")]
    [InlineData("nvidia", 0x10deu, "after-assembly")]
    [InlineData("nvidia", 0x10deu, "row-clock-kind")]
    [InlineData("nvidia", 0x10deu, "snapshot-clock-kind")]
    [InlineData("nvidia", 0x10deu, "read-clock-kind")]
    public void An_unbound_sample_is_unknown_even_if_its_counters_would_report_zero(
        string vendor, uint vendorId, string defect)
    {
        const string name = "Fixture GPU";
        const long capacity = 16 * Gib;
        bool nvidia = vendor == "nvidia";
        var profile = Amd(vendor: vendor, name: name) with { SelectedNvidiaNameUnique = nvidia };
        DateTime assembled = Now.AddMilliseconds(-200);
        DateTime sampled = assembled.AddTicks(-1);
        GpuPerformanceTelemetrySnapshot Snapshot(DateTime row, DateTime bundle) =>
            nvidia
                ? new(bundle, [new GpuPerformanceTelemetryDto
                    { Name = name, MemoryTotalMib = 16384, MemoryUsedMib = 16384, MemoryFreeMib = 0, SampledUtc = row }])
                : new(bundle, [], [Sample(vendorId, name, budget: capacity, usage: capacity, at: row)]);

        Assert.Equal(0L, RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(
            profile, Snapshot(sampled, assembled), Now, out long? used, out DateTime? observed));
        Assert.Equal(capacity, used);
        // A selected DXGI NVIDIA adapter keeps its original CLI timestamp
        // for the later exact rebind, as AMD/Intel do for their observed row.
        Assert.Equal(sampled, observed);

        DateTime checkedAt = Now;
        switch (defect)
        {
            case "after-assembly": sampled = assembled.AddTicks(1); break;
            case "row-clock-kind": sampled = DateTime.SpecifyKind(sampled, DateTimeKind.Unspecified); break;
            case "snapshot-clock-kind": assembled = DateTime.SpecifyKind(assembled, DateTimeKind.Unspecified); break;
            case "read-clock-kind": checkedAt = DateTime.SpecifyKind(checkedAt, DateTimeKind.Unspecified); break;
        }
        Assert.Null(RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(
            profile, Snapshot(sampled, assembled), checkedAt, out used, out observed));
        Assert.Null(used);
        Assert.Null(observed);
    }

    [Theory]
    [InlineData("nvidia-legacy", "standalone")]
    [InlineData("nvidia", "standalone")]
    public void Capacity_without_an_exact_dxgi_binding_does_not_carry_an_adapter_timestamp(string vendor, string source)
    {
        const string name = "Fixture graphics";
        DateTime sampled = Now.AddMilliseconds(-200);
        var standalone = Amd(vendor: vendor, name: name) with
        {
            InventorySource = source, SelectedDxgiLuid = null, SelectedDxgiDeviceId = null, SelectedNvidiaNameUnique = false
        };
        var telemetry = new GpuPerformanceTelemetrySnapshot(Now, [new GpuPerformanceTelemetryDto
        {
            Name = name, MemoryTotalMib = 16384, MemoryFreeMib = 4096, MemoryUsedMib = 12288, SampledUtc = sampled
        }]);
        Assert.Equal(4 * Gib, RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(
            standalone, telemetry, Now, out long? used, out DateTime? observed));
        Assert.Null(used);
        Assert.Null(observed);
    }

    [Fact]
    public void Unknown_stale_ambiguous_or_mismatched_samples_fail_closed()
    {
        Assert.Equal(0, Free(Amd(), null));
        Assert.Equal(0, Free(Amd(), new GpuPerformanceTelemetrySnapshot(Now, Array.Empty<GpuPerformanceTelemetryDto>())));
        Assert.Equal(0, Free(Amd(), Snap()));
        Assert.Equal(0, Free(Amd(), Snap(Sample(at: Now - TimeSpan.FromSeconds(5)))));
        Assert.Equal(0, Free(Amd(), Snap(Sample()), Now + TimeSpan.FromSeconds(5)));
        Assert.Equal(0, Free(Amd(), Snap(Sample(), Sample()))); // two identical adapters: ambiguous
        Assert.Equal(0, Free(Amd(), Snap(Sample(vendor: 0x8086)))); // wrong vendor
        Assert.Equal(0, Free(Amd(), Snap(Sample(name: "Other GPU")))); // wrong name
        Assert.Equal(0, Free(Amd(), Snap(Sample(dedicated: 8 * Gib)))); // wrong total
        Assert.Equal(0, Free(Amd(), Snap(Sample(budget: 0))));
        Assert.Equal(0, Free(Amd(), Snap(Sample(usage: -1))));
    }

    [Fact]
    public void Ineligible_shared_primary_and_other_vendors_never_use_the_dxgi_budget()
    {
        Assert.Equal(0, Free(Amd(eligible: false), Snap(Sample())));
        Assert.Equal(0, Free(Amd(shared: true), Snap(Sample())));
        Assert.Equal(0, Free(Amd(vendor: "other"), Snap(Sample())));
        Assert.Equal(0, Free(Amd(name: " "), Snap(Sample())));
    }

    [Fact]
    public void Nvidia_path_is_unchanged_by_adapter_memory_samples()
    {
        RuntimeHardwareProfile rtx = Amd(16 * Gib, "nvidia", "NVIDIA GeForce RTX 5080");
        Assert.Equal(0, Free(rtx, Snap(Sample(0x10de, "NVIDIA GeForce RTX 5080")))); // only nvidia-smi is trusted
    }

    [Fact]
    public async Task Provider_samples_adapter_memory_and_survives_sampler_failure()
    {
        var ok = new CachedGpuPerformanceTelemetrySnapshotProvider(
            _ => Task.FromResult(new List<GpuPerformanceTelemetryDto>()), () => Now, new FakeSampler(Sample()));
        GpuPerformanceTelemetrySnapshot? snapshot = await ok.GetSnapshotAsync(CancellationToken.None);
        Assert.Equal(12 * Gib, Free(Amd(), snapshot));

        var broken = new CachedGpuPerformanceTelemetrySnapshotProvider(
            _ => Task.FromResult(new List<GpuPerformanceTelemetryDto>()), () => Now, new FakeSampler(null));
        snapshot = await broken.GetSnapshotAsync(CancellationToken.None);
        Assert.NotNull(snapshot);
        Assert.Equal(0, Free(Amd(), snapshot));
    }

    [Fact]
    public async Task Resource_guard_snapshot_with_stale_adapter_sample_is_rejected()
    {
        DateTime now = Now;
        var provider = new CachedGpuPerformanceTelemetrySnapshotProvider(
            _ => Task.FromResult(new List<GpuPerformanceTelemetryDto>()), () => now,
            new FakeSampler(Sample(at: Now)));
        await provider.GetSnapshotAsync(CancellationToken.None);
        Assert.NotNull(await provider.GetLatestForResourceGuardAsync(CancellationToken.None));
        now += TimeSpan.FromSeconds(3);
        Assert.Null(await provider.GetLatestForResourceGuardAsync(CancellationToken.None));
    }

    [WindowsFact("Requires the native Windows DXGI adapter sampler; this test does not require an adapter sample.")]
    public void Real_dxgi_sampler_never_throws_and_reports_sane_values_when_present()
    {
        foreach (GpuAdapterMemorySample s in new DxgiGpuMemorySampler().Sample())
        {
            Assert.True(s.BudgetBytes >= 0);
            Assert.True(s.CurrentUsageBytes >= 0);
            Assert.True(s.VendorId != 0);
            Assert.True(s.SystemDedicatedUsageBytes is null or >= 0);
        }
    }

    [Fact]
    public async Task Hanging_sampler_neither_blocks_the_snapshot_nor_ages_nvidia_readings()
    {
        var hang = new HangingSampler();
        DateTime now = DateTime.UtcNow;
        var provider = new CachedGpuPerformanceTelemetrySnapshotProvider(
            _ => Task.FromResult(new List<GpuPerformanceTelemetryDto>
            {
                new() { Name = "NVIDIA GeForce RTX 5080", MemoryTotalMib = 16384, MemoryFreeMib = 8192, SampledUtc = DateTime.UtcNow }
            }), () => DateTime.UtcNow, hang, TimeSpan.FromMilliseconds(150));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        GpuPerformanceTelemetrySnapshot? snapshot = await provider.GetSnapshotAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        watch.Stop();
        hang.Release();

        Assert.NotNull(snapshot);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), "snapshot must not wait for the hung sampler");
        Assert.Single(snapshot!.Devices);
        Assert.Equal(8192, snapshot.Devices[0].MemoryFreeMib);
        Assert.Empty(snapshot.AdapterMemory ?? Array.Empty<GpuAdapterMemorySample>());
        Assert.True(snapshot.ObservedUtc - snapshot.Devices[0].SampledUtc < CachedGpuPerformanceTelemetrySnapshotProvider.MaximumSampleAge);
    }

    [Fact]
    public async Task Persistent_sampler_stall_emits_one_sanitized_diagnostic()
    {
        var hang = new HangingSampler();
        DateTime t = DateTime.UtcNow;
        var messages = new List<string>();
        var provider = new CachedGpuPerformanceTelemetrySnapshotProvider(
            _ => Task.FromResult(new List<GpuPerformanceTelemetryDto>()), () => t, hang,
            TimeSpan.FromMilliseconds(50), messages.Add);
        for (int i = 0; i < 3; i++)
        {
            await provider.GetSnapshotAsync(CancellationToken.None);
            t += TimeSpan.FromSeconds(2);
        }
        hang.Release();
        string message = Assert.Single(messages);
        Assert.DoesNotContain("luid", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AMD/Intel", message);
    }

    [Fact]
    public void Pdh_match_distinguishes_absent_from_ambiguous()
    {
        var d = new Dictionary<string, long> { ["luid_0x00000000_0x00000001_phys_0"] = 1, ["luid_0x00000000_0x00000001_phys_1"] = 2 };
        Assert.Equal(PdhLuidMatch.Ambiguous, PdhMemoryCounterValues.Match(d, 1, out _));
        Assert.Equal(PdhLuidMatch.Absent, PdhMemoryCounterValues.Match(d, 2, out _));
        d.Remove("luid_0x00000000_0x00000001_phys_1");
        Assert.Equal(PdhLuidMatch.Found, PdhMemoryCounterValues.Match(d, 1, out long v));
        Assert.Equal(1, v);
    }

    [Fact]
    public async Task Sampler_is_single_flight_while_a_previous_sample_is_still_running()
    {
        var hang = new HangingSampler();
        DateTime t = DateTime.UtcNow;
        var provider = new CachedGpuPerformanceTelemetrySnapshotProvider(
            _ => Task.FromResult(new List<GpuPerformanceTelemetryDto>()), () => t, hang, TimeSpan.FromMilliseconds(50));
        await provider.GetSnapshotAsync(CancellationToken.None);
        t += TimeSpan.FromSeconds(2);
        await provider.GetSnapshotAsync(CancellationToken.None);
        // The sample may be started on the thread pool; under a loaded regression it can begin after the second call returns
        // (seen 2026-12-01: Calls was still 0). Wait for it to start, then prove a second one never starts while it hangs.
        for (int i = 0; i < 200 && hang.Calls == 0; i++) await Task.Delay(10);
        await Task.Delay(100);
        Assert.Equal(1, hang.Calls);
        hang.Release();
    }

    private sealed class HangingSampler : IGpuAdapterMemorySampler
    {
        private readonly ManualResetEventSlim _gate = new(false);
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public void Release() => _gate.Set();
        public IReadOnlyList<GpuAdapterMemorySample> Sample()
        {
            Interlocked.Increment(ref _calls);
            _gate.Wait(TimeSpan.FromSeconds(30));
            return Array.Empty<GpuAdapterMemorySample>();
        }
    }

    private sealed class FakeSampler(GpuAdapterMemorySample? sample) : IGpuAdapterMemorySampler
    {
        public IReadOnlyList<GpuAdapterMemorySample> Sample() =>
            sample is null ? throw new InvalidOperationException("boom") : new[] { sample };
    }
}
