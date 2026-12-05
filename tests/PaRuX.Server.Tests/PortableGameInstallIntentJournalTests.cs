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
        var review = Journal.Review(GameRoot, Library, CancellationToken.None);
        Assert.Empty(review.Entries);
        Assert.False(review.Truncated);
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Unreadable_library_path_never_implies_no_reference(bool staged)
    {
        var intent = Prepare(Guid.NewGuid());
        string candidate = Path.Combine(GameRoot, staged ? intent.StagingLeaf : intent.InstalledLeaf);
        ZipFile.ExtractToDirectory(Zip, candidate);
        string executable = Path.Combine(candidate, "bin", "Game.exe");
        byte[] before = File.ReadAllBytes(executable);

        // A genuinely absent library remains a normal first-run state.
        Assert.Equal(staged ? Journal.RecoveryState.StagingObservedPreserve :
            Journal.RecoveryState.PublishedUnregisteredOrMetadataRemovedPreserve, Inspect(intent.Id));

        // An ordinary directory occupying the library path is not a missing file.
        Directory.CreateDirectory(LibraryPath);
        string untouched = Path.Combine(LibraryPath, "keep.txt");
        File.WriteAllText(untouched, "existing user data");
        Assert.Equal(Journal.RecoveryState.UnknownPreserve, Inspect(intent.Id));
        var entry = Assert.Single(Journal.Review(GameRoot, Library, CancellationToken.None).Entries);
        Assert.Equal(nameof(Journal.RecoveryState.UnknownPreserve), entry.State);
        Assert.Equal(before, File.ReadAllBytes(executable));
        Assert.Equal("existing user data", File.ReadAllText(untouched));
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

    [Fact]
    public void Missing_prepared_sidecar_does_not_let_a_completion_marker_or_existing_game_imply_ownership()
    {
        var intent = Prepare(Guid.NewGuid());
        string installed = Path.Combine(GameRoot, intent.InstalledLeaf);
        ZipFile.ExtractToDirectory(Zip, installed);
        string exe = Path.Combine(installed, "bin", "Game.exe");
        var added = Library.Add(new AddManualGameRequest("Ordinary fixture", exe));
        Journal.Complete(GameRoot, intent, added.Id, CancellationToken.None);
        string journal = Path.Combine(GameRoot, JournalLeaf);
        string prepared = Path.Combine(journal, intent.Id.ToString("N") + ".prepared.json");
        string completed = Path.Combine(journal, intent.Id.ToString("N") + ".completed.json");
        string archivedEvidence = Path.Combine(_scratch, "offline-prepared.json");
        byte[] originalZip = File.ReadAllBytes(Zip);
        byte[] originalLibrary = File.ReadAllBytes(LibraryPath);
        byte[] originalExecutable = File.ReadAllBytes(exe);
        byte[] completionMarker = File.ReadAllBytes(completed);
        File.Move(prepared, archivedEvidence); // ordinary incomplete copy of the journal
        byte[] archived = File.ReadAllBytes(archivedEvidence);

        Assert.Equal(Journal.RecoveryState.UnknownPreserve, Inspect(intent.Id));
        Assert.Throws<InvalidDataException>(() => Journal.Complete(GameRoot, intent, added.Id, CancellationToken.None));
        var review = Journal.Review(GameRoot, Library, CancellationToken.None);
        var entry = Assert.Single(review.Entries);
        Assert.Equal(intent.Id.ToString("N"), entry.OperationId);
        Assert.Equal(nameof(Journal.RecoveryState.UnknownPreserve), entry.State);
        Assert.False(review.Truncated);

        Assert.False(File.Exists(prepared));
        Assert.Equal(completed, Assert.Single(Directory.GetFiles(journal)));
        Assert.Equal(completionMarker, File.ReadAllBytes(completed));
        Assert.Equal(archived, File.ReadAllBytes(archivedEvidence));
        Assert.Equal(originalExecutable, File.ReadAllBytes(exe));
        Assert.Equal(originalLibrary, File.ReadAllBytes(LibraryPath));
        Assert.Equal(originalZip, File.ReadAllBytes(Zip));
    }

    [Fact]
    public void An_ordinary_renamed_executable_is_not_mistaken_for_the_recorded_published_leaf()
    {
        var intent = Prepare(Guid.NewGuid());
        string installed = Path.Combine(GameRoot, intent.InstalledLeaf);
        ZipFile.ExtractToDirectory(Zip, installed);
        string expected = Path.Combine(installed, "bin", "Game.exe");
        string renamed = Path.Combine(installed, "bin", "RenamedGame.exe");
        byte[] executableBytes = File.ReadAllBytes(expected);
        byte[] archiveBytes = File.ReadAllBytes(Zip);
        string journal = Assert.Single(Directory.GetFiles(Path.Combine(GameRoot, JournalLeaf)));
        byte[] evidenceBytes = File.ReadAllBytes(journal);
        File.Move(expected, renamed);

        Assert.Equal(Journal.RecoveryState.UnknownPreserve, Inspect(intent.Id));
        var row = Assert.Single(Journal.Review(GameRoot, Library, CancellationToken.None).Entries);
        Assert.Equal(intent.Id.ToString("N"), row.OperationId);
        Assert.Equal(nameof(Journal.RecoveryState.UnknownPreserve), row.State);
        Assert.False(File.Exists(expected));
        Assert.Equal(executableBytes, File.ReadAllBytes(renamed));
        Assert.Equal(evidenceBytes, File.ReadAllBytes(journal));
        Assert.Equal(archiveBytes, File.ReadAllBytes(Zip));

        File.Move(renamed, expected); // explicit fixture action, not recovery
        Assert.Equal(Journal.RecoveryState.PublishedUnregisteredOrMetadataRemovedPreserve, Inspect(intent.Id));
        Assert.Equal(executableBytes, File.ReadAllBytes(expected));
    }

    [Fact]
    public void A_cancelled_review_is_not_an_empty_success_and_the_next_review_remains_read_only_and_bounded()
    {
        var intents = Enumerable.Range(0, 33).Select(_ => Prepare(Guid.NewGuid())).ToArray();
        string journal = Path.Combine(GameRoot, JournalLeaf);
        var prepared = Directory.GetFiles(journal).ToDictionary(path => path, File.ReadAllBytes, StringComparer.Ordinal);
        var cancelled = new CancellationToken(canceled: true);

        Assert.ThrowsAny<OperationCanceledException>(() => Journal.Review(GameRoot, Library, cancelled));

        var review = Journal.Review(GameRoot, Library, CancellationToken.None);
        Assert.True(review.Truncated);
        Assert.Equal(32, review.Entries.Count);
        var known = intents.Select(intent => intent.Id.ToString("N")).ToHashSet(StringComparer.Ordinal);
        Assert.All(review.Entries, entry =>
        {
            Assert.True(known.Remove(entry.OperationId));
            Assert.Equal(nameof(Journal.RecoveryState.PreparedNoFilesystemObserved), entry.State);
        });
        Assert.Single(known);
        Assert.Equal(prepared.Keys.Order(StringComparer.Ordinal), Directory.GetFiles(journal).Order(StringComparer.Ordinal));
        Assert.All(prepared, entry => Assert.Equal(entry.Value, File.ReadAllBytes(entry.Key)));
        Assert.Equal(journal, Assert.Single(Directory.EnumerateFileSystemEntries(GameRoot)));
        Assert.False(File.Exists(LibraryPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void One_review_uses_one_library_observation_even_if_unavailable(bool unavailable)
    {
        for (int i = 0; i < 2; i++)
        {
            var intent = Prepare(Guid.NewGuid());
            string installed = Path.Combine(GameRoot, intent.InstalledLeaf);
            ZipFile.ExtractToDirectory(Zip, installed);
            Library.Add(new AddManualGameRequest("Fixture " + i, Path.Combine(installed, "bin", "Game.exe")));
        }

        int reads = 0;
        IReadOnlyList<ManualGameDto> Observe()
        {
            reads++;
            if (unavailable) throw new IOException("Controlled library unavailable.");
            return reads == 1 ? Library.List() : [];
        }

        var rows = Journal.Review(GameRoot, Observe, default).Entries;

        Assert.Equal(1, reads);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal(unavailable
            ? "UnknownPreserve" : "ReferencedPreserve", row.State));
    }

    private Journal.Intent Prepare(Guid id, CancellationToken token = default)
    {
        byte[] bytes = File.ReadAllBytes(Zip);
        return Journal.Prepare(GameRoot, id, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length, RelativeExe, token);
    }

    private Journal.RecoveryState Inspect(Guid id) => Journal.Inspect(GameRoot, id, Library, CancellationToken.None);
    public void Dispose() => Directory.Delete(_scratch, recursive: true);
}
