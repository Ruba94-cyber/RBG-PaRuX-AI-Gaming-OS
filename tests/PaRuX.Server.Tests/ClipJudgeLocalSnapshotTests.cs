using System.Text;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ClipJudgeLocalSnapshotTests
{
    [Theory]
    [InlineData(true, "3b8d8855b58c3be5fc81d77908d97a57f545f9abc8a684d036b775558c1e8c7d")]
    [InlineData(false, "ce185872419c346f9e1a3457399878582babc2dc")]
    public async Task Local_bytes_must_match_the_exact_publisher_length_and_identity(bool lfs, string digest)
    {
        var manifest = new ClipJudgeLocalSnapshot.Entry("fixture", 18, digest, lfs);
        static MemoryStream Bytes(string text) => new(Encoding.ASCII.GetBytes(text));
        Assert.True(await ClipJudgeLocalSnapshot.MatchesPublisherIdentityAsync(Bytes("example clip asset"), manifest, default));
        Assert.False(await ClipJudgeLocalSnapshot.MatchesPublisherIdentityAsync(Bytes("example clip assec"), manifest, default));
        Assert.False(await ClipJudgeLocalSnapshot.MatchesPublisherIdentityAsync(Bytes("example clip"), manifest, default));
        Assert.False(await ClipJudgeLocalSnapshot.MatchesPublisherIdentityAsync(Bytes("example clip asset!"), manifest, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ClipJudgeLocalSnapshot
            .MatchesPublisherIdentityAsync(Bytes("example clip asset"), manifest, new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task Only_a_complete_exact_local_snapshot_can_be_opened_and_migration_is_read_only()
    {
        var entry = new ClipJudgeLocalSnapshot.Entry(
            "weights.safetensors", 18, "3b8d8855b58c3be5fc81d77908d97a57f545f9abc8a684d036b775558c1e8c7d", true);
        var config = new ClipJudgeLocalSnapshot.Entry(
            "config.json", 18, "ce185872419c346f9e1a3457399878582babc2dc", false);
        ClipJudgeLocalSnapshot.Entry[] entries = [entry, config];
        DirectoryInfo directory = Directory.CreateTempSubdirectory("clip-judge-fixture-");
        try
        {
            string weights = Path.Combine(directory.FullName, entry.FileName);
            string metadata = Path.Combine(directory.FullName, config.FileName);
            async Task<IDisposable> Open() => await ClipJudgeLocalSnapshot.OpenVerifiedAsync(
                directory.FullName, default, entries);
            await File.WriteAllTextAsync(weights, "example clip asset");
            await Assert.ThrowsAsync<InvalidDataException>(Open);
            Assert.False(File.Exists(metadata));

            await File.WriteAllTextAsync(metadata, "example clip assec");
            await Assert.ThrowsAsync<InvalidDataException>(Open);
            Assert.Equal("example clip assec", await File.ReadAllTextAsync(metadata));
            await File.WriteAllTextAsync(metadata, "example clip asset");
            Directory.CreateDirectory(Path.Combine(directory.FullName, ".cache"));

            string unexpected = Path.Combine(directory.FullName, "processor_config.json");
            await File.WriteAllTextAsync(unexpected, "{}");
            await Assert.ThrowsAsync<InvalidDataException>(Open);
            Assert.Equal("{}", await File.ReadAllTextAsync(unexpected));
            File.Delete(unexpected);

            using (await Open())
            {
                Assert.Equal("example clip asset", await File.ReadAllTextAsync(weights));
                Assert.Equal("example clip asset", await File.ReadAllTextAsync(metadata));
            }
            Assert.Equal(2, Directory.GetFiles(directory.FullName).Length);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Local_snapshot_rejects_a_directory_link_with_matching_bytes()
    {
        // Windows symlink creation may require privileges; the fixture runs on Linux.
        if (!OperatingSystem.IsLinux()) return;
        DirectoryInfo directory = Directory.CreateTempSubdirectory("clip-linked-fixture-");
        try
        {
            string original = Directory.CreateDirectory(Path.Combine(directory.FullName, "original")).FullName;
            string alias = Path.Combine(directory.FullName, "alias");
            Directory.CreateSymbolicLink(alias, original);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                ClipJudgeLocalSnapshot.OpenVerifiedAsync(alias, default));
        }
        finally { directory.Delete(recursive: true); }
    }
}
