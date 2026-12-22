using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class HardwareStatusCurrentInventoryTests
{
    private const long GiB = 1024L * 1024 * 1024;

    [Theory]
    [InlineData(0x1002u, false)]
    [InlineData(0x1002u, true)]
    [InlineData(0x8086u, false)]
    [InlineData(0x8086u, true)]
    public async Task Current_dedicated_status_uses_newly_attached_identity_even_while_routing_still_has_the_prior_topology(
        uint vendor, bool replaceSameModel)
    {
        var machine = Machine();
        var current = Inventory(Adapter(vendor, 2));
        var old = replaceSameModel ? Inventory(Adapter(vendor, 1)) : Inventory(Uma());
        var sensor = new FixtureTelemetry(vendor, 2);
        int cacheReads = 0, currentReads = 0;
        var runtime = new RuntimeManagerService(new LocalAiProcessManager(0), new SystemRamSnapshotProvider(), sensor,
            () => { cacheReads++; return old; });
        RuntimeSelectedDedicatedHeadroom? measured = null;
        var (free, used, source) = await runtime.ResolveDedicatedVramAsync(machine, machine.RamTotalBytes,
            CancellationToken.None, witness => measured = witness, () => { currentReads++; return current; });

        Assert.Equal(0, cacheReads);
        Assert.Equal(1, currentReads);
        Assert.Equal(1, sensor.Reads);
        Assert.Equal(5 * 1024, free);
        Assert.Equal(3 * 1024, used);
        Assert.Equal("windows-system-dedicated-usage", source);
        Assert.NotNull(measured);
        Assert.Equal(2L, measured.Sampled.SelectedDxgiLuid);
        Assert.Equal(5 * GiB, Bind(measured, machine, current, free, used, source).DedicatedHeadroom?.RemainingBudgetBytes);
        // Same label/capacity is insufficient when the LUID changes after the probe.
        var after = Inventory(Adapter(vendor, 3));
        var rejected = Bind(measured, machine, after, free, used, source);
        Assert.Null(rejected.DedicatedHeadroom);
        Assert.Null(rejected.FreeMib);
        Assert.Null(rejected.Usage);
        Assert.Null(Bind(measured, machine, Inventory(Uma()), free, used, source).Usage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Diagnostic_attach_race_does_not_replace_missing_or_uma_inventory_with_a_cached_dedicated_gpu(
        bool inventoryAvailable)
    {
        var machine = Machine();
        var old = Inventory(Adapter(0x1002, 1));
        var now = inventoryAvailable ? Inventory(Uma()) : new GpuInventoryStatus { Source = "dxgi-error", Error = "fixture" };
        var sensor = new FixtureTelemetry(0x1002, 1);
        var runtime = new RuntimeManagerService(new LocalAiProcessManager(0), new SystemRamSnapshotProvider(), sensor, () => old);

        var (free, used, source) = await runtime.ResolveDedicatedVramAsync(machine, machine.RamTotalBytes,
            CancellationToken.None, _ => throw new InvalidOperationException("No dedicated sample is available."), () => now);
        Assert.Null(free);
        Assert.Null(used);
        Assert.Null(source);
        Assert.Equal(0, sensor.Reads);
        // The separate routing and basic-status paths still use the existing observation.
        Assert.Equal(5 * 1024, await runtime.ResolveVramFreeMibAsync(machine, machine.RamTotalBytes, CancellationToken.None));
        Assert.Equal(1, sensor.Reads);
    }

    private static RuntimeSelectedDedicatedHeadroom.StatusMetrics Bind(RuntimeSelectedDedicatedHeadroom measured,
        RuntimeManagerStatus machine, GpuInventoryStatus inventory, int? free, int? used, string? source) =>
        RuntimeSelectedDedicatedHeadroom.BindStatus(measured, RuntimeHardwareProfileResolver.Resolve(machine, inventory),
            inventory, DateTime.UtcNow, free, used is int mib && source != null ? new(mib, source) : null);

    private static RuntimeManagerStatus Machine() => new()
    {
        VramTotalMib = 8192,
        RamTotalBytes = 32 * GiB,
        Backends = [new() { Backend = "text-vulkan", Installed = true }]
    };

    private static GpuInventoryStatus Inventory(params GpuAdapterStatus[] adapters) =>
        new() { Available = true, Source = "dxgi", Adapters = adapters.ToList() };

    private static GpuAdapterStatus Adapter(uint vendor, long luid) => new()
    {
        Name = "Fixture discrete adapter",
        VendorId = vendor,
        DeviceId = 0x4321,
        DxgiLuid = luid,
        DedicatedVideoMemoryBytes = 8 * GiB,
        DriverVersion = "1.0"
    };

    private static GpuAdapterStatus Uma() => new()
    {
        Name = "AMD Radeon 780M",
        VendorId = 0x1002,
        DeviceId = 0x15bf,
        DxgiLuid = 8,
        DedicatedVideoMemoryBytes = GiB / 2,
        SharedSystemMemoryBytes = 16 * GiB
    };

    private sealed class FixtureTelemetry(uint vendor, long luid) : IGpuPerformanceTelemetrySnapshotProvider
    {
        internal int Reads;
        public Task<GpuPerformanceTelemetrySnapshot?> GetSnapshotAsync(CancellationToken ct)
        {
            Reads++;
            var now = DateTime.UtcNow;
            return Task.FromResult<GpuPerformanceTelemetrySnapshot?>(new(now, [],
                [new(vendor, 0x4321, "Fixture discrete adapter", 8 * GiB, 8 * GiB, 0, now, luid, 3 * GiB)]));
        }

        public Task<GpuPerformanceTelemetrySnapshot?> GetLatestForResourceGuardAsync(CancellationToken ct) =>
            throw new InvalidOperationException("Not a resource-guard observation.");
    }
}
