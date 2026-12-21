using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DiscoverAmdIntelHeadroomTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private static readonly DateTime Now = new(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("amd", 0x1002u, 0)]
    [InlineData("intel", 0x8086u, 3 * GiB)]
    public void Positively_matched_headroom_including_zero_is_bound_to_the_normalized_profile(string vendor, uint vendorId, long free)
    {
        var adapter = Adapter(vendorId);
        RuntimeHardwareProfile selected = Profile(vendor);
        DateTime captured = Now.AddMilliseconds(-1500);
        var telemetry = new GpuPerformanceTelemetrySnapshot(Now, [],
            [new(vendorId, 42, adapter.Name, 16 * GiB, 16 * GiB, 1 * GiB, captured,
                Luid: 17, SystemDedicatedUsageBytes: 16 * GiB - free)]);
        long? admitted = RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(selected, telemetry, Now,
            out long? used, out DateTime? observed);
        var sample = Assert.IsType<RuntimeSelectedDedicatedHeadroom>(
            RuntimeSelectedDedicatedHeadroom.FromMetrics(selected, admitted, used, observed));
        Assert.Equal(captured, sample.StatusCheckedUtc);
        Assert.Equal(16 * GiB - free, sample.SystemDedicatedUsageBytes);
        Assert.Null(RuntimeSelectedDedicatedHeadroom.FromMetrics(selected, admitted, used, null));
        Assert.Null(RuntimeSelectedDedicatedHeadroom.FromMetrics(selected, null, null, observed));
        var exact = Inventory(adapter);
        int? freeMib = (int)(free / (1024 * 1024));
        RuntimeDedicatedVramUsage usage = new((int)((16 * GiB - free) / (1024 * 1024)),
            "windows-system-dedicated-usage");
        Assert.Equal(new RuntimeDedicatedVramHeadroom(free, captured),
            RuntimeSelectedDedicatedHeadroom.Bind(sample, selected, exact, Now));
        var verified = RuntimeSelectedDedicatedHeadroom.BindStatus(sample, selected, exact, Now, freeMib, usage);
        Assert.Equal(new RuntimeDedicatedVramHeadroom(free, captured), verified.DedicatedHeadroom);
        Assert.Equal(freeMib, verified.FreeMib);
        Assert.Equal(usage, verified.Usage);
        foreach (var refused in new[]
        {
            RuntimeSelectedDedicatedHeadroom.BindStatus(sample, selected, exact, Now.AddMilliseconds(501), freeMib, usage),
            RuntimeSelectedDedicatedHeadroom.BindStatus(sample, selected with { SelectedDxgiLuid = 18 }, exact, Now, freeMib, usage)
        })
        {
            Assert.Null(refused.DedicatedHeadroom);
            Assert.Null(refused.FreeMib);
            Assert.Null(refused.Usage);
        }
    }

    [Fact]
    public void Unmatched_ambiguous_stale_or_uma_observations_do_not_publish_advisory_bytes()
    {
        var adapter = Adapter(0x1002);
        var selected = Profile("amd");
        var sample = new RuntimeSelectedDedicatedHeadroom(selected, 3 * GiB, Now);
        var exact = Inventory(adapter);
        Assert.Null(RuntimeSelectedDedicatedHeadroom.Bind(null, selected, exact, Now));
        Assert.Null(RuntimeSelectedDedicatedHeadroom.Bind(sample, selected with { SelectedDxgiLuid = 18 }, exact, Now));
        Assert.Null(RuntimeSelectedDedicatedHeadroom.Bind(sample, selected with { SelectedDxgiDeviceId = 43 }, exact, Now));
        Assert.Null(RuntimeSelectedDedicatedHeadroom.Bind(sample, selected with { SharedMemoryPrimary = true }, exact, Now));
        Assert.Null(RuntimeSelectedDedicatedHeadroom.Bind(sample, selected with { AcceleratorEligible = false }, exact, Now));
        Assert.Null(RuntimeSelectedDedicatedHeadroom.Bind(sample, selected, Inventory(adapter, Adapter(0x1002)), Now));
        Assert.Null(RuntimeSelectedDedicatedHeadroom.Bind(sample, selected, Inventory(Adapter(0x8086)), Now));
        Assert.Null(RuntimeSelectedDedicatedHeadroom.Bind(sample, selected, exact, Now.AddSeconds(3)));
        Assert.Null(RuntimeSelectedDedicatedHeadroom.Bind(sample, selected, exact, Now.AddTicks(-1)));
        Assert.Null(RuntimeSelectedDedicatedHeadroom.Bind(sample with { RemainingBudgetBytes = 17 * GiB }, selected, exact, Now));
        exact.Error = "synthetic incomplete inventory";
        Assert.Null(RuntimeSelectedDedicatedHeadroom.Bind(sample, selected, exact, Now));
    }

    [Fact]
    public void Observed_pressure_changes_browse_badge_and_order_but_not_action_or_choice_identity()
    {
        var hardware = Hardware(new RuntimeDedicatedVramHeadroom(3 * GiB, Now));
        // Physical capacity says both GGUF footprints fit, but the status check only supports the smaller one.
        DiscoverEntry large = Card("large", 9 * GiB) with
        {
            ObservedDedicatedFit = ModelDiscoverPolicy.ObserveDedicatedTextFit(9 * GiB, hardware, Now)
        };
        DiscoverEntry small = Card("small", 1 * GiB) with
        {
            ObservedDedicatedFit = ModelDiscoverPolicy.ObserveDedicatedTextFit(1 * GiB, hardware, Now)
        };
        Assert.Equal(DiscoverFit.RunsFast, large.Fit);
        Assert.Equal(DiscoverFit.TooBig, Assert.IsType<DiscoverObservedDedicatedFit>(large.ObservedDedicatedFit).Fit);
        Assert.Equal(DiscoverFit.RunsFast, Assert.IsType<DiscoverObservedDedicatedFit>(small.ObservedDedicatedFit).Fit);
        Assert.Equal(new[] { "small", "large" }, Assert.Single(ModelDiscoverPolicy.Group([large, small])).Entries.Select(e => e.Id));
        Assert.Equal(new[] { "large", "small" }, ModelDiscoverPolicy.Rank([large, small]).Select(e => e.Id));
        Assert.Equal(ModelDiscoverPolicy.CardAction.Download,
            ModelDiscoverPolicy.DescribeCard(large, null, true, null, false).Primary);
        Assert.Contains("Dedicated VRAM budget remaining: 3 GiB (status checked: 2026-12-14 00:00:00 UTC)", ModelDiscoverPolicy.BrowseFitLabel(large, false, Now));
        Assert.Contains("Margine residuo di VRAM dedicata: 3 GiB (controllo dello stato: 14/12/2026 00:00:00 UTC)", ModelDiscoverPolicy.BrowseFitLabel(large, true, Now));

        // A duplicated repo + quant retains the old exact representative before the browse reordering.
        var alias = small with { RepoId = large.RepoId };
        Assert.Same(large, Assert.Single(Assert.Single(ModelDiscoverPolicy.Group([large, alias])).Entries));
    }

    [Fact]
    public void Zero_headroom_can_use_existing_ram_but_never_borrows_a_second_gpu_or_uma()
    {
        var hardware = Hardware(new RuntimeDedicatedVramHeadroom(0, Now));
        hardware.RamAvailableBytes = 8 * GiB;
        hardware.GpuAdapters = [Adapter(0x1002), Adapter(0x1002, luid: 99)];
        hardware.GpuAdapters[1].Name = "Unrelated synthetic adapter";
        hardware.GpuAdapters[1].Index = 1;
        Assert.Equal(DiscoverFit.CpuOnly, ModelDiscoverPolicy.ObserveDedicatedTextFit(3 * GiB, hardware, Now)?.Fit);
        hardware.AcceleratorProfile!.SharedMemoryPrimary = true;
        Assert.Null(ModelDiscoverPolicy.ObserveDedicatedTextFit(3 * GiB, hardware, Now));
        Assert.Null(ModelDiscoverPolicy.ObserveDedicatedTextFit(3 * GiB, Hardware(null), Now));
        Assert.Null(ModelDiscoverPolicy.ObserveDedicatedTextFit(3 * GiB, Hardware(new(4 * GiB, Now)), Now.AddSeconds(31)));
        Assert.Null(ModelDiscoverPolicy.ObserveDedicatedTextFit(3 * GiB, Hardware(new(4 * GiB, Now)), Now.AddTicks(-1)));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(31)]
    public void An_existing_card_retires_its_measurement_without_promoting_nominal_capacity(int seconds)
    {
        var card = Card("large", 9 * GiB) with
        {
            ObservedDedicatedFit = ModelDiscoverPolicy.ObserveDedicatedTextFit(
                9 * GiB, Hardware(new RuntimeDedicatedVramHeadroom(3 * GiB, Now)), Now)
        };
        Assert.NotNull(ModelDiscoverPolicy.CurrentObservedDedicatedFit(card, Now.AddSeconds(30)));
        Assert.Null(ModelDiscoverPolicy.CurrentObservedDedicatedFit(card, Now.AddSeconds(seconds)));
        Assert.Equal("VRAM status check expired; refresh to check again.",
            ModelDiscoverPolicy.BrowseFitLabel(card, false, Now.AddSeconds(seconds)));
        Assert.Equal(DiscoverFit.RunsFast, card.Fit);
    }

    [Fact]
    public void Rollback_cannot_extend_or_revive_a_mounted_zero_headroom_receipt()
    {
        var card = Card("measured-zero", 3 * GiB) with
        {
            ObservedDedicatedFit = ModelDiscoverPolicy.ObserveDedicatedTextFit(
                3 * GiB, Hardware(new RuntimeDedicatedVramHeadroom(0, Now)), Now)
        };
        Assert.Equal(0, ModelDiscoverPolicy.CurrentObservedDedicatedFit(card, Now)?.RemainingBudgetBytes);
        var lifetime = new DiscoverDedicatedFitLifetime(Now, Now.AddSeconds(5));
        Assert.True(lifetime.IsCurrent(Now.AddSeconds(30), TimeSpan.FromSeconds(25)));
        Assert.False(lifetime.IsCurrent(Now.AddSeconds(10), TimeSpan.FromSeconds(26)));
        Assert.False(lifetime.IsCurrent(Now.AddSeconds(26), TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void The_existing_status_sampler_supplies_only_read_only_discover_presentation()
    {
        string manager = Source("src", "PaRuX.Server", "RuntimeManagerService.cs");
        string endpoint = Source("src", "PaRuX.Server", "RuntimeHardwareEndpointExtensions.cs");
        string view = Source("src", "PaRuX.App", "Views", "ModelHubView.Discover.cs");
        Assert.Contains("sample => headroom = sample", manager);
        int read = manager.IndexOf("hardware, snapshot, statusCheckedUtc, out long? usedBytes, out DateTime? adapterObservedUtc);",
            StringComparison.Ordinal);
        Assert.True(read >= 0);
        int witness = manager.IndexOf(
            "RuntimeSelectedDedicatedHeadroom.FromMetrics(hardware, freeBytes, usedBytes, adapterObservedUtc) is { } witness)",
            read, StringComparison.Ordinal);
        Assert.True(witness > read);
        Assert.True(manager.IndexOf("observeHeadroom(witness);", witness, StringComparison.Ordinal) > witness);
        Assert.Contains("await runtimeManager.GetStatusForHardwareEndpointAsync(cancellationToken)", endpoint);
        Assert.Contains("RuntimeSelectedDedicatedHeadroom.BindStatus(measuredHeadroom, accelerator, gpu,", endpoint);
        Assert.Contains("DedicatedHeadroom = dedicated.DedicatedHeadroom", endpoint);
        Assert.Contains("TextLoad = RuntimeSelectedDedicatedHeadroom.BindNestedUsage(shaped.TextLoad, dedicated)", endpoint);
        Assert.Contains("ObservedDedicatedFit = ModelDiscoverPolicy.ObserveDedicatedTextFit", view);
        Assert.Contains("ModelDiscoverPolicy.DescribeCard(e, job, _discoverInternetOn, disk, it)", view);
        Assert.Contains("ModelDiscoverPolicy.BrowseFitLabel(entry, StartItalian, nowUtc)", view);
        int poll = view.IndexOf("private async Task PollDiscoverAsync()", StringComparison.Ordinal);
        int expiry = view.IndexOf("UpdateDiscoverFit(card, nowUtc)", poll, StringComparison.Ordinal);
        int busy = view.IndexOf("if (_discoverPollBusy) return;", poll, StringComparison.Ordinal);
        int download = view.IndexOf("await ModelDownloadClient.Current.ListDownloadsAsync", poll, StringComparison.Ordinal);
        Assert.True(poll >= 0 && expiry > poll && busy > expiry && download > busy);
        Assert.Contains("if (!OwnsPoll()) return;", view[poll..expiry], StringComparison.Ordinal);
        Assert.Contains("card.Root.IsLoaded", view[poll..expiry], StringComparison.Ordinal);
        Assert.Contains("ReferenceEquals(visit, _discoverOnlineVisit)", view[poll..expiry], StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.SetName(card.Root, name)", view, StringComparison.Ordinal);
    }

    private static RuntimeManagerHardwareStatus Hardware(RuntimeDedicatedVramHeadroom? free) => new()
    {
        GpuInventoryAvailable = true, GpuInventorySource = "dxgi",
        RamTotalBytes = 32 * GiB, RamAvailableBytes = 0,
        GpuAdapters = [Adapter(0x1002)],
        AcceleratorProfile = new() { GpuPresent = true, AcceleratorEligible = true,
            InventorySource = "dxgi", Backend = "text-vulkan", Vendor = "amd", AdapterName = "Synthetic adapter",
            DedicatedVideoMemoryBytes = 16 * GiB,
            DedicatedHeadroom = free }
    };

    private static DiscoverEntry Card(string id, long size) =>
        new(id, id, "", "publisher/" + id, DiscoverTask.Chat, false, size, "Q4", "", 0,
            DiscoverFit.RunsFast, null, false, false, true);

    private static GpuAdapterStatus Adapter(uint vendor, long luid = 17) =>
        new() { Name = "Synthetic adapter", VendorId = vendor, DeviceId = 42, DxgiLuid = luid,
            DedicatedVideoMemoryBytes = 16 * GiB };

    private static RuntimeHardwareProfile Profile(string vendor) =>
        new(true, true, "text-vulkan", vendor, "Synthetic adapter", 16 * GiB, 0, 32 * GiB, false, "dxgi")
        { SelectedDxgiLuid = 17, SelectedDxgiDeviceId = 42 };

    private static GpuInventoryStatus Inventory(params GpuAdapterStatus[] adapters) =>
        new() { Available = true, Source = "dxgi", Adapters = adapters.ToList() };

    private static string Source(params string[] parts)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, Path.Combine(parts));
            if (!File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")) || !File.Exists(path)) continue;
            return File.ReadAllText(path);
        }
        throw new DirectoryNotFoundException("PaRuX checkout not found.");
    }
}
