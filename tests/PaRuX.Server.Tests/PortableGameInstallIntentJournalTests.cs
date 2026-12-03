using System.IO.Compression;
using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using Xunit;
using Journal = PaRuX.Server.Orchestration.Gaming.Downloads.PortableGameInstallIntentJournal;

namespace PaRuX.Server.Tests;

public sealed class PortableGameInstallIntentJournalTests : IDisposable
{
    private const string RelativeExe = "bin/Game.exe";
    private const string JournalLeaf = ".parux-portable-intents";
    private readonly string _scratch = Directory.CreateTempSubdirectory("parux-install-intent-").FullName;
    private string GameRoot => Path.Combine(_scratch, "managed");
    private string Zip => Path.Combine(_scratch, "ordinary.zip");
    private string LibraryPath => Path.Combine(_scratch, "library.json");
    private ManualGameLibrary Library => new(LibraryPath);

    public PortableGameInstallIntentJournalTests()
    {
        Directory.CreateDirectory(GameRoot);
        using ZipArchive archive = ZipFile.Open(Zip, ZipArchiveMode.Create);
        using var output = new StreamWriter(archive.CreateEntry(RelativeExe).Open());
        output.Write("not an executable: ordinary test bytes");
    }

    [Fact]
    public void Exact_restart_observations_never_mutate_files_and_preserve_after_metadata_removal()
    {
        byte[] archive = File.ReadAllBytes(Zip);
        Guid id = Guid.NewGuid();
        Journal.Intent intent = Prepare(id);
        string partial = Path.Combine(GameRoot, intent.StagingLeaf);
        string installed = Path.Combine(GameRoot, intent.InstalledLeaf);
        string prior = Path.Combine(GameRoot, "game-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(prior);
        File.WriteAllText(Path.Combine(prior, "keep.txt"), "previous legitimate install");
        Assert.Equal(Journal.RecoveryState.PreparedNoFilesystemObserved, Inspect(id));
        Assert.False(Directory.Exists(partial));
        Assert.False(Directory.Exists(installed));

        ZipFile.ExtractToDirectory(Zip, partial);
        Assert.Equal(Journal.RecoveryState.StagingObservedPreserve, Inspect(id));
        Directory.Move(partial, installed);
        Assert.Equal(Journal.RecoveryState.PublishedUnregisteredOrMetadataRemovedPreserve, Inspect(id));

        string exe = Path.Combine(installed, "bin", "Game.exe");
        var added = Library.Add(new AddManualGameRequest("Ordinary fixture", exe));
        Assert.Equal(Journal.RecoveryState.ReferencedPreserve, Inspect(id));
        Journal.Complete(GameRoot, intent, added.Id, CancellationToken.None);
        Assert.Throws<InvalidDataException>(() => Journal.Complete(GameRoot, intent, added.Id, CancellationToken.None));
        Assert.Equal(Journal.RecoveryState.CompletedPreserve, Inspect(id));
        Assert.True(Library.Remove(added.Id));

        Assert.Equal(Journal.RecoveryState.CompletedPreserve, Inspect(id));
        Assert.Equal("not an executable: ordinary test bytes", File.ReadAllText(exe));
        Assert.Equal("previous legitimate install", File.ReadAllText(Path.Combine(prior, "keep.txt")));
        Assert.Equal(archive, File.ReadAllBytes(Zip));
        Assert.Equal(Journal.RecoveryState.UnknownPreserve, Inspect(Guid.NewGuid()));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(GameRoot, JournalLeaf)).Length);
    }

    [Fact]
    public void Without_completion_absence_of_reference_is_ambiguous_and_unreadable_library_fails_closed()
    {
        Guid id = Guid.NewGuid();
        Journal.Intent intent = Prepare(id);
        string installed = Path.Combine(GameRoot, intent.InstalledLeaf);
        ZipFile.ExtractToDirectory(Zip, installed);
        var added = Library.Add(new AddManualGameRequest("Ordinary fixture", Path.Combine(installed, "bin", "Game.exe")));
        Assert.True(Library.Remove(added.Id));
        Assert.Equal(Journal.RecoveryState.PublishedUnregisteredOrMetadataRemovedPreserve, Inspect(id));

        File.WriteAllText(LibraryPath, "damaged ordinary metadata");
        Assert.Equal(Journal.RecoveryState.UnknownPreserve, Inspect(id));
        Assert.True(File.Exists(Path.Combine(installed, "bin", "Game.exe")));
    }

    [Fact]
    public void Copied_intent_is_not_valid_in_a_different_root_and_create_never_replaces_existing_evidence()
    {
        Guid id = Guid.NewGuid();
        Prepare(id);
        string original = Path.Combine(GameRoot, JournalLeaf, id.ToString("N") + ".prepared.json");
        byte[] prior = File.ReadAllBytes(original);
        Assert.Throws<IOException>(() => Prepare(id));
        Assert.Equal(prior, File.ReadAllBytes(original));
        string other = Directory.CreateDirectory(Path.Combine(_scratch, "other-root", JournalLeaf)).Parent!.FullName;
        File.Copy(original, Path.Combine(other, JournalLeaf, Path.GetFileName(original)));
        Assert.Equal(Journal.RecoveryState.UnknownPreserve, Journal.Inspect(other, id, Library, CancellationToken.None));
    }

    [Fact]
    public void Cancellation_and_conflicting_exact_leaves_do_not_authorize_changes()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => Prepare(Guid.NewGuid(), cancel.Token));
        Assert.Empty(Directory.EnumerateFileSystemEntries(GameRoot));

        Guid id = Guid.NewGuid();
        Journal.Intent intent = Prepare(id);
        Directory.CreateDirectory(Path.Combine(GameRoot, intent.StagingLeaf));
        Directory.CreateDirectory(Path.Combine(GameRoot, intent.InstalledLeaf));
        Assert.Equal(Journal.RecoveryState.UnknownPreserve, Inspect(id));
        Assert.True(Directory.Exists(Path.Combine(GameRoot, intent.StagingLeaf)));
        Assert.True(Directory.Exists(Path.Combine(GameRoot, intent.InstalledLeaf)));
    }

    private Journal.Intent Prepare(Guid id, CancellationToken token = default)
    {
        byte[] bytes = File.ReadAllBytes(Zip);
        return Journal.Prepare(GameRoot, id, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length, RelativeExe, token);
    }

    private Journal.RecoveryState Inspect(Guid id) => Journal.Inspect(GameRoot, id, Library, CancellationToken.None);
    public void Dispose() => Directory.Delete(_scratch, recursive: true);
}
