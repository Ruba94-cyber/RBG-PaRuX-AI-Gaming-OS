using System.Security.Cryptography;
using System.Text;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalDepthPackStorageTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Verification_requires_exact_length_digest_and_eof(bool isLfs)
    {
        byte[] approved = Encoding.UTF8.GetBytes("a small fixture");
        LocalDepthAsset asset = Asset("fixture.bin", approved, isLfs);
        using var output = new MemoryStream();
        Assert.True(LocalDepthPackStorage.VerifyAndCopy(new MemoryStream(approved), output, asset, default));
        Assert.Equal(approved, output.ToArray());

        byte[] wrong = (byte[])approved.Clone();
        wrong[0] ^= 1;
        Assert.False(LocalDepthPackStorage.VerifyAndCopy(new MemoryStream(wrong), null, asset, default));
        Assert.False(LocalDepthPackStorage.VerifyAndCopy(new MemoryStream(approved[..^1]), null, asset, default));
        Assert.False(LocalDepthPackStorage.VerifyAndCopy(new MemoryStream([.. approved, 0]), null, asset, default));
        Assert.False(LocalDepthPackStorage.VerifyAndCopy(new FixedReportedLength([.. approved, 0], asset.Length),
            null, asset, default));
        Assert.False(LocalDepthPackStorage.VerifyAndCopy(new FixedReportedLength(approved[..^1], asset.Length),
            null, asset, default));
    }

    [Fact]
    public void Verification_propagates_cancellation_between_bounded_chunks()
    {
        byte[] bytes = new byte[256 * 1024];
        LocalDepthAsset asset = Asset("fixture.bin", bytes, true);
        using var stop = new CancellationTokenSource();
        using var input = new CancelOnRead(bytes, stop);
        var error = Assert.Throws<OperationCanceledException>(() =>
            LocalDepthPackStorage.VerifyAndCopy(input, null, asset, stop.Token));
        Assert.Equal(stop.Token, error.CancellationToken);
    }

    [Theory]
    [InlineData(@"c:\Fixtures\Pack\config.json", @"\\?\C:\Fixtures\Pack\config.json", true)]
    [InlineData(@"C:\", @"\\?\C:\", true)]
    [InlineData(@"C:\Fixtures\Pack\config.json", @"\\?\C:\fixtures\Pack\config.json", false)]
    [InlineData(@"C:\Fixtures\Pack\config.json", @"\\?\C:\Other\Pack\config.json", false)]
    [InlineData(@"C:\Fixtures\Pack\config.json", @"\\?\UNC\server\share\config.json", false)]
    [InlineData(@"C:\Fixtures\Pack\config.json:alias", @"\\?\C:\Fixtures\Pack\config.json:alias", false)]
    [InlineData(@"C:\Fixtures\..\config.json", @"\\?\C:\Fixtures\..\config.json", false)]
    [InlineData(@"C:\Fixtures \config.json", @"\\?\C:\Fixtures \config.json", false)]
    public void Only_the_exact_ordinary_dos_target_is_admitted(string selected, string observed, bool expected) =>
        Assert.Equal(expected, LocalDepthPackStorage.MatchesWindowsFinalPath(selected, observed));

    [WindowsFact("Requires fixed-local NTFS or equivalent native Windows storage.")]
    public void Native_managed_selector_distinguishes_absence_from_an_occupied_bad_leaf()
    {
        var fixture = Directory.CreateTempSubdirectory("parux-depth-");
        try
        {
            string target = Path.Combine(fixture.FullName, "depth", "selected");
            Assert.False(LocalDepthPackStorage.IsSelectedPath(target));
            fixture.CreateSubdirectory("depth");
            Assert.False(LocalDepthPackStorage.IsSelectedPath(target));
            File.WriteAllText(target, "An occupied file is not an allowed fallback.");
            Assert.True(LocalDepthPackStorage.IsSelectedPath(target));
            File.Delete(target);
            Directory.CreateDirectory(target);
            Assert.True(LocalDepthPackStorage.IsSelectedPath(target));
        }
        finally { fixture.Delete(recursive: true); }
    }

    [WindowsFact("Requires fixed-local NTFS or equivalent native Windows storage.")]
    public void Native_import_publishes_all_bytes_and_never_replaces_an_occupied_directory()
    {
        var fixture = Directory.CreateTempSubdirectory("parux-depth-");
        try
        {
            DirectoryInfo source = fixture.CreateSubdirectory("source");
            DirectoryInfo parent = fixture.CreateSubdirectory("destination");
            string target = Path.Combine(parent.FullName, "selected");
            LocalDepthAsset[] assets = CreateFixture(source);
            LocalDepthPackStorage.TransferWindows(source.FullName, target, false, assets, default);

            foreach (LocalDepthAsset asset in assets)
                Assert.Equal(File.ReadAllBytes(Path.Combine(source.FullName, asset.Name)),
                    File.ReadAllBytes(Path.Combine(target, asset.Name)));

            string retained = Path.Combine(target, "retained.bin");
            File.WriteAllText(retained, "keep unrelated files");
            Assert.ThrowsAny<IOException>(() =>
                LocalDepthPackStorage.TransferWindows(source.FullName, target, false, assets, default));
            Assert.Equal("keep unrelated files", File.ReadAllText(retained));
            Assert.Equal(new[] { "selected" }, parent.GetDirectories().Select(folder => folder.Name));
        }
        finally { fixture.Delete(recursive: true); }
    }

    [WindowsFact("Requires fixed-local NTFS or equivalent native Windows storage.")]
    public void Native_bad_input_does_not_activate_or_modify_the_source()
    {
        var fixture = Directory.CreateTempSubdirectory("parux-depth-");
        try
        {
            DirectoryInfo source = fixture.CreateSubdirectory("source");
            DirectoryInfo parent = fixture.CreateSubdirectory("destination");
            string target = Path.Combine(parent.FullName, "selected");
            LocalDepthAsset[] assets = CreateFixture(source);
            string bad = Path.Combine(source.FullName, assets[^1].Name);
            byte[] mutation = File.ReadAllBytes(bad);
            mutation[0] ^= 1;
            File.WriteAllBytes(bad, mutation);

            Assert.ThrowsAny<IOException>(() =>
                LocalDepthPackStorage.TransferWindows(source.FullName, target, false, assets, default));
            Assert.Equal(mutation, File.ReadAllBytes(bad));
            Assert.Empty(parent.GetFileSystemInfos());
        }
        finally { fixture.Delete(recursive: true); }
    }

    private static LocalDepthAsset[] CreateFixture(DirectoryInfo source)
    {
        byte[] metadata = """{"schema":1}"""u8.ToArray();
        byte[] weights = "tiny synthetic weights"u8.ToArray();
        File.WriteAllBytes(Path.Combine(source.FullName, "config.json"), metadata);
        File.WriteAllBytes(Path.Combine(source.FullName, "model.safetensors"), weights);
        return [Asset("config.json", metadata, false), Asset("model.safetensors", weights, true)];
    }

    private static LocalDepthAsset Asset(string name, byte[] bytes, bool isLfs)
    {
        byte[] hash = isLfs ? SHA256.HashData(bytes)
            : SHA1.HashData([.. Encoding.ASCII.GetBytes($"blob {bytes.Length}\0"), .. bytes]);
        return new(name, bytes.LongLength, Convert.ToHexStringLower(hash), isLfs);
    }

    private sealed class FixedReportedLength(byte[] bytes, long length) : MemoryStream(bytes)
    {
        public override long Length => length;
    }

    private sealed class CancelOnRead(byte[] bytes, CancellationTokenSource stop) : MemoryStream(bytes)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = base.Read(buffer, offset, count);
            stop.Cancel();
            return read;
        }
    }
}
