using PaRuX.Services;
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
