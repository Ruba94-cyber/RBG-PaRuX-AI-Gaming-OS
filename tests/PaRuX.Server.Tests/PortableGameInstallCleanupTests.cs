using System.IO.Compression;
using System.Security.Cryptography;
using PaRuX.Server.Orchestration.Gaming;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PortableGameInstallCleanupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-portable-cancel-").FullName;
    private string LibraryPath => Path.Combine(_root, "manual-games.json");
    private string GameRoot => Path.Combine(_root, "games");

    [Fact]
    public async Task Already_canceled_work_does_not_open_a_no_longer_present_source()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var library = new ManualGameLibrary(LibraryPath);
        var installer = NewService(library);
        string missingZip = Path.Combine(_root, "not-downloaded.zip");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            installer.InstallAsync(missingZip, new string('a', 64), "bin/Fixture.exe", "Fixture", cancelled.Token));

        Assert.False(Directory.Exists(GameRoot));
        Assert.Empty(library.List());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Gaming_transition_during_publication_rolls_back_only_this_incomplete_transaction(bool afterRegistration)
    {
        string archive = FixtureArchive();
        string hash = Sha(archive);
        var library = new ManualGameLibrary(LibraryPath);
        string unrelated = AddUnrelatedFile();
        bool observedTransition = false;
        var installer = NewService(library, () =>
        {
            bool atTarget = afterRegistration
                ? library.List().Count > 0
                : Directory.EnumerateDirectories(GameRoot, "game-*").Any();
            return observedTransition |= atTarget;
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            installer.InstallAsync(archive, hash, "bin/Fixture.exe", "Fixture", default));

        Assert.True(observedTransition);
        Assert.Empty(library.List());
        Assert.Equal(new[] { Path.Combine(GameRoot, ".parux-portable-intents"), unrelated }.Order(),
            Directory.GetDirectories(GameRoot).Order());
        Assert.Equal("existing user-owned bytes", File.ReadAllText(Path.Combine(unrelated, "keep.txt")));
        Assert.Equal(hash, Sha(archive));
    }

    [Fact]
    public async Task Library_write_io_failure_leaves_no_partial_game_and_retry_succeeds()
    {
        string archive = FixtureArchive();
        string hash = Sha(archive);
        // An ordinary local path collision. The atomic JSON publication fails,
        // but a subsequent read has no library entries pointing at the game.
        Directory.CreateDirectory(LibraryPath);
        var library = new ManualGameLibrary(LibraryPath);
        var installer = NewService(library);
        string unrelated = AddUnrelatedFile();

        Exception? failure = await Record.ExceptionAsync(() =>
            installer.InstallAsync(archive, hash, "bin/Fixture.exe", "Fixture", default));

        Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
        Exception? readFailure = Record.Exception(() => library.List());
        Assert.True(readFailure is IOException or UnauthorizedAccessException, readFailure?.ToString());
        string[] dirsAfterFailure = Directory.GetDirectories(GameRoot);
        Assert.Contains(Path.Combine(GameRoot, ".parux-portable-intents"), dirsAfterFailure);
        Assert.Contains(unrelated, dirsAfterFailure);
        Assert.Single(Directory.EnumerateDirectories(GameRoot, "game-*"));
        Assert.Empty(Directory.EnumerateDirectories(GameRoot, "*.partial"));
        Assert.Equal(hash, Sha(archive));

        Directory.Delete(LibraryPath);
        Assert.Empty(library.List());
        var installed = await installer.InstallAsync(archive, hash, "bin/Fixture.exe", "Fixture", default);
        Assert.Equal(installed.Id, Assert.Single(library.List()).Id);
        Assert.Equal("inert placeholder bytes", File.ReadAllText(installed.ExecutablePath));
        Assert.Empty(Directory.EnumerateDirectories(GameRoot, "*.partial"));
        Assert.Equal("existing user-owned bytes", File.ReadAllText(Path.Combine(unrelated, "keep.txt")));
        Assert.Equal(hash, Sha(archive));
    }

    [Fact]
    public async Task Empty_selected_entry_cleans_staging_and_allows_a_corrected_retry()
    {
        string archive = Path.Combine(_root, "empty-entry.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            zip.CreateEntry("bin/Fixture.exe");
            using var notes = new StreamWriter(zip.CreateEntry("README.txt").Open());
            notes.Write("inert fixture documentation");
        }
        string hash = Sha(archive);
        var library = new ManualGameLibrary(LibraryPath);
        var installer = NewService(library);
        string unrelated = AddUnrelatedFile();
        string unrelatedFile = Path.Combine(unrelated, "keep.txt");

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() =>
            installer.InstallAsync(archive, hash, "bin/Fixture.exe", "Fixture", default));

        Assert.Equal("The selected game executable is missing or linked.", failure.Message);
        Assert.Empty(library.List());
        Assert.Empty(Directory.EnumerateDirectories(GameRoot, "*.partial"));
        Assert.Equal(new[] { Path.Combine(GameRoot, ".parux-portable-intents"), unrelated }.Order(),
            Directory.GetDirectories(GameRoot).Order());
        Assert.Equal("existing user-owned bytes", File.ReadAllText(unrelatedFile));
        Assert.Equal(hash, Sha(archive));

        string corrected = FixtureArchive();
        string correctedHash = Sha(corrected);
        var installed = await installer.InstallAsync(corrected, correctedHash, "bin/Fixture.exe", "Fixture", default);

        Assert.Equal(installed.Id, Assert.Single(library.List()).Id);
        Assert.Equal("inert placeholder bytes", File.ReadAllText(installed.ExecutablePath));
        Assert.Empty(Directory.EnumerateDirectories(GameRoot, "*.partial"));
        Assert.Equal("existing user-owned bytes", File.ReadAllText(unrelatedFile));
        Assert.Equal(hash, Sha(archive));
        Assert.Equal(correctedHash, Sha(corrected));
    }

    [Fact]
    public async Task Removing_library_metadata_at_completion_does_not_delete_the_successful_install()
    {
        string archive = FixtureArchive();
        string hash = Sha(archive);
        var library = new ManualGameLibrary(LibraryPath);
        bool metadataRemoved = false;
        var installer = NewService(library, () =>
        {
            var newlyRegistered = library.List().SingleOrDefault();
            if (newlyRegistered is not null)
            {
                Assert.True(library.Remove(newlyRegistered.Id));
                metadataRemoved = true;
            }
            return false;
        });

        var installed = await installer.InstallAsync(archive, hash, "bin/Fixture.exe", "Fixture", default);

        Assert.True(metadataRemoved);
        Assert.Empty(library.List());
        Assert.Equal("inert placeholder bytes", File.ReadAllText(installed.ExecutablePath));
        Assert.Empty(Directory.EnumerateDirectories(GameRoot, "*.partial"));
        Assert.Equal(hash, Sha(archive));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private PortableGameInstallService NewService(ManualGameLibrary library, Func<bool>? gaming = null) =>
        new(library, gaming ?? (() => false), () => CancellationToken.None, GameRoot);

    private string FixtureArchive()
    {
        string path = Path.Combine(_root, "fixture.zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(zip.CreateEntry("bin/Fixture.exe").Open());
        writer.Write("inert placeholder bytes");
        return path;
    }

    private string AddUnrelatedFile()
    {
        string dir = Directory.CreateDirectory(Path.Combine(GameRoot, "already-existing")).FullName;
        File.WriteAllText(Path.Combine(dir, "keep.txt"), "existing user-owned bytes");
        return dir;
    }

    private static string Sha(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
}
