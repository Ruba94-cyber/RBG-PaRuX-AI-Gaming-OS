using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateOfflineAssetAttributesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "px-offline-asset-fixture-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(FileAttributes.Offline)]
    [InlineData((FileAttributes)0x00040000)]
    [InlineData((FileAttributes)0x00400000)]
    [InlineData((FileAttributes)0)]
    public void A_deferred_ancestor_is_unconfirmed_before_reading_any_descendant(FileAttributes flag)
    {
        string final = Path.Combine(_root, "models", "cpu");
        Directory.CreateDirectory(final);
        var visited = new List<string>();
        var status = CorporatePackagePathObservation.InspectDirectoryChain(final, path =>
        {
            visited.Add(path);
            return FileAttributes.Directory | (path == _root ? flag : 0);
        });

        Assert.Equal(flag != 0 ? DirectoryObservation.Unconfirmed : DirectoryObservation.Ordinary, status);
        if (flag != 0) Assert.DoesNotContain(final, visited);
        else Assert.Equal(final, visited[^1]);
    }

    [Theory]
    [InlineData("ancestor", FileAttributes.Offline, true)]
    [InlineData("ancestor", (FileAttributes)0x00040000, true)]
    [InlineData("ancestor", (FileAttributes)0x00400000, true)]
    [InlineData("bundle-folder", FileAttributes.Offline, true)]
    [InlineData("bundle-folder", (FileAttributes)0x00040000, true)]
    [InlineData("bundle-folder", (FileAttributes)0x00400000, true)]
    [InlineData("executable", FileAttributes.Offline, true)]
    [InlineData("executable", (FileAttributes)0x00040000, true)]
    [InlineData("executable", (FileAttributes)0x00400000, true)]
    [InlineData("missing-executable", (FileAttributes)0, false)]
    [InlineData("ordinary", (FileAttributes)0, false)]
    public void Cpu_preflight_does_not_replace_a_deferred_newest_bundle(string location, FileAttributes flag, bool unavailable)
    {
        string runtime = Path.Combine(_root, "runtime");
        string older = Path.Combine(runtime, "llama.cpp-b10549-cpu");
        string newer = Path.Combine(runtime, "llama.cpp-b13035-cpu");
        string olderExe = Path.Combine(older, "llama-server.exe");
        string newerExe = Path.Combine(newer, "llama-server.exe");
        Directory.CreateDirectory(older);
        Directory.CreateDirectory(newer);
        File.WriteAllBytes(olderExe, new byte[4096]);
        CorporateCpuPackageFixture.WriteAppLocalDependencies(older);
        CorporateCpuPackageFixture.WriteAppLocalDependencies(newer);
        if (location != "missing-executable") File.WriteAllBytes(newerExe, new byte[4096]);

        var visited = new List<string>();
        var selected = BundledCpuRuntimeSelection.ObserveCorporate(runtime, "llama-server.exe", path =>
        {
            visited.Add(path);
            FileAttributes attributes = File.GetAttributes(path);
            return attributes | ((location == "ancestor" && path == _root) ||
                (location == "bundle-folder" && path == newer) ||
                (location == "executable" && path == newerExe) ? flag : 0);
        });

        Assert.Equal(unavailable ? CorporateCpuBundleState.Unconfirmed : CorporateCpuBundleState.Present, selected.State);
        if (unavailable)
        {
            Assert.Null(selected.Directory);
            Assert.DoesNotContain(olderExe, visited);
            if (location is "ancestor" or "bundle-folder") Assert.DoesNotContain(newerExe, visited);
        }
        else Assert.Equal(location == "missing-executable" ? older : newer, selected.Directory);
    }

    [Theory]
    [InlineData("root", FileAttributes.Offline)]
    [InlineData("root", (FileAttributes)0x00040000)]
    [InlineData("root", (FileAttributes)0x00400000)]
    [InlineData("marker", FileAttributes.Offline)]
    [InlineData("marker", (FileAttributes)0x00040000)]
    [InlineData("marker", (FileAttributes)0x00400000)]
    [InlineData("pinned-model", FileAttributes.Offline)]
    [InlineData("pinned-model", (FileAttributes)0x00040000)]
    [InlineData("pinned-model", (FileAttributes)0x00400000)]
    [InlineData("legacy-model", FileAttributes.Offline)]
    [InlineData("legacy-model", (FileAttributes)0x00040000)]
    [InlineData("legacy-model", (FileAttributes)0x00400000)]
    [InlineData("ordinary", (FileAttributes)0)]
    public void Deferred_marker_and_model_follow_existing_pinned_or_legacy_fallback_rules(string location, FileAttributes flag)
    {
        string models = Path.Combine(_root, "models");
        Directory.CreateDirectory(models);
        string marker = Path.Combine(models, ".corporate-default-model");
        string pinned = Path.Combine(models, "earlier.gguf");
        string alternative = Path.Combine(models, "later.gguf");
        var bytes = new byte[65536];
        "GGUF"u8.CopyTo(bytes);
        File.WriteAllBytes(pinned, bytes);
        File.WriteAllBytes(alternative, bytes);
        if (location != "legacy-model") File.WriteAllText(marker, "earlier.gguf");

        var visited = new List<string>();
        var actual = CorporateOfflineReadiness.ObserveChatModelCandidate(models, path =>
        {
            visited.Add(path);
            return File.GetAttributes(path) | ((location == "root" && path == models) ||
                (location == "marker" && path == marker) ||
                ((location is "pinned-model" or "legacy-model") && path == pinned) ? flag : 0);
        });

        if (location == "root")
        {
            Assert.True(actual.LocationUnconfirmed);
            Assert.Null(actual.Candidate);
            Assert.DoesNotContain(marker, visited);
        }
        else if (location is "marker" or "pinned-model")
        {
            Assert.True(actual.PinnedUnavailable);
            Assert.Null(actual.Candidate);
            Assert.DoesNotContain(alternative, visited);
            if (location == "marker") Assert.DoesNotContain(pinned, visited);
        }
        else
        {
            Assert.False(actual.PinnedUnavailable);
            Assert.False(actual.LocationUnconfirmed);
            Assert.Equal(location == "legacy-model" ? alternative : pinned, actual.Candidate);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
