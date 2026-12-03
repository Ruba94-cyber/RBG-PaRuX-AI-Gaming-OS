using PaRuX.Services;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameModDropInReviewPolicyTests
{
    private static readonly string Folder = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "example-paRuX-mods"));
    private static readonly string Hash = new('a', 64);
    private const string Asset = "assets/draft.png";

    [Theory]
    [InlineData("installed", "none", true)]
    [InlineData("installed", "pending", true)]
    [InlineData("installed", "staged", false)]
    [InlineData("installed", "unverified", false)]
    [InlineData("changed", "none", false)]
    [InlineData("missing", "none", false)]
    public void Only_verified_installed_zips_can_stage_or_resume_backups(string state, string archive, bool expected) =>
        Assert.Equal(expected, GameModDropInReviewPolicy.CanStageBackup(state, archive, Hash));

    [Theory]
    [InlineData("installed", "none", true)]
    [InlineData("missing", "none", true)]
    [InlineData("backup-only", "staged", false)]
    [InlineData("backup-only", "none", false)]
    [InlineData("installed", "staged", false)]
    [InlineData("installed", "pending", false)]
    [InlineData("changed", "none", false)]
    [InlineData("unsafe", "none", false)]
    [InlineData("unbound", "none", false)]
    [InlineData("unverified", "none", false)]
    [InlineData("unknown", "none", false)]
    [InlineData("installed", null, false)]
    public void Only_confirmed_live_or_absent_zips_without_backup_evidence_show_removal(
        string state, string? archiveState, bool expected) =>
        Assert.Equal(expected, GameModDropInReviewPolicy.CanRemove(state, archiveState));

    [Theory]
    [InlineData("backup-only", "staged", true)]
    [InlineData("backup-only", "pending", false)]
    [InlineData("backup-only", "unverified", false)]
    [InlineData("installed", "staged", false)]
    [InlineData("missing", "staged", false)]
    [InlineData("unsafe", "staged", false)]
    public void Only_verified_backup_and_absent_zip_can_offer_restore(string state, string archiveState, bool allowed)
    {
        Assert.Equal(allowed, GameModDropInReviewPolicy.CanRestoreBackup(state, archiveState, Hash));
        Assert.False(GameModDropInReviewPolicy.CanRestoreBackup(state, archiveState, "unverified"));
    }

    [Fact]
    public void Restore_confirmation_rechecks_exact_selected_receipt_and_original_path()
    {
        var reviewed = new GameModDropInReceiptDto("one", "Fixture", Folder, Path.Combine(Folder, "one.zip"),
            Hash, Hash, DateTime.UnixEpoch, "backup-only", "") { ArchiveState = "staged" };
        var confirmed = reviewed with { State = "installed" };
        Assert.True(GameModDropInReviewPolicy.IsConfirmedRestore(reviewed, confirmed));
        Assert.False(GameModDropInReviewPolicy.IsConfirmedRestore(reviewed, reviewed));
        Assert.False(GameModDropInReviewPolicy.IsConfirmedRestore(reviewed, confirmed with { Id = "other" }));
        Assert.False(GameModDropInReviewPolicy.IsConfirmedRestore(reviewed, confirmed with { ArchiveState = "none" }));
        Assert.False(GameModDropInReviewPolicy.IsConfirmedRestore(reviewed, confirmed with { InstalledSha256 = new string('b', 64) }));
        Assert.False(GameModDropInReviewPolicy.IsConfirmedRestore(reviewed, confirmed with { InstalledFile = Path.Combine(Folder, "other.zip") }));
    }

    [Theory]
    [InlineData("installed", "staged", true, true)]
    [InlineData("installed", "staged", false, false)]
    [InlineData("installed", "pending", true, false)]
    [InlineData("backup-only", "staged", true, false)]
    [InlineData("installed", "none", true, false)]
    [InlineData("unverified", "staged", true, false)]
    public void Read_only_review_requires_the_exact_installed_staged_and_closed_selection(
        string state, string archive, bool closed, bool allowed)
    {
        var selected = ReviewFixture() with { State = state, ArchiveState = archive };
        var request = GameModDropInReviewPolicy.DetachReviewRequest(selected, closed);
        if (allowed)
            Assert.Equal(new(selected.Id, selected.InstalledSha256), request);
        else
            Assert.Null(request);
        Assert.Null(GameModDropInReviewPolicy.DetachReviewRequest(selected with { InstalledSha256 = "bad" }, true));
        Assert.Null(GameModDropInReviewPolicy.DetachReviewRequest(selected with { Id = "other" }, true));
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("blocked")]
    [InlineData("unknown")]
    [InlineData("unsupported")]
    [InlineData(null)]
    public void Matched_pair_and_reverse_evidence_are_reported_independently(string? state)
    {
        var request = GameModDropInReviewPolicy.DetachReviewRequest(ReviewFixture(), true)!;
        var response = new GameModDropInDetachPreviewDto(request.ReceiptId, Hash.ToUpperInvariant(), "verified-pair")
            { ReverseDependencyState = state };
        var reviewed = GameModDropInReviewPolicy.BindDetachReview(request, response);
        Assert.True(reviewed.PairVerified);
        Assert.Equal(state switch
        {
            "clear" => GameModReverseReview.Clear,
            "blocked" => GameModReverseReview.Blocked,
            _ => GameModReverseReview.Unknown
        }, reviewed.Dependencies);
        foreach (var notBound in new[]
        {
            null, response with { State = "unsupported" },
            response with { ReceiptId = new string('b', 32) },
            response with { InstalledSha256 = new string('b', 64) }
        })
        {
            var rejected = GameModDropInReviewPolicy.BindDetachReview(request, notBound);
            Assert.False(rejected.PairVerified);
            Assert.Equal(GameModReverseReview.Unknown, rejected.Dependencies);
        }

        Assert.False(GameModDropInReviewPolicy.CanRemove("installed", "staged"));
        Assert.False(GameModDropInReviewPolicy.CanRestoreBackup("installed", "staged", Hash));
    }

    [Fact]
    public void Review_attempts_reject_duplicate_and_overdue_callbacks_after_selection_or_dialog_changes()
    {
        using var review = new GameModDetachReviewAttempt();
        var first = review.TryBegin()!;
        Assert.True(review.IsBusy);
        Assert.True(review.Owns(first));
        Assert.Null(review.TryBegin());

        review.Invalidate();
        Assert.True(first.IsCancellationRequested);
        Assert.False(review.Owns(first));
        var second = review.TryBegin()!;
        review.Finish(first);
        Assert.True(review.Owns(second));
        review.Dispose();
        Assert.True(second.IsCancellationRequested);
        Assert.False(review.Owns(second));
        Assert.Null(review.TryBegin());
        review.Finish(second);
    }

    private static GameModDropInReceiptDto ReviewFixture() =>
        new(new string('a', 32), "Fixture", Folder, Path.Combine(Folder, "ordinary.zip"),
            Hash, Hash, DateTime.UnixEpoch, "installed", "") { ArchiveState = "staged" };

    [Fact]
    public void Invalid_backup_hash_never_authorizes_a_stage() =>
        Assert.False(GameModDropInReviewPolicy.CanStageBackup("installed", "none", "bad"));

    [Fact]
    public void Normalized_target_and_same_reviewed_asset_are_accepted() =>
        Assert.True(GameModDropInReviewPolicy.Matches(Hash, Folder, Asset,
            Hash.ToUpperInvariant(), Folder + Path.DirectorySeparatorChar, @"ASSETS\draft.png"));

    [Fact]
    public void Unreviewed_bundle_or_target_is_rejected()
    {
        Assert.False(GameModDropInReviewPolicy.Matches(Hash, Folder, Asset, new string('b', 64), Folder, Asset));
        Assert.False(GameModDropInReviewPolicy.Matches(Hash, Folder, Asset, Hash, Path.Combine(Folder, "other"), Asset));
        Assert.False(GameModDropInReviewPolicy.Matches(Hash, Folder, Asset, Hash, Folder, "assets/other.png"));
    }

    [Fact]
    public void Relative_or_malformed_identity_is_not_confirmation()
    {
        Assert.False(GameModDropInReviewPolicy.Matches("invalid", Folder, Asset, "invalid", Folder, Asset));
        Assert.False(GameModDropInReviewPolicy.Matches(Hash, Folder, Asset, Hash, "mods", Asset));
        Assert.False(GameModDropInReviewPolicy.Matches(Hash, Folder, Asset, Hash, Folder, null));
    }
}
