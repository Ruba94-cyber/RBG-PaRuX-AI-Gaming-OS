using System.IO.Compression;
using System.Text;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManagedSourceArchiveCorrectnessTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-managed-source-tests-" + Guid.NewGuid().ToString("N"));
    private string Destination => Path.Combine(_root, "source");

    public ManagedSourceArchiveCorrectnessTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task Zip_signature_round_trips_nested_binary_and_empty_assets_without_outer_wrapper()
    {
        byte[] binary = [0x00, 0x12, 0xFF, 0x02];
        string archive = MakeZip("source.download", ("fixture-commit/assets/área/data.bin", binary),
            ("fixture-commit/assets/empty.txt", []), ("fixture-commit/empty-directory/", null),
            ("fixture-commit/README.txt", Encoding.UTF8.GetBytes("synthetic README")));
        byte[] archiveBefore = File.ReadAllBytes(archive);
        Directory.CreateDirectory(Destination);
        File.WriteAllText(Path.Combine(Destination, "old.txt"), "previous source");

        Assert.Empty(await ManagedSourceArchive.ExtractArchiveAsync(archive, Destination, default));
        Assert.Equal(binary, File.ReadAllBytes(Path.Combine(Destination, "assets", "área", "data.bin")));
        Assert.Empty(File.ReadAllBytes(Path.Combine(Destination, "assets", "empty.txt")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(Destination, "empty-directory")));
        Assert.False(Directory.Exists(Path.Combine(Destination, "fixture-commit")));
        Assert.False(File.Exists(Path.Combine(Destination, "old.txt")));
        Assert.Equal(archiveBefore, File.ReadAllBytes(archive));
        AssertNoTransientTrees();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Valid_zip_with_wrong_layout_keeps_previous_source_and_cleans_staging(bool twoFolders)
    {
        string archive = twoFolders
            ? MakeZip("source.zip", ("first/readme.txt", [1]), ("second/readme.txt", [2]))
            : MakeZip("source.zip", ("flat-readme.txt", [3]));
        string previous = PreparePreviousSource();

        InvalidDataException failure = await Assert.ThrowsAsync<InvalidDataException>(
            () => ManagedSourceArchive.ExtractArchiveAsync(archive, Destination, default));

        Assert.Contains("one top-level folder", failure.Message);
        Assert.Equal("previous source", File.ReadAllText(previous));
        Assert.Single(Directory.EnumerateFileSystemEntries(Destination));
        AssertNoTransientTrees();
    }

    [Fact]
    public async Task Empty_zip_reports_layout_failure_when_the_caller_has_not_cancelled()
    {
        string archive = MakeZip("empty.zip");
        InvalidDataException failure = await Assert.ThrowsAsync<InvalidDataException>(
            () => ManagedSourceArchive.ExtractArchiveAsync(archive, Destination, default));
        Assert.Contains("one top-level folder", failure.Message);
        Assert.False(Directory.Exists(Destination));
        AssertNoTransientTrees();
    }

    [Fact]
    public async Task Pre_cancelled_empty_zip_is_cancellation_not_archive_corruption()
    {
        string archive = MakeZip("empty.zip");
        string previous = PreparePreviousSource();
        using var stop = new CancellationTokenSource();
        stop.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ManagedSourceArchive.ExtractArchiveAsync(archive, Destination, stop.Token));
        Assert.Equal("previous source", File.ReadAllText(previous));
        AssertNoTransientTrees();
    }

    [Fact]
    public async Task A_normal_two_entry_package_fits_exactly_and_refuses_a_smaller_quota_without_publication()
    {
        string archive = MakeZip("source.zip", ("repo/first.txt", [1]), ("repo/second.txt", [2]));
        string previous = PreparePreviousSource();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ManagedSourceArchive.ExtractArchiveAsync(archive, Destination, default, maxEntries: 1));

        Assert.Equal("previous source", File.ReadAllText(previous));
        AssertNoTransientTrees();
        Assert.Empty(await ManagedSourceArchive.ExtractArchiveAsync(archive, Destination, default, maxEntries: 2));
        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(Path.Combine(Destination, "first.txt")));
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(Path.Combine(Destination, "second.txt")));
        AssertNoTransientTrees();
    }

    [Fact]
    public void A_move_boundary_io_failure_keeps_both_the_staged_and_previous_source_bytes()
    {
        string previous = PreparePreviousSource();
        string staged = Path.Combine(_root, "fixture-staged");
        Directory.CreateDirectory(staged);
        string newFile = Path.Combine(staged, "new.txt");
        File.WriteAllText(newFile, "next source");

        IOException failure = Assert.Throws<IOException>(() => ManagedSourceArchive.Promote(staged, Destination, () =>
        {
            Assert.False(Directory.Exists(Destination));
            string aside = Assert.Single(Directory.GetDirectories(_root, "source.old-*"));
            Assert.Equal("previous source", File.ReadAllText(Path.Combine(aside, "old.txt")));
            throw new IOException("Synthetic interruption before publishing staged source.");
        }));
        Assert.Contains("Synthetic interruption", failure.Message);
        Assert.Equal("previous source", File.ReadAllText(previous));
        Assert.Equal("next source", File.ReadAllText(newFile));
        AssertNoTransientTrees();
    }

    private string PreparePreviousSource()
    {
        Directory.CreateDirectory(Destination);
        string previous = Path.Combine(Destination, "old.txt");
        File.WriteAllText(previous, "previous source");
        return previous;
    }

    private void AssertNoTransientTrees()
    {
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, "source.staging-*"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root, "source.old-*"));
    }

    private string MakeZip(string name, params (string Name, byte[]? Bytes)[] files)
    {
        string path = Path.Combine(_root, name);
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var item in files)
        {
            ZipArchiveEntry entry = zip.CreateEntry(item.Name);
            if (item.Bytes is null) continue;
            using Stream output = entry.Open();
            output.Write(item.Bytes);
        }
        return path;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
