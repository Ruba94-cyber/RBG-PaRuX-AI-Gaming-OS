using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateGpuFailureMemoryTests
{
    [Fact]
    public void High_model_churn_retains_only_the_most_recent_failures()
    {
        CorporateGpuBackendPolicy.ResetForTests();
        try
        {
            var now = new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc);
            for (int i = 0; i < 258; i++)
                CorporateGpuBackendPolicy.MarkFailed($"model-{i}.gguf", now.AddMilliseconds(i));

            var check = now.AddSeconds(1);
            Assert.False(CorporateGpuBackendPolicy.RecentlyFailed("model-0.gguf", check));
            Assert.False(CorporateGpuBackendPolicy.RecentlyFailed("model-1.gguf", check));
            Assert.True(CorporateGpuBackendPolicy.RecentlyFailed("model-2.gguf", check));
            Assert.True(CorporateGpuBackendPolicy.RecentlyFailed("model-257.gguf", check));
        }
        finally { CorporateGpuBackendPolicy.ResetForTests(); }
    }

    [Fact]
    public void Refresh_extends_only_the_same_models_cooldown_without_evicting_another()
    {
        CorporateGpuBackendPolicy.ResetForTests();
        try
        {
            var now = new DateTime(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc);
            for (int i = 0; i < 256; i++)
                CorporateGpuBackendPolicy.MarkFailed($"model-{i}.gguf", now.AddMilliseconds(i));

            CorporateGpuBackendPolicy.MarkFailed("MODEL-0.GGUF", now.AddMinutes(1));
            Assert.True(CorporateGpuBackendPolicy.RecentlyFailed("model-1.gguf", now.AddMinutes(2)));
            Assert.False(CorporateGpuBackendPolicy.RecentlyFailed("model-1.gguf", now.AddMinutes(10).AddSeconds(1)));
            Assert.True(CorporateGpuBackendPolicy.RecentlyFailed("model-0.gguf", now.AddMinutes(10).AddSeconds(1)));
            Assert.False(CorporateGpuBackendPolicy.RecentlyFailed("model-0.gguf", now.AddMinutes(11)));
        }
        finally { CorporateGpuBackendPolicy.ResetForTests(); }
    }
}
