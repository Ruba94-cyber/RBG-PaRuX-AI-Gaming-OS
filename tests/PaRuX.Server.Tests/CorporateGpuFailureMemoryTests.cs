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
