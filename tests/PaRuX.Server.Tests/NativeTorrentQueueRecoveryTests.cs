using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class NativeTorrentQueueRecoveryTests
{
    [Fact]
    public void Recovery_retains_one_active_owner_per_normalized_partial_path_without_starting_work()
    {
        using var root = new TestDirectory();
        string destination = Directory.CreateDirectory(Path.Combine(root.Path, "downloads")).FullName;
        string otherDestination = Directory.CreateDirectory(Path.Combine(root.Path, "elsewhere")).FullName;
        string nativeCache = Path.Combine(root.Path, "peer-cache");
        using var native = new EmbeddedTorrentTransport(() => false, nativeCache);
        using var http = new HttpClient();
        using var queue = new GameDownloadManager(http, () => false, _ => long.MaxValue, null, [], nativeTorrent: native);
        var first = Job('a', "title.zip", destination);
        var samePath = Job('b', "title.zip", Path.Combine(destination, "."));
        var caseOnly = Job('c', "TITLE.ZIP", destination);
        var otherFolder = Job('d', "title.zip", otherDestination);
        var otherFile = Job('e', "other.zip", destination);
        var ownAlias = Job('f', "own-alias.zip", Path.Combine(destination, "."));
        var unavailable = Job('1', "title.zip", Path.Combine(root.Path, "missing"));

        queue.RestoreDecodedNativeTorrentJobs([first, samePath, caseOnly, unavailable, otherFolder, otherFile, ownAlias]);

        var restored = queue.List().OrderBy(j => j.Id, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { first.Id, otherFolder.Id, otherFile.Id, ownAlias.Id }, restored.Select(j => j.Id));
        Assert.All(restored, job =>
        {
            Assert.Equal(GameDownloadStates.Paused, job.State);
            Assert.Equal(GamePostInstallStates.None, job.PostInstallState);
            Assert.Contains("Resume", job.Reason);
        });
        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
        Assert.Empty(Directory.EnumerateFileSystemEntries(otherDestination));
        Assert.False(Directory.Exists(nativeCache));
    }

    private static NativeTorrentRecoveryStore.Entry Job(char unique, string file, string directory)
    {
        string hash = new(unique, 40);
        return new(new string(unique, 32), GameDownloadKinds.Magnet, "magnet:?xt=urn:btih:" + hash,
            "synthetic fixture", file, directory, hash, null, 0, DateTime.UnixEpoch, 0, null);
    }

    private sealed class TestDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("parux-native-queue-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
