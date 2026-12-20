using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelHubGgufFitPresentationTests
{
    private static readonly string Revision = new('1', 40);
    private static readonly DateTime Now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
    private const long Gib = 1024L * 1024 * 1024;
    private const long TextBytes = 15_686_273_440;
    private const long ProjectorBytes = 1_664_293_760;

    [Fact]
    public void Text_weights_fit_below_raw_capacity_but_exact_companion_puts_vision_files_above_it()
    {
        ModelDownloadPlan plan = Plan();
        var result = ModelHubGgufFitPresentation.Inspect(plan, Pins(plan), Revision);
        Assert.Equal(TextBytes, result.TextWeightBytes);
        Assert.Equal(ProjectorBytes, result.ProjectorBytes);
        Assert.Equal(TextBytes + ProjectorBytes, result.VisionWeightBytes);
        Assert.True(TextBytes < 16 * Gib && result.VisionWeightBytes > 16 * Gib);

        string label = ModelHubGgufFitPresentation.DescribeVision(result, Nvidia(), false, Now);
        Assert.Contains("17,350,567,200 bytes", label);
        Assert.Contains("1,664,293,760-byte projector", label);
        Assert.Contains("The files alone exceed the selected adapter’s reported dedicated VRAM capacity.", label);
        Assert.Contains("Current VRAM headroom is unverified.", label);
        Assert.Contains("Vision runtime compatibility is unverified.", label);
        Assert.DoesNotContain("Fits GPU", label);
    }

    [Theory]
    [InlineData("missing-projector")]
    [InlineData("wrong-revision")]
    [InlineData("unverified-revision")]
    [InlineData("same-size-changed-sha")]
    [InlineData("wrong-companion-size")]
    [InlineData("unknown-companion-bytes")]
    [InlineData("unknown-companion-hash")]
    [InlineData("case-aliased-path")]
    [InlineData("ambiguous-projector-pin")]
    [InlineData("wrong-role")]
    [InlineData("inconsistent-text-only")]
    [InlineData("draft-is-not-projector")]
    [InlineData("additional-unreviewed-head")]
    public void Unproven_projector_does_not_change_base_weights_or_make_a_vision_claim(string scenario)
    {
        ModelDownloadPlan plan = Plan();
        var pins = Pins(plan);
        string? revision = Revision;
        switch (scenario)
        {
            case "missing-projector": plan.Projector = null; pins.RemoveAt(2); break;
            case "wrong-revision": revision = new('2', 40); break;
            case "unverified-revision": revision = null; break;
            case "same-size-changed-sha": pins[2].Sha256 = new('f', 64); break;
            case "wrong-companion-size": pins[2].SizeBytes++; break;
            case "unknown-companion-bytes": plan.Projector!.SizeBytes = 0; break;
            case "unknown-companion-hash": plan.Projector!.Sha256 = null; break;
            case "case-aliased-path": pins[2].Path = pins[2].Path.ToUpperInvariant(); break;
            case "ambiguous-projector-pin": pins[1].Path = pins[2].Path; break;
            case "wrong-role": plan.Projector!.Index = 3; break;
            case "inconsistent-text-only": plan.TextOnlyNote = "No matched companion."; break;
            case "draft-is-not-projector":
                plan.Projector!.FileName = "draft-dflash-q4.gguf";
                plan.Projector.RepoFilePath = pins[2].Path = "aux/draft-dflash-q4.gguf";
                break;
            case "additional-unreviewed-head":
                pins.Add(new() { Path = "aux/draft-dflash-q4.gguf", SizeBytes = 1_883_980_192, Sha256 = new('d', 64) });
                break;
        }

        var result = ModelHubGgufFitPresentation.Inspect(plan, pins, revision);
        Assert.Equal(TextBytes, result.TextWeightBytes);
        Assert.Null(result.ProjectorBytes);
        Assert.Null(result.VisionWeightBytes);
        string label = ModelHubGgufFitPresentation.DescribeVision(result, Nvidia(), true, Now);
        Assert.Contains("Manca un proiettore verificato", label);
        Assert.DoesNotContain("VRAM dedicata", label);
    }

    [Fact]
    public void Contradictory_or_missing_gpu_inventory_is_never_a_positive_current_fit()
    {
        var plan = Plan();
        var result = ModelHubGgufFitPresentation.Inspect(plan, Pins(plan), Revision);
        var hardware = Nvidia();
        hardware.GpuAdapters.Add(new() { Index = 1, Name = "Reference discrete", VendorId = 0x10DE,
            DedicatedVideoMemoryBytes = 16 * Gib });
        foreach (var host in new[] { hardware, null })
        {
            string label = ModelHubGgufFitPresentation.DescribeVision(result, host, false, Now);
            Assert.Contains("headroom is unverified", label);
            Assert.DoesNotContain("files alone exceed", label);
            Assert.DoesNotContain("Fits GPU", label);
        }
    }

    [Fact]
    public void Vision_pressure_uses_only_the_current_exact_adapter_status_and_never_certifies_runtime()
    {
        ModelDownloadPlan plan = Plan();
        var result = ModelHubGgufFitPresentation.Inspect(plan, Pins(plan), Revision);
        var hardware = Nvidia();
        hardware.AcceleratorProfile!.Vendor = "amd";
        hardware.AcceleratorProfile.Backend = "text-vulkan";
        hardware.AcceleratorProfile.InventorySource = "dxgi";
        hardware.AcceleratorProfile.DedicatedHeadroom = new(0, Now);
        hardware.GpuAdapters[0].VendorId = 0x1002;
        string current = ModelHubGgufFitPresentation.DescribeVision(result, hardware, false, Now);
        Assert.Contains("Dedicated VRAM budget remaining: 0 GiB", current);
        Assert.Contains("Vision runtime compatibility is unverified", current);
        string stale = ModelHubGgufFitPresentation.DescribeVision(result, hardware, false, Now.AddSeconds(31));
        Assert.DoesNotContain("Dedicated VRAM budget remaining:", stale);
        Assert.Contains("Current VRAM headroom is unverified", stale);
    }

    [Fact]
    public void Adding_companion_cannot_overflow_into_a_positive_footprint()
    {
        var plan = Plan();
        plan.Parts[0].SizeBytes = long.MaxValue - plan.Parts[1].SizeBytes;
        var result = ModelHubGgufFitPresentation.Inspect(plan, Pins(plan), Revision);
        Assert.Equal(long.MaxValue, result.TextWeightBytes);
        Assert.Null(result.VisionWeightBytes);
    }

    [Fact]
    public void Base_parts_reject_unknown_conflicting_auxiliary_and_overflowing_sizes()
    {
        foreach (string scenario in new[] { "duplicate-index", "draft", "missing", "overflow" })
        {
            var plan = Plan();
            switch (scenario)
            {
                case "duplicate-index": plan.Parts[1].Index = 1; break;
                case "draft":
                    plan.Parts[1].FileName = "draft-dflash-q4.gguf";
                    plan.Parts[1].RepoFilePath = "aux/draft-dflash-q4.gguf";
                    break;
                case "missing": plan.Parts[1].SizeBytes = 0; break;
                case "overflow": plan.Parts[0].SizeBytes = long.MaxValue; break;
            }
            Assert.Equal(0, ModelHubGgufFitPresentation.Inspect(plan, Pins(plan), Revision).TextWeightBytes);
        }
    }

    private static ModelDownloadPlan Plan() => new()
    {
        RepoId = "publisher/fixture", Revision = Revision, PartCount = 2,
        Parts = [Row("quant/weights-00001-of-00002.gguf", 1, 8_000_000_000, 'a'),
            Row("quant/weights-00002-of-00002.gguf", 2, TextBytes - 8_000_000_000, 'b')],
        Projector = Row("vision/mmproj-fixture-f16.gguf", 0, ProjectorBytes, 'c')
    };

    private static List<RecommendedModelPublisherFile> Pins(ModelDownloadPlan plan) =>
        plan.Parts.Append(plan.Projector!).Select(row => new RecommendedModelPublisherFile
        {
            Path = row.RepoFilePath, SizeBytes = row.SizeBytes, Sha256 = row.Sha256!
        }).ToList();

    private static ModelDownloadPlanFile Row(string path, int index, long bytes, char sha) => new()
    {
        RepoFilePath = path, FileName = path.Split('/')[^1], Index = index, SizeBytes = bytes,
        Sha256 = new(sha, 64)
    };

    private static RuntimeManagerHardwareStatus Nvidia() => new()
    {
        GpuInventoryAvailable = true, GpuInventorySource = "dxgi", GpuDetected = true, RamTotalBytes = 32 * Gib,
        GpuAdapters = [new() { Index = 0, Name = "Reference discrete", VendorId = 0x10DE, DedicatedVideoMemoryBytes = 16 * Gib }],
        AcceleratorProfile = new() { GpuPresent = true, AcceleratorEligible = true, Backend = "text-cuda", Vendor = "nvidia",
            AdapterName = "Reference discrete", DedicatedVideoMemoryBytes = 16 * Gib }
    };
}
