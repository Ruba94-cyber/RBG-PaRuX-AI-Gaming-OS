using System.Security.Cryptography;
using PaRuX.Server.Orchestration.Gaming;
using Xunit;
using Change = PaRuX.Server.Orchestration.Gaming.ScopedEmulatorRestoreReviewedPlan.FileChange;
using Content = PaRuX.Server.Orchestration.Gaming.ScopedEmulatorRestoreReviewedPlan.Content;

namespace PaRuX.Server.Tests;

public sealed class ScopedEmulatorRestoreReviewedPlanTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-scope-review-").FullName;
    private static readonly string Game = new('a', 32);
    private static readonly string Archive = new('b', 32);
    private static readonly string ArchiveSha = new('c', 64);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private ScopedEmulatorRestoreReviewedPlan Plan(params Change[] entries) =>
        ScopedEmulatorRestoreReviewedPlan.Build(Game, Archive, ArchiveSha, _root, entries);

    private static Content Bytes(byte[] bytes) => new(bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));

    [Fact]
    public void Real_destination_content_drift_and_empty_or_missing_are_different_reviews()
    {
        string dest = Path.Combine(_root, "progress.dat");
        var incoming = Bytes([10, 20, 30]);
        Change Observe() => new("progress.dat", File.Exists(dest) ? Bytes(File.ReadAllBytes(dest)) : null, incoming);

        var absent = Plan(Observe());
        Assert.False(File.Exists(dest));
        Assert.True(Plan(Observe()).MatchesReview(absent.Fingerprint));
        File.WriteAllBytes(dest, []);
        var empty = Plan(Observe());
        Assert.False(empty.MatchesReview(absent.Fingerprint));
        File.WriteAllBytes(dest, [1, 2, 3]);
        var reviewed = Plan(Observe());
        Assert.False(reviewed.MatchesReview(empty.Fingerprint));
        File.WriteAllBytes(dest, [1, 2, 4]);  // same length, different content
        Assert.False(Plan(Observe()).MatchesReview(reviewed.Fingerprint));
        Assert.Equal(new byte[] { 1, 2, 4 }, File.ReadAllBytes(dest));
        Assert.Equal(dest, Assert.Single(Directory.GetFileSystemEntries(_root)));
    }

    [Fact]
    public void Exact_archive_game_and_canonical_target_are_bound_and_inputs_are_snapshotted()
    {
        Change[] entries = [new("z.dat", null, Bytes([42])), new("Slot/été.dat", Bytes([2]), Bytes([1]))];
        var reviewed = Plan(entries);
        Assert.True(Plan(entries.Reverse().ToArray()).MatchesReview(reviewed.Fingerprint.ToUpperInvariant()));
        Assert.False(reviewed.MatchesReview("invalid"));
        Assert.False(reviewed.MatchesReview(null));
        Assert.Equal("Slot/été.dat", reviewed.Files[0].Name);
        Assert.False(ScopedEmulatorRestoreReviewedPlan.Build(new string('d', 32), Archive, ArchiveSha, _root, entries)
            .MatchesReview(reviewed.Fingerprint));
        Assert.False(ScopedEmulatorRestoreReviewedPlan.Build(Game, new string('d', 32), ArchiveSha, _root, entries)
            .MatchesReview(reviewed.Fingerprint));
        Assert.False(ScopedEmulatorRestoreReviewedPlan.Build(Game, Archive, new string('d', 64), _root, entries)
            .MatchesReview(reviewed.Fingerprint));
        Assert.False(ScopedEmulatorRestoreReviewedPlan.Build(Game, Archive, ArchiveSha, Path.Combine(_root, "other"), entries)
            .MatchesReview(reviewed.Fingerprint));
        var beforeMutation = reviewed.Fingerprint;
        entries[0] = new("other.dat", null, Bytes([6]));
        Assert.Equal(beforeMutation, reviewed.Fingerprint);
        Assert.Equal("z.dat", reviewed.Files[1].Name);
        Assert.False(Plan(entries).MatchesReview(beforeMutation));
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    [Fact]
    public void Rejects_file_aliases_file_parent_collisions_invalid_ids_and_oversized_review_inputs()
    {
        var content = Bytes([1]);
        Assert.Throws<InvalidDataException>(() => Plan(new("Save.dat", null, content), new("save.DAT", null, content)));
        Assert.Throws<InvalidDataException>(() => Plan(new("SAVE", null, content), new("save/slot.dat", null, content)));
        Assert.Throws<InvalidDataException>(() => Plan(new Change("../outside.dat", null, content)));
        Assert.Throws<InvalidDataException>(() => Plan(new Change("stream:invalid.dat", null, content)));
        Assert.Throws<InvalidDataException>(() => Plan(new Change("good.dat", null, new(1, "bad"))));
        Assert.Throws<InvalidDataException>(() => Plan(new("a.dat", null, new(ScopedEmulatorRestoreReviewedPlan.MaxBytes, content.Sha256)),
            new("b.dat", null, content)));
        Assert.Throws<InvalidDataException>(() => Plan(new("a.dat", new(ScopedEmulatorRestoreReviewedPlan.MaxBytes, content.Sha256), content),
            new("b.dat", content, content)));
        Assert.Throws<InvalidDataException>(() => Plan(Enumerable.Range(0, ScopedEmulatorRestoreReviewedPlan.MaxFiles + 1)
            .Select(i => new Change(i + ".dat", null, content)).ToArray()));
        Assert.Throws<InvalidDataException>(() => ScopedEmulatorRestoreReviewedPlan.Build("bad", Archive, ArchiveSha, _root,
            [new("good.dat", null, content)]));
        Assert.Throws<InvalidDataException>(() => ScopedEmulatorRestoreReviewedPlan.Build(Game, Archive, ArchiveSha,
            _root + Path.DirectorySeparatorChar, [new("good.dat", null, content)]));
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }
    [Fact]
    public async Task Bounded_reader_rejects_over_budget_before_reading_and_growth_after_initial_length()
    {
        using var unchanged = new MemoryStream([1, 2, 3]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            GameSaveBackupService.HashBoundedExactAsync(unchanged, 3, 2, () => { }, default));
        Assert.Equal(0, unchanged.Position);
        Assert.Equal(Bytes([1, 2, 3]).Sha256.ToLowerInvariant(),
            await GameSaveBackupService.HashBoundedExactAsync(unchanged, 3, 3, () => { }, default));

        using var growing = new GrowingStream();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            GameSaveBackupService.HashBoundedExactAsync(growing, 3, 3, () => { }, default));
        Assert.Equal(3, growing.Position); // no excess bytes hashed
    }

    private sealed class GrowingStream : MemoryStream
    {
        public GrowingStream()
        {
            Write(new byte[] { 1, 2, 3 });
            Position = 0;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer, cancellationToken);
            if (read > 0) SetLength(4);
            return read;
        }
    }

}
