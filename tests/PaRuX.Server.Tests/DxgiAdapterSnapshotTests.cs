using System.Reflection;
using System.Runtime.InteropServices;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DxgiAdapterSnapshotTests
{
    [Fact]
    public void Stable_inventory_is_published_only_after_exhaustion_and_a_final_current_read()
    {
        var order = new List<string>();
        var service = Service(() => { order.Add("current"); return true; }, index =>
        {
            order.Add(index.ToString());
            return index < 2 ? Row(index) : null;
        });
        var available = service.GetStatus();
        Assert.True(available.Available);
        Assert.Equal("dxgi", available.Source);
        Assert.Equal(new[] { "current", "0", "1", "2", "current" }, order);
        Assert.Equal(new[] { 1L, 2L }, available.Adapters.Select(adapter => adapter.DxgiLuid!.Value));
    }

    [Fact]
    public void Invalidated_factory_is_not_enumerated()
    {
        int probes = 0;
        var service = Service(() => false, _ => { probes++; return Row(0); });
        var result = service.GetStatus();
        Assert.False(result.Available);
        Assert.Empty(result.Adapters);
        Assert.Equal(0, result.TotalDedicatedVideoMemoryBytes);
        Assert.Equal("dxgi-error", result.Source);
        Assert.Equal(0, probes);
    }

    [Fact]
    public void Hotplug_during_one_factory_scan_cannot_publish_its_prior_LUID_or_capacity()
    {
        int current = 0;
        int reads = 0;
        var service = Service(() => ++current == 1, index =>
        {
            reads++;
            return index == 0 ? Row(index) : null;
        });
        var status = service.GetStatus();
        Assert.False(status.Available);
        Assert.Equal("dxgi-error", status.Source);
        Assert.Empty(status.Adapters);
        Assert.Equal(0, status.LargestDedicatedVideoMemoryBytes);
        Assert.False(GpuInventoryService.HasNvidiaAdapterWithDedicatedVram(status));
        Assert.Equal(2, current);
        Assert.Equal(2, reads);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(DxgiAdapterSnapshot.MaximumAdapters, true)]
    [InlineData(DxgiAdapterSnapshot.MaximumAdapters + 1, false)]
    public void Inventory_requires_an_exact_bounded_end_without_silently_truncating(int count, bool accepted)
    {
        var indexes = new List<int>();
        var result = Service(() => true, index =>
        {
            indexes.Add(index);
            return index < count ? Row(index) : null;
        }).GetStatus();
        Assert.Equal(accepted, result.Available);
        Assert.Equal(accepted ? count : 0, result.Adapters.Count);
        Assert.Equal(Enumerable.Range(0, Math.Min(count, DxgiAdapterSnapshot.MaximumAdapters) + 1), indexes);
    }

    [Fact]
    public void Descriptor_failure_preserves_no_preceding_rows()
    {
        var result = Service(() => true, index => index == 0 ? Row(index)
            : throw new InvalidDataException("Synthetic descriptor error.")).GetStatus();
        Assert.False(result.Available);
        Assert.Empty(result.Adapters);
        Assert.Equal("dxgi-error", result.Source);
    }

    [Fact]
    public void Native_factory_current_uses_preserved_Win32_BOOL_abi_without_invoking_it()
    {
        var type = typeof(DxgiGpuAdapterEnumerator).GetNestedType("IDXGIFactory1", BindingFlags.NonPublic)!;
        var method = type.GetMethod("IsCurrent")!;
        Assert.Equal(typeof(bool), method.ReturnType);
        Assert.True(method.MethodImplementationFlags.HasFlag(MethodImplAttributes.PreserveSig));
        Assert.Equal(UnmanagedType.Bool, method.ReturnParameter.GetCustomAttribute<MarshalAsAttribute>()!.Value);
    }

    private static GpuInventoryService Service(Func<bool> current, Func<int, GpuAdapterStatus?> read) =>
        new(new Factory(current, read), () => true);

    private sealed class Factory(Func<bool> current, Func<int, GpuAdapterStatus?> read) : IGpuAdapterEnumerator
    {
        public IReadOnlyList<GpuAdapterStatus> Enumerate() => DxgiAdapterSnapshot.Capture(current, read);
    }

    private static GpuAdapterStatus Row(int index) => new()
    {
        Index = index, DxgiLuid = index + 1L, Name = "Synthetic", VendorId = 0x10de,
        DeviceId = (uint)index, DedicatedVideoMemoryBytes = 1024, DriverVersion = "1.2.3.4"
    };
}
