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

    [Theory]
    [InlineData("missing-row-id")]
    [InlineData("missing-info-hash")]
    [InlineData("old-http-kind")]
    [InlineData("missing-file-name")]
    [InlineData("missing-source")]
    [InlineData("truncated-sha")]
    [InlineData("changed-catalog-info-hash")]
    [InlineData("duplicate-row-id")]
    public void Incomplete_recovery_confirmation_keeps_valid_siblings_paused_without_claiming_rejected_job(string revision)
    {
        using var root = new TestDirectory();
        string destination = Directory.CreateDirectory(Path.Combine(root.Path, "downloads")).FullName;
        string nativeCache = Path.Combine(root.Path, "peer-cache");
        string notes = Path.Combine(destination, "notes.txt");
        File.WriteAllText(notes, "unrelated fixture");
        using var native = new EmbeddedTorrentTransport(() => false, nativeCache);
        using var http = new HttpClient(new NoRequests());
        using var queue = new GameDownloadManager(http, () => false, _ => long.MaxValue, null, [], nativeTorrent: native);
        var first = Job('a', "first.zip", destination);
        var second = Job('b', "second.zip", destination);
        var incomplete = Job('c', "unfinished.zip", destination);
        incomplete = revision switch
        {
            "missing-row-id" => incomplete with { Id = "" },
            "missing-info-hash" => incomplete with { InfoHash = "" },
            "old-http-kind" => incomplete with { Kind = GameDownloadKinds.Http },
            "missing-file-name" => incomplete with { FileName = null! },
            "missing-source" => incomplete with { Target = null! },
            "truncated-sha" => incomplete with { ExpectedSha256 = new string('c', 63) },
            "changed-catalog-info-hash" => incomplete with { InfoHash = new string('d', 40) },
            "duplicate-row-id" => incomplete with { Id = first.Id },
            _ => throw new ArgumentOutOfRangeException(nameof(revision))
        };

        queue.RestoreDecodedNativeTorrentJobs([first, incomplete, second]);

        var jobs = queue.List().OrderBy(job => job.Id, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { first.Id, second.Id }, jobs.Select(job => job.Id));
        Assert.Equal(new[] { first.FileName, second.FileName }, jobs.Select(job => job.FileName));
        Assert.All(jobs, job =>
        {
            Assert.Equal(GameDownloadStates.Paused, job.State);
            Assert.Equal(GamePostInstallStates.None, job.PostInstallState);
            Assert.Contains("Resume", job.Reason);
        });
        Assert.False(Directory.Exists(nativeCache));
        Assert.Equal(new[] { notes }, Directory.GetFileSystemEntries(destination));
        Assert.Equal("unrelated fixture", File.ReadAllText(notes));
    }

    private sealed class NoRequests : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Recovery must not dispatch HTTP.");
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
