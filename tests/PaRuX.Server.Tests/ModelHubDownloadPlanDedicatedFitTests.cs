using System.Reflection;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelHubDownloadPlanDedicatedFitTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private static readonly DateTime Now = new(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("amd", false, 0, 0, "Not enough GPU/RAM headroom at the check", "0 GiB")]
    [InlineData("intel", true, 0, 0, "Margine GPU/RAM insufficiente al controllo", "0 GiB")]
    [InlineData("amd", false, 0, 8, "CPU/RAM only", "0 GiB")]
    [InlineData("intel", true, 8, 0, "Entra comodamente nella GPU", "8 GiB")]
    public void The_final_review_keeps_capacity_and_dated_pressure_separate(string vendor, bool italian,
        int freeGiB, int ramGiB, string expectation, string amount)
    {
        var hardware = Hardware(vendor, freeGiB, ramGiB);
        Assert.Equal(ModelFitVerdict.Fits, ModelHardwareFitEstimator.Estimate(4 * GiB, hardware).Verdict);
        string label = Assert.IsType<string>(Review(4 * GiB, hardware, italian, Now));
        Assert.Contains(expectation, label);
        Assert.Contains(amount, label);
        Assert.Contains(italian ? "16/12/2026 10:00:00 UTC" : "2026-12-16 10:00:00 UTC", label);
        Assert.Equal(16 * GiB, hardware.AcceleratorProfile!.DedicatedVideoMemoryBytes);
    }

    [Fact]
    public void Fit_uses_the_complete_plan_weight_bytes_not_one_shard()
    {
        var hardware = Hardware("amd", 3, 0);
        Assert.Contains("Comfortable GPU fit", Review(GiB, hardware, false, Now));
        Assert.Contains("Not enough GPU/RAM headroom", Review(8 * GiB, hardware, false, Now));
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("future")]
    [InlineData("unknown-bytes")]
    [InlineData("legacy")]
    [InlineData("no-sample")]
    [InlineData("wrong-backend")]
    [InlineData("uma")]
    public void Unusable_observation_leaves_no_status_check_label(string scenario)
    {
        var hardware = Hardware("amd", 0, 0);
        DateTime reviewedUtc = Now;
        long bytes = GiB;
        switch (scenario)
        {
            case "expired": reviewedUtc = Now.AddSeconds(30).AddTicks(1); break;
            case "future": reviewedUtc = Now.AddTicks(-1); break;
            case "unknown-bytes": bytes = 0; break;
            case "legacy": hardware.AcceleratorProfile = null; break;
            case "no-sample": hardware.AcceleratorProfile!.DedicatedHeadroom = null; break;
            case "wrong-backend": hardware.AcceleratorProfile!.Backend = "text-cuda"; break;
            case "uma": hardware.AcceleratorProfile!.SharedMemoryPrimary = true; break;
        }
        Assert.Null(Review(bytes, hardware, false, reviewedUtc));
    }

    [Fact]
    public void Exact_plan_review_offers_dated_evidence_before_existing_consent_and_dispatch()
    {
        string source = ViewSource();
        int review = source.IndexOf("private async Task ChooseQuantChoiceAsync(", StringComparison.Ordinal);
        int end = source.IndexOf("private async Task ", review + 25, StringComparison.Ordinal);
        string method = source[review..end];
        int evidence = method.IndexOf("ModelDiscoverPolicy.DownloadPlanDedicatedFitLabel(\n                footprints.TextWeightBytes, _hardware, StartItalian, fitReviewedUtc)", StringComparison.Ordinal);
        int display = method.IndexOf("Text = observedTextFit", StringComparison.Ordinal);
        int dialog = method.IndexOf("await planDialog.ShowAsync()", StringComparison.Ordinal);
        int consent = method.IndexOf("ConfirmAndStartAtRevisionAsync(", StringComparison.Ordinal);
        int dispatch = method.IndexOf("StartDownloadPlanAsync(", StringComparison.Ordinal);
        Assert.True(evidence >= 0 && display > evidence && dialog > display && consent > dialog && dispatch > consent);
        Assert.Contains("if (observedTextFit is not null)", method);
        Assert.Contains("Text-only capacity estimate: ", method);
        Assert.Contains("ModelHubGgufFitPresentation.DescribeVision(footprints, _hardware, StartItalian, fitReviewedUtc)", method);
        Assert.Contains("planContent.Children.Add(visionEstimate);", method[..dialog]);
        Assert.DoesNotContain("observedTextFit", method[dialog..]);
    }

    private static string? Review(long bytes, RuntimeManagerHardwareStatus hardware, bool italian, DateTime now)
    {
        MethodInfo? review = typeof(ModelDiscoverPolicy).GetMethod("DownloadPlanDedicatedFitLabel",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(review);
        return (string?)review!.Invoke(null, [bytes, hardware, italian, now]);
    }

    private static string ViewSource()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", "ModelHubView.cs");
            if (File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")) && File.Exists(path)) return File.ReadAllText(path);
        }
        throw new DirectoryNotFoundException("PaRuX checkout not found.");
    }

    private static RuntimeManagerHardwareStatus Hardware(string vendor, int remainingGiB, int ramGiB) => new()
    {
        GpuInventoryAvailable = true, GpuInventorySource = "dxgi",
        RamTotalBytes = 32 * GiB, RamAvailableBytes = ramGiB * GiB, VramFreeMib = 16 * 1024,
        GpuAdapters = [new() { Index = 0, Name = "Reference discrete", VendorId = vendor == "amd" ? 0x1002u : 0x8086u,
            DedicatedVideoMemoryBytes = 16 * GiB }],
        AcceleratorProfile = new() { GpuPresent = true, AcceleratorEligible = true,
            InventorySource = "dxgi", Backend = "text-vulkan", Vendor = vendor, AdapterName = "Reference discrete",
            DedicatedVideoMemoryBytes = 16 * GiB,
            DedicatedHeadroom = new(remainingGiB * GiB, Now) }
    };
}
