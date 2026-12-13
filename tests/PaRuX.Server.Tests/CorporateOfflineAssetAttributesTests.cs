using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateOfflineAssetAttributesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "px-offline-asset-fixture-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Offline_ancestor_is_unconfirmed_before_reading_any_descendant(bool flagOffline)
    {
        string final = Path.Combine(_root, "models", "cpu");
        Directory.CreateDirectory(final);
        var visited = new List<string>();
        var status = CorporatePackagePathObservation.InspectDirectoryChain(final, path =>
        {
            visited.Add(path);
            return FileAttributes.Directory | (flagOffline && path == _root ? FileAttributes.Offline : 0);
        });

        Assert.Equal(flagOffline ? DirectoryObservation.Unconfirmed : DirectoryObservation.Ordinary, status);
        if (flagOffline) Assert.DoesNotContain(final, visited);
        else Assert.Equal(final, visited[^1]);
    }

    [Theory]
    [InlineData("ancestor", true)]
    [InlineData("bundle-folder", true)]
    [InlineData("executable", true)]
    [InlineData("missing-executable", false)]
    [InlineData("ordinary", false)]
    public void Cpu_preflight_does_not_replace_an_offline_newest_bundle(string location, bool unavailable)
    {
        string runtime = Path.Combine(_root, "runtime");
        string older = Path.Combine(runtime, "llama.cpp-b10549-cpu");
        string newer = Path.Combine(runtime, "llama.cpp-b13035-cpu");
        string olderExe = Path.Combine(older, "llama-server.exe");
        string newerExe = Path.Combine(newer, "llama-server.exe");
        Directory.CreateDirectory(older);
        Directory.CreateDirectory(newer);
        File.WriteAllBytes(olderExe, new byte[4096]);
        if (location != "missing-executable") File.WriteAllBytes(newerExe, new byte[4096]);

        var visited = new List<string>();
        var selected = BundledCpuRuntimeSelection.ObserveCorporate(runtime, "llama-server.exe", path =>
        {
            visited.Add(path);
            FileAttributes attributes = File.GetAttributes(path);
            return attributes | ((location == "ancestor" && path == _root) ||
                (location == "bundle-folder" && path == newer) ||
                (location == "executable" && path == newerExe) ? FileAttributes.Offline : 0);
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
    [InlineData("root")]
    [InlineData("marker")]
    [InlineData("pinned-model")]
    [InlineData("ordinary")]
    [InlineData("legacy-model")]
    public void Offline_marker_and_model_follow_existing_pinned_or_legacy_fallback_rules(string location)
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
                ((location is "pinned-model" or "legacy-model") && path == pinned) ? FileAttributes.Offline : 0);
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
