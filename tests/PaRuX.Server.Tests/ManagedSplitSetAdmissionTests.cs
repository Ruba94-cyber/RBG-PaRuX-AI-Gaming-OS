using System.Security.Cryptography;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManagedSplitSetAdmissionTests
{
    private const string First = "Fixture-00001-of-00002.gguf";
    private const string Next = "Fixture-00002-of-00002.gguf";
    private static readonly DateTime Stamp = DateTime.UnixEpoch.AddDays(12345);

    private sealed class Fixture : IDisposable
    {
        internal readonly string Root = Directory.CreateTempSubdirectory().FullName;
        internal string PathFor(string name) => Path.Combine(Root, name);
        internal void FileFor(string name, char content)
        {
            File.WriteAllText(PathFor(name), "GGUF-" + new string(content, 16384));
            File.SetLastWriteTimeUtc(PathFor(name), Stamp);
        }

        internal void Publish(string name, string repo = "fixture/model", string? revision = null,
            string folder = "weights", bool verified = true)
        {
            revision ??= new string('a', 40);
            string repoPath = folder + "/" + name;
            var info = new FileInfo(PathFor(name));
            string hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(info.FullName)));
            ModelDownloadProvenanceManifestStore.Upsert(Root, name, new()
            {
                RepoId = repo, Revision = revision, RepoFilePath = repoPath,
                ModelCardUrl = $"https://huggingface.co/{repo}/tree/{revision}",
                PinnedSourceUrl = $"https://huggingface.co/{repo}/resolve/{revision}/{repoPath}",
                SizeBytes = info.Length, FileLastWriteUtc = info.LastWriteTimeUtc, CompletedUtc = Stamp,
                LicenseMetadataStatus = ModelLicenseMetadataStatus.NotProvided, IntegrityStatus = verified ? "verified" : "unavailable",
                ExpectedSha256 = verified ? hash : null, ComputedSha256 = hash
            });
        }

        internal Task<ManagedSplitSetAdmission.Result> Open(string file = First) =>
            ManagedSplitSetAdmission.OpenAsync(Root, PathFor(file), default);
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    [Fact]
    public async Task ExactManagedSetUsesBothPinsUnderLeasesUntilDisposed()
    {
        using var f = new Fixture();
        f.FileFor(First, 'a'); f.FileFor(Next, 'b');
        f.Publish(First); f.Publish(Next);
        var result = await f.Open();
        Assert.Equal("verified", result.State);
        var admission = Assert.IsType<ManagedSplitSetAdmission>(result.Admission);
        using (admission)
        {
            Assert.True(admission.RequireCurrent(default));
            // A manifest update no longer attests ownership, even if the exact bytes still exist.
            Assert.True(ModelDownloadProvenanceManifestStore.Remove(f.Root, Next));
            Assert.False(admission.RequireCurrent(default));
        }
        Assert.False(admission.RequireCurrent(default));
    }

    [Theory]
    [InlineData("no-manifest", "legacy_untracked")]
    [InlineData("legacy-no-shas", "legacy_untracked")]
    [InlineData("corrupt-manifest", "ownership_unavailable")]
    [InlineData("duplicate-manifest-fields", "ownership_unavailable")]
    [InlineData("missing-row", "managed_split_unverified")]
    [InlineData("legacy-sibling", "managed_split_unverified")]
    [InlineData("missing-shard", "managed_split_unverified")]
    [InlineData("different-repo", "managed_split_unverified")]
    [InlineData("different-revision", "managed_split_unverified")]
    [InlineData("different-publisher-folder", "managed_split_unverified")]
    [InlineData("wrong-entry-shard", "managed_split_unverified")]
    [InlineData("competing-set-member", "managed_split_unverified")]
    [InlineData("same-length-and-stamp-tamper", "managed_split_unverified")]
    public async Task ManagedSplitRequiresEveryExactPublisherFileAndGoodBytes(string change, string expected)
    {
        using var f = new Fixture();
        f.FileFor(First, 'a'); f.FileFor(Next, 'b');
        string entry = First;
        switch (change)
        {
            case "no-manifest": break;
            case "legacy-no-shas": f.Publish(First, verified: false); f.Publish(Next, verified: false); break;
            case "corrupt-manifest":
                File.WriteAllText(f.PathFor(".model-provenance.json"), "invalid");
                break;
            case "duplicate-manifest-fields":
                File.WriteAllText(f.PathFor(".model-provenance.json"),
                    "{\"schemaVersion\":1,\"entries\":{},\"entries\":{}}");
                break;
            default:
                f.Publish(First);
                if (change == "missing-row") break;
                f.Publish(Next, repo: change == "different-repo" ? "fixture/other" : "fixture/model",
                    revision: change == "different-revision" ? new string('b', 40) : null,
                    folder: change == "different-publisher-folder" ? "other" : "weights",
                    verified: change != "legacy-sibling");
                if (change == "wrong-entry-shard") entry = Next;
                if (change == "missing-shard") File.Delete(f.PathFor(Next));
                if (change == "competing-set-member") f.FileFor("Fixture-00002-of-00003.gguf", 'c');
                if (change == "same-length-and-stamp-tamper") f.FileFor(Next, 'c');
                break;
        }
        var result = await f.Open(entry);
        Assert.Equal(expected, result.State);
        Assert.Null(result.Admission);
    }

    [Fact]
    public async Task OversizeManifestIsNotInterpretedAsAnUntrackedLegacySet()
    {
        using var f = new Fixture();
        f.FileFor(First, 'a');
        string manifest = f.PathFor(".model-provenance.json");
        File.WriteAllText(manifest, "{\"schemaVersion\":1,\"entries\":{}}");
        Assert.NotNull(ModelDownloadProvenanceManifestStore.ReadForSplitAdmission(f.Root, maximumBytes: 64));
        Assert.Null(ModelDownloadProvenanceManifestStore.ReadForSplitAdmission(f.Root, maximumBytes: 12));

        // ftruncate expands the logical length without writing or allocating a giant JSON fixture.
        using (var file = File.Open(manifest, FileMode.Open, FileAccess.Write))
            file.SetLength(32L * 1024 * 1024 + 1);
        Assert.Equal("ownership_unavailable", (await f.Open()).State);
    }

    [Fact]
    public async Task UnrelatedDirectoryEntriesCountAgainstTheManagedSetInspectionLimit()
    {
        using var f = new Fixture();
        f.FileFor(First, 'a'); f.FileFor(Next, 'b'); f.Publish(First); f.Publish(Next);
        // Exactly three entries: both shards and the manifest. A later unrelated file
        // invalidates the bounded recheck; it does not make the set a legacy one.
        var bounded = await ManagedSplitSetAdmission.OpenAsync(f.Root, f.PathFor(First), default, directoryEntryLimit: 3);
        using var lease = Assert.IsType<ManagedSplitSetAdmission>(bounded.Admission);
        File.WriteAllText(f.PathFor("unrelated.txt"), "fixture");
        Assert.False(lease.RequireCurrent(default));
        var overLimit = await ManagedSplitSetAdmission.OpenAsync(f.Root, f.PathFor(First), default, directoryEntryLimit: 3);
        Assert.Equal("managed_split_unverified", overLimit.State);
        Assert.Null(overLimit.Admission);
    }

    [Fact]
    public async Task LinuxDetectsSameStampReplacementAfterVerificationInsteadOfRetainingAnOrphanedInode()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var f = new Fixture();
        f.FileFor(First, 'a'); f.FileFor(Next, 'b'); f.Publish(First); f.Publish(Next);
        var result = await f.Open();
        using var admission = Assert.IsType<ManagedSplitSetAdmission>(result.Admission);
        File.Move(f.PathFor(Next), f.PathFor("old.gguf"));
        f.FileFor(Next, 'b');
        Assert.False(admission.RequireCurrent(default));
    }

    [Fact]
    public async Task LinuxRejectsAReparseShardInsteadOfReadingItsTarget()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var f = new Fixture();
        f.FileFor(First, 'a'); f.FileFor(Next, 'b'); f.Publish(First); f.Publish(Next);
        File.Move(f.PathFor(Next), f.PathFor("outside-the-set.gguf"));
        File.CreateSymbolicLink(f.PathFor(Next), f.PathFor("outside-the-set.gguf"));
        var result = await f.Open();
        Assert.Equal("managed_split_unverified", result.State);
        Assert.Null(result.Admission);
    }

    [Fact]
    public async Task SingleFileAndOutsideManagedDirectoryAreNotClaimedAsPublisherVerified()
    {
        using var f = new Fixture();
        using var other = new Fixture();
        f.FileFor("local.gguf", 's');
        other.FileFor(First, 'a');
        Assert.Equal("not_applicable", (await f.Open("local.gguf")).State);
        Assert.Equal("not_applicable",
            (await ManagedSplitSetAdmission.OpenAsync(f.Root, other.PathFor(First), default)).State);
    }
}
