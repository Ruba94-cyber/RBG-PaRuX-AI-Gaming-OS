using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateExactModelIdentityTests
{
    [Fact]
    public void Same_basename_and_size_are_not_identity_for_a_corporate_model()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-exact-cpu-model-");
        try
        {
            string first = Path.Combine(temp.CreateSubdirectory("first").FullName, "same.gguf");
            string second = Path.Combine(temp.CreateSubdirectory("second").FullName, "same.gguf");
            File.WriteAllBytes(first, [1, 2, 3]);
            File.WriteAllBytes(second, [3, 2, 1]);
            Assert.Equal(new FileInfo(first).Length, new FileInfo(second).Length);
            Assert.False(LocalAiProcessManager.IsExactCorporateCpuModelPath(first, second));
            File.WriteAllBytes(second, [4, 5]);
            Assert.False(LocalAiProcessManager.IsExactCorporateCpuModelPath(first, second));
            Assert.True(LocalAiProcessManager.IsExactCorporateCpuModelPath(first,
                Path.Combine(temp.FullName, "first", ".", "..", "first", "same.gguf")));
            Assert.False(LocalAiProcessManager.IsExactCorporateCpuModelPath(first,
                Path.Combine(temp.FullName, "first", "Same.gguf")));
            if (OperatingSystem.IsWindows())
                Assert.True(LocalAiProcessManager.IsExactCorporateCpuModelPath(first,
                    char.ToLowerInvariant(first[0]) + first[1..]));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("same.gguf")]
    [InlineData("C:same.gguf")]
    [InlineData("invalid\0name.gguf")]
    public void Unproven_active_path_never_authorizes_reuse(string? active)
    {
        string selected = Path.Combine(Path.GetTempPath(), "fixture", "same.gguf");
        Assert.False(LocalAiProcessManager.IsExactCorporateCpuModelPath(active, selected));
        Assert.False(LocalAiProcessManager.IsExactCorporateCpuModelPath(active, active));
    }

    [Fact]
    public void Both_corporate_cpu_reuse_paths_require_exact_identity_before_health()
    {
        string relative = Path.Combine("src", "PaRuX.Server", "LocalAiProcessManager.cs");
        string? repository = AppContext.BaseDirectory;
        while (repository != null && !File.Exists(Path.Combine(repository, relative)))
            repository = Path.GetDirectoryName(repository);
        Assert.NotNull(repository);
        string code = File.ReadAllText(Path.Combine(repository, relative)).ReplaceLineEndings("\n");
        string cpuLaunch = code[code.IndexOf("private async Task<RuntimeResult> StartCorporateCpuTextAsync", StringComparison.Ordinal)..
            code.IndexOf("private static bool IsUsableCorporateTextGguf", StringComparison.Ordinal)];
        Assert.Contains("IsExactCorporateCpuModelPath(GetActiveTextModelPath(), remembered.FallbackModelPath)\n            && await IsTextHealthyAsync", cpuLaunch, StringComparison.Ordinal);
        Assert.Contains("IsExactCorporateCpuModelPath(GetActiveTextModelPath(), model)\n            && await IsTextHealthyAsync", cpuLaunch, StringComparison.Ordinal);
        Assert.DoesNotContain("ActiveProfileFile", cpuLaunch, StringComparison.Ordinal);
        Assert.DoesNotContain("PathsEqual(", cpuLaunch, StringComparison.Ordinal);
    }
}
