using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GpuTelemetryIndexCustodyTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(true, "different")]
    [InlineData(false, "different")]
    [InlineData(true, "identical")]
    [InlineData(true, "shifted")]
    [InlineData(false, "shifted")]
    [InlineData(true, "missing-name")]
    [InlineData(false, "index-only")]
    [InlineData(true, "numeric-alias")]
    [InlineData(true, "third-row")]
    public void Ambiguous_index_never_contributes_capacity_and_order_does_not_matter(bool rich, string collision)
    {
        string suspect = Row(1, "GPU candidate", rich, capacity: 32000, capability: "12.0");
        string other = collision switch
        {
            "identical" => suspect,
            "shifted" => "1, malformed sibling, shifted",
            "missing-name" => Row(1, "", rich, 12000, "8.9"),
            "index-only" => "1",
            "numeric-alias" => "0" + Row(1, "GPU alias", rich, 12000, "8.9"),
            _ => Row(1, "GPU conflicting", rich, 12000, "8.9")
        };
        string unrelated = Row(4, "Unrelated GPU", rich, 16000, "8.9");
        string third = collision == "third-row" ? "\n" + suspect : "";
        foreach (string raw in new[] { suspect + "\n" + other, other + "\r\n" + suspect })
        {
            var result = GpuPerformanceTelemetryService.ParseRows(raw + third + "\n" + unrelated, rich, Now);
            var device = Assert.Single(result);
            Assert.Equal(4, device.Index);
            Assert.Equal(16000, device.MemoryTotalMib);
            Assert.Equal(Now, device.SampledUtc);
            Assert.False(GpuPerformanceTelemetryService.IsBlackwellCapable(result));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Genuinely_distinct_indices_keep_independent_rows_even_with_the_same_name(bool rich)
    {
        string raw = Row(9, "Same GPU name", rich, 16000, "8.9") + "\n" +
            Row(3, "Same GPU name", rich, 32000, "12.0") + "\n" +
            "not a device index" + "\n" + "4, truncated";
        var devices = GpuPerformanceTelemetryService.ParseRows(raw, rich, Now);
        Assert.Equal(new[] { 3, 9 }, devices.Select(d => d.Index));
        Assert.Equal(new int?[] { 32000, 16000 }, devices.Select(d => d.MemoryTotalMib));
        Assert.Equal(rich, GpuPerformanceTelemetryService.IsBlackwellCapable(devices));
    }

    private static string Row(int index, string name, bool rich, int capacity, string capability) =>
        $"{index}, {name}, {capacity}, 1000, 5000, 25, 50, 180, 2400" + (rich ? ", " + capability : "");
}
