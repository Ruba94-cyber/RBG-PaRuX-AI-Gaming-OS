using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;
using Review = PaRuX.Server.Orchestration.Gaming.GameSaveBackupService.ScopedSingleCreateReview;

namespace PaRuX.Server.Tests;

public sealed class ScopedEmulatorSingleCreateReviewTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-create-review-").FullName;

    [Fact]
    public async Task Reopened_absent_leaf_is_eligible_for_owner_review_only()
    {
        var f = await Setup();
        var reopened = new GameSaveBackupService(Path.GetDirectoryName(Path.GetDirectoryName(f.Ready)!)!, () => false, () => default);
        var before = Snapshot(f);

        Assert.Equal(Review.EligibleForOwnerReviewOnly, await Analyze(f with { Backup = reopened }));
        Assert.False(File.Exists(f.Live));
        Assert.Equal(before, Snapshot(f));
    }

    [Theory]
    [InlineData("archived bytes", (int)Review.MatchingContentsOwnershipUnknown)]
    [InlineData("different byte", (int)Review.DestinationConflict)]
    [InlineData("short", (int)Review.DestinationConflict)]
    public async Task Existing_leaf_is_never_claimed_or_changed(string contents, int expected)
    {
        var f = await Setup();
        File.WriteAllText(f.Live, contents);
        var before = Snapshot(f);

        Assert.Equal((Review)expected, await Analyze(f));
        Assert.Equal(contents, File.ReadAllText(f.Live));
        Assert.Equal(before, Snapshot(f));
    }

    [Fact]
    public async Task Requires_exact_on_disk_prepared_receipt_and_fresh_confirmation()
    {
        var f = await Setup();
        var before = Snapshot(f);
        await Assert.ThrowsAsync<InvalidDataException>(() => Analyze(f, confirmed: false));
        await Assert.ThrowsAsync<InvalidDataException>(() => Analyze(f with
        { Checkpoint = f.Checkpoint with { CheckpointSha256 = new string('0', 64) } }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Analyze(f with
        { Preparation = f.Preparation with { ManifestSha256 = new string('0', 64) } }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Analyze(f, gameRunning: () => true));
        Assert.Equal(before, Snapshot(f));

        string staged = Path.Combine(f.Ready, "000.after");
        File.WriteAllText(staged, "different byte");
        var changed = Snapshot(f);
        await Assert.ThrowsAsync<InvalidDataException>(() => Analyze(f));
        Assert.Equal(changed, Snapshot(f));
        Assert.False(File.Exists(f.Live));
    }

    [Fact]
    public async Task Replacement_is_outside_single_create_review()
    {
        var f = await Setup(replacement: true);
        var before = Snapshot(f);
        Assert.Equal(Review.OutsideSingleCreateScope, await Analyze(f));
        Assert.Equal("prior contents", File.ReadAllText(f.Live));
        Assert.Equal(before, Snapshot(f));
    }

    private sealed record Fixture(GameSaveBackupService Backup, ManualGameLibrary Library, string Live, string Ready,
        GameSaveBackupService.ScopedRestorePreparation Preparation, GameSaveBackupService.ScopedRestoreCheckpoint Checkpoint);

    private async Task<Fixture> Setup(bool replacement = false)
    {
        string managed = Path.Combine(_root, "backups");
        var backup = new GameSaveBackupService(managed, () => false, () => default);
        var library = new ManualGameLibrary(Path.Combine(_root, "games.json"));
        string emulator = Path.Combine(_root, "Dolphin.exe");
        string rom = Path.Combine(_root, "fixture.gcm");
        File.WriteAllText(emulator, "inert");
        File.WriteAllText(rom, "inert");
        var game = library.Add(new("Synthetic fixture", emulator, "", "", ManualEntryKinds.Game, "GameCube / Wii", "dolphin", rom));
        string folder = Directory.CreateDirectory(Path.Combine(_root, "saves")).FullName;
        string live = Path.Combine(folder, "progress.dat");
        File.WriteAllText(live, "archived bytes");
        Assert.True(library.SetEmulatorSaveFolder(game.Id, folder, backup));
        var archive = await backup.CreateReviewedEmulatorBackupAsync(game.Id, folder, game.Name, () => false, default);
        if (replacement) File.WriteAllText(live, "prior contents");
        else File.Delete(live);
        var preview = await backup.PlanScopedEmulatorRestoreAsync(game.Id, archive.Id, archive.ArchiveSha256, folder, () => false, default);
        Assert.True(preview?.Ok);
        string fingerprint = Assert.IsType<string>(preview.ReviewedFingerprint);
        var prepared = await backup.PrepareScopedEmulatorRestoreAsync(library, game.Id, archive.Id, archive.ArchiveSha256,
            folder, fingerprint, true, () => false, default);
        var checkpoint = await backup.CheckpointScopedEmulatorRestoreAsync(library, prepared, fingerprint, true, () => false, default);
        return new(backup, library, live, Path.Combine(managed, GameSaveBackupService.ScopedRestoreStagingFolder,
            prepared.OperationId.ToString("N")), prepared, checkpoint);
    }

    private static Task<Review> Analyze(Fixture f, bool confirmed = true, Func<bool>? gameRunning = null) =>
        f.Backup.AnalyzeScopedEmulatorSingleCreateAsync(f.Library, f.Preparation, f.Checkpoint, f.Preparation.ReviewedFingerprint,
            confirmed, gameRunning ?? (() => false), default);

    private static string[] Snapshot(Fixture f)
    {
        var journal = ScopedEmulatorRestoreJournal.Read(f.Ready, f.Preparation.OperationId, default);
        Assert.Equal(ScopedEmulatorRestoreJournal.Phase.Prepared, journal?.Stage);
        Assert.Equal(0, journal?.Revision);
        return Directory.GetFiles(f.Ready).Concat(Directory.GetFiles(Path.GetDirectoryName(f.Live)!))
            .Order(StringComparer.Ordinal).Select(path => path + "|" + Convert.ToHexString(File.ReadAllBytes(path))).ToArray();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
