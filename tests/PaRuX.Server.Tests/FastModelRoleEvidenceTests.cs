using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class FastModelRoleEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("parux-fast-model-fixture-");
    private readonly RuntimeHardwareProfile _profile = new(true, true, "text-cuda", "nvidia", "Fixture GPU",
        16L << 30, 0, 32L << 30, false, "dxgi")
    { SelectedDxgiLuid = 5432, SelectedDxgiDeviceId = 0x1234 };

    private ManagedModelInfo Make(string name, int bytes)
    {
        string path = Path.Combine(_temp.FullName, name);
        File.WriteAllBytes(path, new byte[bytes]);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var file = new FileInfo(path);
        return new ManagedModelInfo { FilePath = path, FileName = name, SizeBytes = file.Length,
            LastWriteTimeUtc = file.LastWriteTimeUtc };
    }

    private static GpuInventoryStatus Inventory(long? luid = 5432) => new()
    {
        Available = true, Source = "dxgi", Adapters = [new GpuAdapterStatus { Name = "Fixture GPU", VendorId = 0x10DE,
            DeviceId = 0x1234, DxgiLuid = luid, DedicatedVideoMemoryBytes = 16L << 30 }]
    };

    private static ModelBenchmarkSummary Saved(ManagedModelInfo model, double rate) => new()
    {
        ModelPath = model.FilePath, SizeBytes = model.SizeBytes, ObservedModelWriteUtc = model.LastWriteTimeUtc,
        ObservedInputFileStamp = ModelBenchmarkInput.ReadSingleFileObservation(new FileInfo(model.FilePath)),
        LastMeasuredUtc = model.LastWriteTimeUtc.AddDays(1), Backend = "CUDA", HardwareKey = "CUDA | Fixture GPU",
        ReportedBenchBuild = "llama-bench-v1:77777777:1100",
        CompletedRunCount = 1, AverageTokensPerSecond = rate, MeasuredGeneratedTokens = 128, MeasuredRepetitions = 3
    };

    [Fact]
    public void Comparable_speed_ranks_exact_fitting_files_but_cannot_replace_the_gpu_tier()
    {
        var small = Make("small.gguf", 3);
        var fast = Make("fast.gguf", 8);
        var ramOnly = Make("ram-only.gguf", 10);
        var result = ModelRoleAutoAssigner.SelectFastRole([(small, true), (fast, true), (ramOnly, false)],
            _profile, Inventory(), [Saved(small, 22), Saved(fast, 52), Saved(ramOnly, 1000)]);
        Assert.Same(fast, result.Model);
        Assert.Equal(52, result.SavedRate);
    }

    [Theory]
    [InlineData("llama-bench-v1:77777777:1100", true)]
    [InlineData("llama-bench-v1:88888888:1101", false)]
    [InlineData(null, false)]
    public void Fast_role_does_not_compare_explicitly_different_or_mixed_build_observations(string? other, bool eligible)
    {
        var small = Make("small.gguf", 3);
        var fast = Make("fast.gguf", 8);
        var one = Saved(small, 22);
        var two = Saved(fast, 52);
        one.ReportedBenchBuild = "llama-bench-v1:77777777:1100";
        two.ReportedBenchBuild = other;
        var result = ModelRoleAutoAssigner.SelectFastRole([(small, true), (fast, true)], _profile, Inventory(), [one, two]);
        Assert.Same(eligible ? fast : small, result.Model);
        Assert.Equal(eligible ? (double?)52 : null, result.SavedRate);
    }

    [Theory]
    [InlineData(22, 52, 52, 1, true, 0)]
    [InlineData(22, 22, 52, 2, false, 0)]
    [InlineData(52, 22, 52, 0, true, 0)]
    [InlineData(22, 22, 52, 2, true, 52)]
    public void Comparable_speed_tie_only_applies_at_the_maximum_and_prefers_the_smaller_tied_file(
        double smallRate, double midRate, double largeRate, int expectedWinner, bool expectedTie, double extraRate)
    {
        var small = Make("small.gguf", 3);
        var mid = Make("mid.gguf", 8);
        var large = Make("large.gguf", 12);
        var models = new List<(ManagedModelInfo, bool)> { (large, true), (small, true), (mid, true) };
        var observations = new List<ModelBenchmarkSummary> { Saved(mid, midRate), Saved(large, largeRate), Saved(small, smallRate) };
        if (extraRate > 0)
        {
            var extra = Make("extra.gguf", 16);
            models.Add((extra, true));
            observations.Add(Saved(extra, extraRate));
        }

        var result = ModelRoleAutoAssigner.SelectFastRole(models, _profile, Inventory(), observations);

        Assert.Same(new[] { small, mid, large }[expectedWinner], result.Model);
        Assert.Equal(52, result.SavedRate);
        Assert.Equal(expectedTie, result.TiedAtTop);
        if (expectedTie)
        {
            Assert.StartsWith("Tied for the highest saved llama-bench decode rate", result.Reason);
            Assert.Contains("selected the smallest among the tied files", result.Reason);
        }
        else
            Assert.StartsWith("Highest saved llama-bench decode rate", result.Reason);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("legacy-builds")]
    [InlineData("blank-builds")]
    [InlineData("device")]
    [InlineData("backend")]
    [InlineData("workload")]
    [InlineData("repetitions")]
    [InlineData("changed-file")]
    [InlineData("other-path")]
    [InlineData("changed-snapshot")]
    [InlineData("no-bound-file")]
    [InlineData("other-creation-stamp")]
    [InlineData("retargeted-luid")]
    [InlineData("retargeted-device-id")]
    [InlineData("unconfirmed-luid")]
    [InlineData("unconfirmed-device-id")]
    [InlineData("duplicate")]
    [InlineData("same-label")]
    [InlineData("hybrid")]
    [InlineData("multiple-cuda")]
    [InlineData("unknown-vendor")]
    [InlineData("wrong-vendor")]
    [InlineData("no-observed-memory")]
    [InlineData("uniform-other-workload")]
    [InlineData("uniform-other-repetitions")]
    [InlineData("no-observation")]
    [InlineData("future")]
    [InlineData("infinite")]
    [InlineData("split")]
    public void Incomplete_or_mixed_cohorts_leave_size_based_selection_without_speed_credit(string variation)
    {
        var small = Make("small.gguf", 3);
        var fast = Make("fast.gguf", 8);
        var fastSaved = Saved(fast, 52);
        var smallSaved = Saved(small, 22);
        var observations = new List<ModelBenchmarkSummary> { smallSaved, fastSaved };
        var inventory = Inventory();
        switch (variation)
        {
            case "unknown": observations.Remove(smallSaved); break;
            case "legacy-builds": smallSaved.ReportedBenchBuild = fastSaved.ReportedBenchBuild = null; break;
            case "blank-builds": smallSaved.ReportedBenchBuild = fastSaved.ReportedBenchBuild = " "; break;
            case "device": fastSaved.HardwareKey = "CUDA | Other GPU"; break;
            case "backend": fastSaved.Backend = "Vulkan"; break;
            case "workload": fastSaved.MeasuredGeneratedTokens = 64; break;
            case "repetitions": fastSaved.MeasuredRepetitions = 5; break;
            case "changed-file": File.SetLastWriteTimeUtc(fast.FilePath, fast.LastWriteTimeUtc.AddHours(1)); break;
            case "other-path": fastSaved.ModelPath += ".copy"; break;
            case "changed-snapshot": fastSaved.ObservedModelWriteUtc = fast.LastWriteTimeUtc.AddHours(1); break;
            case "no-bound-file": fastSaved.ObservedInputFileStamp = null; break;
            case "other-creation-stamp":
                fastSaved.ObservedInputFileStamp = ModelBenchmarkInput.SingleFileObservation(fast.SizeBytes,
                    fast.LastWriteTimeUtc, File.GetCreationTimeUtc(fast.FilePath).AddTicks(1));
                break;
            case "retargeted-luid": inventory = Inventory(5433); break;
            case "retargeted-device-id": inventory.Adapters[0].DeviceId++; break;
            case "unconfirmed-luid": inventory = Inventory(null); break;
            case "unconfirmed-device-id": inventory.Adapters[0].DeviceId = 0; break;
            case "duplicate": observations.Add(fastSaved); break;
            case "same-label": inventory.Adapters.Add(new GpuAdapterStatus { Name = "fixture gpu" }); break;
            case "hybrid": inventory.Adapters.Add(new GpuAdapterStatus { Name = "Integrated AMD", VendorId = 0x1002, SharedSystemMemoryBytes = 8L << 30 }); break;
            case "multiple-cuda": inventory.Adapters.Add(new GpuAdapterStatus { Name = "Other GPU", VendorId = 0x10DE, DedicatedVideoMemoryBytes = 8L << 30 }); break;
            case "unknown-vendor": inventory.Adapters[0].VendorId = 0; break;
            case "wrong-vendor": inventory.Adapters[0].VendorId = 0x1002; break;
            case "no-observed-memory": inventory.Adapters[0].DedicatedVideoMemoryBytes = 0; break;
            case "uniform-other-workload": smallSaved.MeasuredGeneratedTokens = fastSaved.MeasuredGeneratedTokens = 64; break;
            case "uniform-other-repetitions": smallSaved.MeasuredRepetitions = fastSaved.MeasuredRepetitions = 5; break;
            case "no-observation": fastSaved.CompletedRunCount = 0; break;
            case "future": fastSaved.LastMeasuredUtc = DateTime.UtcNow.AddDays(1); break;
            case "infinite": fastSaved.AverageTokensPerSecond = double.PositiveInfinity; break;
            case "split": fast.SplitSet = new ManagedModelSplitInfo { Complete = true }; break;
        }

        var result = ModelRoleAutoAssigner.SelectFastRole([(fast, true), (small, true)], _profile, inventory, observations);
        Assert.Same(small, result.Model);
        Assert.Null(result.SavedRate);
        Assert.False(result.TiedAtTop);
    }

    [Fact]
    public void Vulkan_single_known_vendor_accepts_matched_evidence_but_hybrid_does_not()
    {
        var small = Make("small.gguf", 3);
        var fast = Make("fast.gguf", 8);
        var a = Saved(small, 22);
        var b = Saved(fast, 52);
        a.Backend = b.Backend = "Vulkan";
        a.HardwareKey = b.HardwareKey = "Vulkan | Fixture GPU";
        var profile = _profile with { Backend = "text-vulkan", Vendor = "amd" };
        var inventory = Inventory();
        inventory.Adapters[0].VendorId = 0x1002;
        inventory.Adapters.Add(new GpuAdapterStatus { IsSoftware = true, Name = "Software" });
        var result = ModelRoleAutoAssigner.SelectFastRole([(small, true), (fast, true)], profile, inventory, [a, b]);
        Assert.Same(fast, result.Model);
        Assert.Equal(52, result.SavedRate);
        inventory.Adapters[1].IsSoftware = false;
        result = ModelRoleAutoAssigner.SelectFastRole([(small, true), (fast, true)], profile, inventory, [a, b]);
        Assert.Same(small, result.Model);
        Assert.Null(result.SavedRate);
    }

    [Fact]
    public void Passing_no_benchmarks_retains_the_existing_smallest_fitting_default()
    {
        var small = Make("small.gguf", 3);
        var fast = Make("fast.gguf", 8);
        var picked = ModelRoleAutoAssigner.SelectFastRole([(fast, true), (small, true)], _profile, Inventory(), null);
        Assert.Same(small, picked.Model);
        Assert.Null(picked.SavedRate);
        Assert.False(picked.TiedAtTop);
        Assert.Contains("comparable speed unavailable", picked.Reason);
    }

    [Fact]
    public void Owner_route_supplies_benchmark_summaries_only_to_default_standard_fast_selection()
    {
        string root = FindRoot();
        string program = File.ReadAllText(Path.Combine(root, "src/PaRuX.Server/Program.cs"));
        int first = program.IndexOf("app.MapPost(\"/api/v1/models/roles/auto-assign\"", StringComparison.Ordinal);
        int last = program.IndexOf("}).RequireDesktopOwner();", first, StringComparison.Ordinal);
        Assert.True(last > first);
        string ownerEndpoint = program[first..last];
        Assert.Contains("IReadOnlyList<ModelBenchmarkSummary>? saved = null;", ownerEndpoint);
        Assert.Contains("saved = benchmarks.ListModels()", ownerEndpoint);
        Assert.Contains("catch (Exception ex) when (ex is not OperationCanceledException) { }", ownerEndpoint);
        Assert.Contains("AutoAssignRoles(localModels, status, gpu, saved)", ownerEndpoint);
        string assigner = File.ReadAllText(Path.Combine(root, "src/PaRuX.Server/ModelRoleAutoAssigner.cs"));
        Assert.Contains("SelectFastRole(scoredModels.Where(m => m.ContentProfile == ModelContentProfileIds.Standard)", assigner);
        Assert.Contains("TrySetAutoAssignedRoleOverride", assigner);
        string maintenance = File.ReadAllText(Path.Combine(root, "src/PaRuX.Server/AutoMaintenanceHostedService.cs"));
        Assert.Contains("AutoAssignRoles(installed, snap.RuntimeStatus, snap.Gpu)", maintenance);
    }

    private static string FindRoot()
    {
        for (DirectoryInfo? path = new(Directory.GetCurrentDirectory()); path != null; path = path.Parent)
            if (File.Exists(Path.Combine(path.FullName, "PaRuX.sln"))) return path.FullName;
        throw new DirectoryNotFoundException("PaRuX source checkout unavailable.");
    }

    public void Dispose() => _temp.Delete(recursive: true);
}
