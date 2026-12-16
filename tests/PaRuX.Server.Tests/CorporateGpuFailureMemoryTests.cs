using System.Diagnostics;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateGpuFailureMemoryTests
{
    private static long At(double seconds) => (long)(Stopwatch.Frequency * seconds);

    private static GpuAdapterStatus Adapter(long? luid) => new()
    {
        Name = "Fixture Vulkan adapter",
        DxgiLuid = luid,
        VendorId = 0x10de,
        DedicatedVideoMemoryBytes = 8L * 1024 * 1024 * 1024,
    };

    [Fact]
    public void Both_Corporate_alternate_paths_share_post_verification_memory_and_keep_the_assignment_guard()
    {
        const string relative = "src/PaRuX.Server/LocalAiProcessManager.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string manager = File.ReadAllText(Path.Combine(root.FullName, relative));
        int helper = manager.IndexOf("async Task<string?> PickBundledCpuAlternateAsync()", StringComparison.Ordinal);
        Assert.True(helper >= 0);
        int verify = manager.IndexOf("ResolveForCurrentPackageAsync(", helper, StringComparison.Ordinal);
        int count = manager.IndexOf("if (alternates.Count != 0)", verify, StringComparison.Ordinal);
        int sample = manager.IndexOf("ram = CorporateRamSnapshot();", count, StringComparison.Ordinal);
        int ceiling = manager.IndexOf("memoryCeiling = ExecutionProfileStore.Current.Get(model)", sample, StringComparison.Ordinal);
        int replan = manager.IndexOf("memory = CorporateCpuMemoryPlanner.ForModel(model, ram, memoryCeiling)", ceiling, StringComparison.Ordinal);
        int recovered = manager.IndexOf("if (memory.Fits) return null;", replan, StringComparison.Ordinal);
        int alternate = manager.IndexOf("CorporateSmallModelFallback.Choose(alternates", recovered, StringComparison.Ordinal);
        int cold = manager.IndexOf("await PickBundledCpuAlternateAsync()", alternate, StringComparison.Ordinal);
        int vulkan = manager.IndexOf("await TryStartCorporateVulkanAsync(", cold, StringComparison.Ordinal);
        int afterVulkan = manager.IndexOf("await PickBundledCpuAlternateAsync()", vulkan, StringComparison.Ordinal);
        Assert.True(helper >= 0 && helper < verify && verify < count && count < sample && sample < ceiling
            && ceiling < replan && replan < recovered && recovered < alternate && alternate < cold
            && cold < vulkan && vulkan < afterVulkan);
        Assert.Contains("IsUnassignedPackageDefault(model)", manager[verify..count]);
        Assert.Contains("IsUnassignedPackageDefault(model)", manager[replan..recovered]);
        Assert.Contains("IsUnassignedPackageDefault(model)", manager[alternate..cold]);
    }

    [Fact]
    public void High_model_churn_retains_only_the_most_recent_failures()
    {
        CorporateGpuBackendPolicy.ResetForTests();
        try
        {
            var adapter = Adapter(17);
            for (int i = 0; i < 258; i++)
                CorporateGpuBackendPolicy.MarkFailed($"model-{i}.gguf", adapter, At(i / 1000d));

            var check = At(1);
            Assert.False(CorporateGpuBackendPolicy.RecentlyFailed("model-0.gguf", adapter, check));
            Assert.False(CorporateGpuBackendPolicy.RecentlyFailed("model-1.gguf", adapter, check));
            Assert.True(CorporateGpuBackendPolicy.RecentlyFailed("model-2.gguf", adapter, check));
            Assert.True(CorporateGpuBackendPolicy.RecentlyFailed("model-257.gguf", adapter, check));
        }
        finally { CorporateGpuBackendPolicy.ResetForTests(); }
    }

    [Fact]
    public void Refresh_extends_only_the_same_models_cooldown_without_evicting_another()
    {
        CorporateGpuBackendPolicy.ResetForTests();
        try
        {
            var adapter = Adapter(17);
            for (int i = 0; i < 256; i++)
                CorporateGpuBackendPolicy.MarkFailed($"model-{i}.gguf", adapter, At(i / 1000d));

            CorporateGpuBackendPolicy.MarkFailed("MODEL-0.GGUF", adapter, At(60));
            Assert.True(CorporateGpuBackendPolicy.RecentlyFailed("model-1.gguf", adapter, At(120)));
            Assert.False(CorporateGpuBackendPolicy.RecentlyFailed("model-1.gguf", adapter, At(601)));
            Assert.True(CorporateGpuBackendPolicy.RecentlyFailed("model-0.gguf", adapter, At(601)));
            Assert.False(CorporateGpuBackendPolicy.RecentlyFailed("model-0.gguf", adapter, At(660)));
        }
        finally { CorporateGpuBackendPolicy.ResetForTests(); }
    }
    [Fact]
    public void A_confirmed_replacement_can_be_considered_but_returning_failed_adapter_stays_on_cpu()
    {
        CorporateGpuBackendPolicy.ResetForTests();
        try
        {
            var original = Adapter(1);
            // Even the same model/name can represent two different physical adapters.
            var replacement = Adapter(2);
            var unconfirmed = Adapter(null);
            const string model = "offline-model.gguf";
            CorporateGpuBackendPolicy.MarkFailed(model, original, At(1));

            CorporateGpuBackendPolicy.Backend Decide(GpuAdapterStatus? adapter, double when) =>
                CorporateGpuBackendPolicy.Decide(true, null, true,
                    new GpuInventoryStatus { Available = true, Adapters = adapter is null ? [] : [adapter] },
                    selected => CorporateGpuBackendPolicy.RecentlyFailed(model, selected, At(when))).Backend;

            Assert.Equal(CorporateGpuBackendPolicy.Backend.Cpu, Decide(original, 2));
            Assert.Equal(CorporateGpuBackendPolicy.Backend.Cpu, Decide(null, 3));
            Assert.Equal(CorporateGpuBackendPolicy.Backend.Vulkan, Decide(replacement, 4));
            Assert.Equal(CorporateGpuBackendPolicy.Backend.Cpu, Decide(unconfirmed, 5));
            Assert.Equal(CorporateGpuBackendPolicy.Backend.Cpu, Decide(original, 6));
            Assert.Equal(CorporateGpuBackendPolicy.Backend.Vulkan, Decide(original, 601));
        }
        finally { CorporateGpuBackendPolicy.ResetForTests(); }
    }

    [Fact]
    public void An_unidentified_previous_failure_cannot_prove_that_a_known_current_adapter_is_different()
    {
        CorporateGpuBackendPolicy.ResetForTests();
        try
        {
            CorporateGpuBackendPolicy.MarkFailed("offline-model.gguf", Adapter(null), At(1));
            Assert.True(CorporateGpuBackendPolicy.RecentlyFailed("offline-model.gguf", Adapter(1), At(2)));
            Assert.True(CorporateGpuBackendPolicy.RecentlyFailed("offline-model.gguf", Adapter(null), At(2)));
            Assert.False(CorporateGpuBackendPolicy.RecentlyFailed("other.gguf", Adapter(1), At(2)));
            Assert.False(CorporateGpuBackendPolicy.RecentlyFailed("offline-model.gguf", Adapter(1), At(601)));
        }
        finally { CorporateGpuBackendPolicy.ResetForTests(); }
    }

    [Fact]
    public void A_zero_luid_has_the_same_conservative_cooldown_as_an_unobserved_identity()
    {
        CorporateGpuBackendPolicy.ResetForTests();
        try
        {
            const string model = "offline-model.gguf";
            CorporateGpuBackendPolicy.MarkFailed(model, Adapter(0), At(1));
            Assert.True(CorporateGpuBackendPolicy.RecentlyFailed(model, Adapter(1), At(2)));
            CorporateGpuBackendPolicy.ResetForTests();
            CorporateGpuBackendPolicy.MarkFailed(model, Adapter(1), At(3));
            Assert.True(CorporateGpuBackendPolicy.RecentlyFailed(model, Adapter(0), At(4)));
            Assert.False(CorporateGpuBackendPolicy.RecentlyFailed(model, Adapter(2), At(4)));
        }
        finally { CorporateGpuBackendPolicy.ResetForTests(); }
    }

    [Fact]
    public void Selection_passes_the_actual_highest_ranked_adapter_not_its_enumeration_neighbour()
    {
        var selected = Adapter(1);
        var other = Adapter(2);
        other.DedicatedVideoMemoryBytes /= 2;
        var inventory = new GpuInventoryStatus { Available = true, Adapters = [other, selected] };
        var decision = CorporateGpuBackendPolicy.Decide(true, null, true, inventory, candidate =>
        {
            Assert.Same(selected, candidate);
            return true;
        });
        Assert.Equal(CorporateGpuBackendPolicy.Backend.Cpu, decision.Backend);
    }
}
