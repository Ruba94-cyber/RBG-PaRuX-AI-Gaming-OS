using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AppUpdateActionVersionTests
{
    [Theory]
    [InlineData("5.1.10", "5.1.9")]
    [InlineData("5.1.10", "5.1.10")]
    [InlineData("5.1.10", "v5.1.11")]
    [InlineData("5.1.10", "5.1.011")]
    [InlineData("05.1.10", "5.1.11")]
    [InlineData("5.1.10.0", "5.1.11")]
    public void Replayed_or_unconfirmed_versions_cannot_prepare_an_update(string installed, string signed)
    {
        Assert.Throws<InvalidDataException>(() => AppUpdateClient.RequireNewerMsiVersion(installed, signed));
    }

    [Theory]
    [InlineData("5.1.9", "5.1.10")]
    [InlineData("5.1.65535", "5.2.0")]
    public void Exact_newer_signed_version_is_the_unchanged_package_target(string installed, string signed)
    {
        Assert.Equal(signed, AppUpdateClient.RequireNewerMsiVersion(installed, signed));
    }

    [Fact]
    public void Download_entry_rechecks_installed_version_after_authentication_and_before_transfer_or_staging()
    {
        const string relative = "src/PaRuX.App/Services/AppUpdateClient.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int method = view.IndexOf("public async Task<string> DownloadVerifiedMsiAsync(", StringComparison.Ordinal);
        Assert.True(method >= 0);
        string entry = view[method..];
        int verified = entry.IndexOf("RequireReviewedManifest(", StringComparison.Ordinal);
        int target = entry.IndexOf("RequireNewerMsiVersion(CurrentVersion, manifest.Version)", StringComparison.Ordinal);
        int create = entry.IndexOf("PrepareManagedMsiCacheDirectory(installedDataRoot, manifest.PackageSha256, ct);", StringComparison.Ordinal);
        int transfer = entry.IndexOf("await DownloadHttp.SendAsync(", StringComparison.Ordinal);
        Assert.True(verified >= 0 && target > verified && create > target && transfer > create);
    }
}
