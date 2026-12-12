using System.Text.Json;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WindowsMsiGuideRuntimeContractTests
{
    [Theory]
    [InlineData("llama.cpp-vulkan")]
    [InlineData("llama.cpp-cuda13")]
    public void Guide_and_validation_paths_match_the_locked_server_payload(string artifactId)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        const string lockPath = "packaging/windows-baseline-runtime.lock.json";
        while (root is not null && !File.Exists(Path.Combine(root.FullName, lockPath))) root = root.Parent;
        Assert.NotNull(root);

        string Read(string path) => File.ReadAllText(Path.Combine(root.FullName, path));
        using JsonDocument manifest = JsonDocument.Parse(Read(lockPath));
        JsonElement row = Assert.Single(manifest.RootElement.GetProperty("artifacts").EnumerateArray(),
            item => item.GetProperty("id").GetString() == artifactId);
        string version = row.GetProperty("version").GetString()!;
        string path = row.GetProperty("destination").GetString()!;
        Assert.StartsWith("PaRuX.Server/runtime-baseline/", path, StringComparison.Ordinal);

        string guide = Read("docs/WINDOWS_MSI_RELEASE.md");
        Assert.Contains("llama.cpp " + version + "`", guide, StringComparison.Ordinal);
        string windowsPath = path.Replace('/', '\\');
        Assert.Contains(windowsPath, guide.Replace(@"\\", @"\"), StringComparison.Ordinal);
        Assert.Contains(path["PaRuX.Server/".Length..],
            Read("src/PaRuX.Server/BundledBaselineRuntimeBootstrap.cs"), StringComparison.Ordinal);
        if (artifactId == "llama.cpp-cuda13")
            Assert.Contains(windowsPath, Read("scripts/test-msi.ps1"), StringComparison.Ordinal);
    }
}
