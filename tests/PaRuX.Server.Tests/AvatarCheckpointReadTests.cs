using System.Security.Cryptography;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AvatarCheckpointReadTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-avatar-checkpoint-fixture-").FullName;

    [Fact]
    public async Task Verified_checkpoint_returns_the_exact_read_handle_and_leaves_the_file_intact()
    {
        string path = Path.Combine(_root, "fixture.pt");
        byte[] fixture = [1, 2, 3, 4];
        await File.WriteAllBytesAsync(path, fixture);
        await using (var lease = await AvatarCheckpointRead.OpenVerifiedAsync(
            path, fixture.Length, Convert.ToHexString(SHA256.HashData(fixture)), CancellationToken.None))
        {
            Assert.True(lease.CanRead);
            Assert.False(lease.CanWrite);
            Assert.Equal(0, lease.Position);
            byte[] actual = new byte[fixture.Length];
            await lease.ReadExactlyAsync(actual);
            Assert.Equal(fixture, actual);
        }
        Assert.Equal(fixture, await File.ReadAllBytesAsync(path));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Invalid_cached_checkpoint_is_refused_and_preserved(int lengthDelta)
    {
        byte[] expected = [1, 2, 3, 4];
        byte[] actual = [4, 3, 2, 1];
        string path = Path.Combine(_root, "fixture.pt");
        await File.WriteAllBytesAsync(path, actual);
        await Assert.ThrowsAsync<InvalidDataException>(() => AvatarCheckpointRead.OpenVerifiedAsync(
            path, expected.Length + lengthDelta, Convert.ToHexString(SHA256.HashData(expected)), CancellationToken.None));
        Assert.Equal(actual, await File.ReadAllBytesAsync(path));
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Equal(actual.Length, exclusive.Length);
    }

    [LinuxOwnedMediaFact]
    public async Task Pinning_the_bytes_does_not_make_a_linked_checkpoint_a_managed_file()
    {
        string actual = Path.Combine(_root, "actual.pt");
        string link = Path.Combine(_root, "link.pt");
        byte[] fixture = [1, 2, 3];
        await File.WriteAllBytesAsync(actual, fixture);
        File.CreateSymbolicLink(link, actual);
        await Assert.ThrowsAsync<InvalidDataException>(() => AvatarCheckpointRead.OpenVerifiedAsync(
            link, fixture.Length, Convert.ToHexString(SHA256.HashData(fixture)), CancellationToken.None));
        Assert.Equal(fixture, await File.ReadAllBytesAsync(actual));
    }

    [Fact]
    public async Task Missing_or_cancelled_checkpoint_admission_creates_nothing()
    {
        string path = Path.Combine(_root, "missing.pt");
        string digest = Convert.ToHexString(SHA256.HashData(new byte[] { 1 }));
        await Assert.ThrowsAsync<InvalidDataException>(() => AvatarCheckpointRead.OpenVerifiedAsync(
            path, 1, digest, CancellationToken.None));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AvatarCheckpointRead.OpenVerifiedAsync(
            path, 1, digest, cancellation.Token));
        Assert.Empty(Directory.GetFiles(_root));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
