using System.Reflection;
using System.Runtime.InteropServices;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DxgiMemoryObservationTests
{
    private static readonly DateTime ObservedUtc = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly GpuAdapterMemorySample Budget = new(0x1002, 123, "Synthetic", 100, 99, 0, ObservedUtc, 1);
    private static readonly KeyValuePair<string, long>[] ZeroCounter = [new("luid_0x00000000_0x00000001_phys_0", 0)];

    [Fact]
    public void Valid_zero_and_original_time_survive_while_one_unsupported_adapter_has_no_sample()
    {
        var calls = new List<string>();
        var observations = DxgiMemoryObservation.Capture(
            () => { calls.Add("is-current"); return true; },
            index =>
            {
                calls.Add(index.ToString());
                return index switch
                {
                    0 => default, // enumerated adapter without a usable budget
                    1 => new(false, Budget),
                    _ => new(true)
                };
            },
            rows => { calls.Add("pdh"); Assert.Single(rows); return ZeroCounter; });
        Assert.Equal(new[] { "is-current", "0", "1", "2", "is-current", "pdh", "is-current" }, calls);
        var result = Assert.Single(observations);
        Assert.Equal(0L, result.SystemDedicatedUsageBytes);
        Assert.Equal(0L, result.CurrentUsageBytes);
        Assert.Equal(ObservedUtc, result.SampledUtc);
    }

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(2, 2, 0)]
    [InlineData(3, 2, 1)]
    public void Invalidated_factory_never_publishes_budget_from_any_observation_phase(
        int invalidAt, int expectedEnumerations, int expectedPdhReads)
    {
        int factoryChecks = 0, reads = 0, pdhReads = 0;
        Assert.Throws<InvalidDataException>(() => DxgiMemoryObservation.Capture(() => ++factoryChecks < invalidAt,
            index => { reads++; return index == 0 ? new(false, Budget) : new(true); },
            _ => { pdhReads++; return ZeroCounter; }));
        Assert.Equal(expectedEnumerations, reads);
        Assert.Equal(expectedPdhReads, pdhReads);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(DxgiAdapterSnapshot.MaximumAdapters, true)]
    [InlineData(DxgiAdapterSnapshot.MaximumAdapters + 1, false)]
    public void An_unsupported_slot_is_not_an_end_or_a_license_to_skip_the_bound(int count, bool completes)
    {
        int visits = 0, pdh = 0;
        IReadOnlyList<GpuAdapterMemorySample> Observe() => DxgiMemoryObservation.Capture(() => true,
            index => { visits++; return index < count ? default : new(true); },
            _ => { pdh++; return ZeroCounter; });
        if (completes) Assert.Empty(Observe());
        else Assert.Throws<InvalidDataException>(() => Observe());
        Assert.Equal(0, pdh);
        Assert.Equal(Math.Min(count, DxgiAdapterSnapshot.MaximumAdapters) + 1, visits);
    }

    [Fact]
    public void Unknown_pdh_is_not_zero_and_genuine_incomplete_enumeration_does_not_join_it()
    {
        var sample = Assert.Single(DxgiMemoryObservation.Capture(() => true,
            index => index == 0 ? new(false, Budget) : new(true), _ => null));
        Assert.Null(sample.SystemDedicatedUsageBytes);
        Assert.Throws<InvalidDataException>(() => DxgiMemoryObservation.Capture(() => true,
            index => index == 0 ? new(false, Budget) : throw new InvalidDataException("Incomplete synthetic inventory"),
            _ => throw new InvalidOperationException("PDH must not be used on an incomplete scan")));
    }

    [Fact]
    public void Native_memory_factory_current_uses_Win32_BOOL_without_invoking_it()
    {
        var type = typeof(DxgiGpuMemorySampler).GetNestedType("IDXGIFactory1", BindingFlags.NonPublic)!;
        var method = type.GetMethod("IsCurrent")!;
        Assert.Equal(typeof(bool), method.ReturnType);
        Assert.True(method.MethodImplementationFlags.HasFlag(MethodImplAttributes.PreserveSig));
        Assert.Equal(UnmanagedType.Bool, method.ReturnParameter.GetCustomAttribute<MarshalAsAttribute>()!.Value);
    }
}
