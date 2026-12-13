using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class UpdateManagerSessionTests
{
    [Fact]
    public void StaleReadbackCannotReopenThePreviousCardOrEndTheCurrentCheck()
    {
        var scope = new UpdateManagerSession();
        object old = scope.BeginRefresh()!;
        object current = scope.BeginRefresh()!;
        scope.EndRefresh(old);
        Assert.False(scope.IsCurrent(old));
        Assert.True(scope.IsCurrent(current));
        Assert.Null(scope.BeginAction(old));
        Assert.Null(scope.BeginAction(current));
        scope.EndRefresh(current);
        Assert.NotNull(scope.BeginAction(current));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RefreshOrHideDiscardsOutstandingConsentAndDefersNewWorkUntilReleased(bool refresh)
    {
        var scope = new UpdateManagerSession();
        object card = Publish(scope);
        var review = scope.BeginAction(card)!;
        Assert.Null(scope.BeginAction(card));
        if (refresh) Assert.Null(scope.BeginRefresh());
        else scope.Hide();
        Assert.False(scope.AcceptConsent(review));
        Assert.Null(scope.BeginAction(card));
        Assert.Equal(refresh, scope.EndAction(review));
        Assert.NotNull(scope.BeginAction(Publish(scope)));
    }

    [Fact]
    public void ApprovedTransferSurvivesADeferredRefreshButNotViewRetirement()
    {
        var scope = new UpdateManagerSession();
        object card = Publish(scope);
        var transfer = scope.BeginAction(card)!;
        Assert.True(scope.AcceptConsent(transfer));
        Assert.False(scope.AcceptConsent(transfer));
        Assert.Null(scope.BeginRefresh());
        Assert.True(scope.IsCurrent(transfer));
        scope.Hide();
        Assert.False(scope.IsCurrent(transfer));
        Assert.Null(scope.BeginRefresh());
        Assert.True(scope.EndAction(transfer));
        var next = scope.BeginAction(Publish(scope))!;
        Assert.False(scope.EndAction(transfer));
        Assert.False(scope.AcceptConsent(transfer));
        Assert.True(scope.AcceptConsent(next));
    }

    [Fact]
    public void AnMsiCardTakesAPrivateCopyOfExactManifestAndAsset()
    {
        var release = new AppReleaseStatus
        {
            UpdateAvailable = true, SecureInstallerReady = true, SignedEnvelopeJson = "envelope A",
            InstallerAssetApiUrl = "asset A",
            SignedManifest = new()
            {
                Version = "4.12.0", Architecture = "win-x64", SourceCommit = "source A",
                PackageUrl = "package A", PackageSha256 = "digest A", PackageSizeBytes = 123
            }
        };
        var card = ReviewedMsiUpdate.Capture(release)!;
        release.SignedManifest.Version = "4.13.0";
        release.SignedManifest.SourceCommit = "source B";
        release.SignedManifest.PackageUrl = "package B";
        release.SignedManifest.PackageSha256 = "digest B";
        release.SignedManifest.PackageSizeBytes = 456;
        release.SignedEnvelopeJson = "envelope B";
        release.InstallerAssetApiUrl = "asset B";

        var first = card.ToDownloadRequest();
        Assert.Equal("4.12.0", first.SignedManifest!.Version);
        Assert.Equal("source A", first.SignedManifest.SourceCommit);
        Assert.Equal("package A", first.SignedManifest.PackageUrl);
        Assert.Equal("digest A", first.SignedManifest.PackageSha256);
        Assert.Equal(123, first.SignedManifest.PackageSizeBytes);
        Assert.Equal("envelope A", first.SignedEnvelopeJson);
        Assert.Equal("asset A", first.InstallerAssetApiUrl);
        first.SignedManifest.Version = "changed";
        Assert.Equal("4.12.0", card.ToDownloadRequest().SignedManifest!.Version);
    }

    [Theory]
    [InlineData(false, true, true, "valid")]
    [InlineData(true, false, true, "valid")]
    [InlineData(true, true, false, "valid")]
    [InlineData(true, true, true, null)]
    [InlineData(true, true, true, " ")]
    public void MissingApplicationEligibilityDoesNotCreateACard(bool update, bool ready, bool manifest, string? envelope)
    {
        var release = new AppReleaseStatus
        {
            UpdateAvailable = update, SecureInstallerReady = ready, SignedEnvelopeJson = envelope,
            SignedManifest = manifest ? new() : null
        };
        Assert.Null(ReviewedMsiUpdate.Capture(release));
    }

    private static object Publish(UpdateManagerSession scope)
    {
        object revision = scope.BeginRefresh()!;
        scope.EndRefresh(revision);
        return revision;
    }
}
