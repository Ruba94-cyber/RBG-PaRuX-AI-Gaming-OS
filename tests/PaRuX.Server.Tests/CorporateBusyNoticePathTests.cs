using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Source contract: both Corporate launch paths must publish the busy admission. The live check is the Corporate
/// acceptance low-memory stage; the GPU path once returned early and the owner-required notice never appeared.</summary>
public sealed class CorporateBusyNoticePathTests
{
    [Fact]
    public void Both_the_gpu_and_the_cpu_launch_publish_the_busy_admission()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Directory.Build.props"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        string source = File.ReadAllText(Path.Combine(dir!, "src", "PaRuX.Server", "LocalAiProcessManager.cs"));

        Assert.Contains("_corporateBusyAdmission = memory.Busy;", source, StringComparison.Ordinal);
        Assert.Contains("_corporateBusyAdmission = result.Success && memory.Busy;", source, StringComparison.Ordinal);
        int gpuReturn = source.IndexOf("return new RuntimeResult(true, gpuResult.Message + gpuNotice + fallbackNotice", StringComparison.Ordinal);
        Assert.True(gpuReturn > 0);
        Assert.Contains("CorporateMemoryMessages.Busy", source.Substring(gpuReturn, 300), StringComparison.Ordinal);
    }
}
