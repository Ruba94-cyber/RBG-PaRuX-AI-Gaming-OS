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

    [Fact]
    public void Restart_preserves_a_game_when_a_completed_marker_belongs_to_a_different_install()
    {
        var first = Prepare(Guid.NewGuid());
        var second = Prepare(Guid.NewGuid());
        string firstFolder = Path.Combine(GameRoot, first.InstalledLeaf);
        string secondFolder = Path.Combine(GameRoot, second.InstalledLeaf);
        ZipFile.ExtractToDirectory(Zip, firstFolder);
        ZipFile.ExtractToDirectory(Zip, secondFolder);
        string firstExe = Path.Combine(firstFolder, "bin", "Game.exe");
        string secondExe = Path.Combine(secondFolder, "bin", "Game.exe");
        var added = Library.Add(new AddManualGameRequest("First fixture", firstExe));
        Journal.Complete(GameRoot, first, added.Id, CancellationToken.None);
        string folder = Path.Combine(GameRoot, JournalLeaf);
        string firstMarker = Path.Combine(folder, first.Id.ToString("N") + ".completed.json");
        string secondMarker = Path.Combine(folder, second.Id.ToString("N") + ".completed.json");
        File.Copy(firstMarker, secondMarker);
        byte[] misplaced = File.ReadAllBytes(secondMarker);
        Assert.Equal(Journal.RecoveryState.CompletedPreserve, Inspect(first.Id));
        Assert.Equal(Journal.RecoveryState.UnknownPreserve, Inspect(second.Id));
        Assert.Equal(misplaced, File.ReadAllBytes(secondMarker));
        Assert.Equal("not an executable: ordinary test bytes", File.ReadAllText(secondExe));
        var entry = Assert.Single(Journal.Review(GameRoot, Library, CancellationToken.None).Entries);
        Assert.Equal(second.Id.ToString("N"), entry.OperationId);
        Assert.Equal(nameof(Journal.RecoveryState.UnknownPreserve), entry.State);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Any_exact_local_working_directory_reference_prevents_a_no_reference_recovery_state(
        bool staged, bool lookalikeSibling)
    {
        var intent = Prepare(Guid.NewGuid());
        string candidate = Path.Combine(GameRoot, staged ? intent.StagingLeaf : intent.InstalledLeaf);
        ZipFile.ExtractToDirectory(Zip, candidate);
        string working = lookalikeSibling ? candidate + "-ordinary-sibling" : Path.Combine(candidate, "bin");
        Directory.CreateDirectory(working);
        string outsideExe = Path.Combine(_scratch, "fixture-launcher.exe");
        File.WriteAllText(outsideExe, "not an executable");
        var added = Library.Add(new AddManualGameRequest("Working-directory fixture", outsideExe, WorkingDirectory: working));
        Assert.Equal(lookalikeSibling ? Journal.RecoveryState.StagingObservedPreserve : Journal.RecoveryState.ReferencedPreserve,
            Inspect(intent.Id));
        Assert.True(Directory.Exists(added.WorkingDirectory));
        Assert.Equal("not an executable", File.ReadAllText(outsideExe));
    }

    [Fact]
    public void Completion_refuses_cancellation_stale_intent_and_unpublished_candidate_without_changing_evidence()
    {
        var intent = Prepare(Guid.NewGuid());
        string staged = Path.Combine(GameRoot, intent.StagingLeaf);
        string installed = Path.Combine(GameRoot, intent.InstalledLeaf);
        string journal = Path.Combine(GameRoot, JournalLeaf);
        var prepared = Assert.Single(Directory.GetFiles(journal));
        byte[] original = File.ReadAllBytes(prepared);
        ZipFile.ExtractToDirectory(Zip, staged);
        string installedExe = Path.Combine(installed, "bin", "Game.exe");
        string libraryId = Guid.NewGuid().ToString("N"); // ordinary well-formed ID only
        Assert.Throws<InvalidDataException>(() => Journal.Complete(GameRoot, intent, libraryId, CancellationToken.None));
        Directory.Move(staged, installed);
        var added = Library.Add(new AddManualGameRequest("Installed fixture", installedExe));
        Assert.ThrowsAny<OperationCanceledException>(() => Journal.Complete(GameRoot, intent, added.Id, new CancellationToken(canceled: true)));
        Assert.Throws<InvalidDataException>(() => Journal.Complete(GameRoot, intent with { PreparedFileSha256 = new string('0', 64) }, added.Id, CancellationToken.None));
        Assert.Equal(prepared, Assert.Single(Directory.GetFiles(journal)));
        Assert.Equal(original, File.ReadAllBytes(prepared));
        Assert.Equal(Journal.RecoveryState.ReferencedPreserve, Inspect(intent.Id));
        Journal.Complete(GameRoot, intent, added.Id, CancellationToken.None);
        Assert.Equal(Journal.RecoveryState.CompletedPreserve, Inspect(intent.Id));
        Assert.Equal(2, Directory.GetFiles(journal).Length);
        Assert.Equal(original, File.ReadAllBytes(prepared));
        Assert.Equal("not an executable: ordinary test bytes", File.ReadAllText(installedExe));
    }

    private Journal.Intent Prepare(Guid id, CancellationToken token = default)
    {
        byte[] bytes = File.ReadAllBytes(Zip);
        return Journal.Prepare(GameRoot, id, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length, RelativeExe, token);
    }

    private Journal.RecoveryState Inspect(Guid id) => Journal.Inspect(GameRoot, id, Library, CancellationToken.None);
    public void Dispose() => Directory.Delete(_scratch, recursive: true);
}
