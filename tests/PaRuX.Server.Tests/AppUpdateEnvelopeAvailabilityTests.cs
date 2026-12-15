using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AppUpdateEnvelopeAvailabilityTests
{
    private static AppReleaseStatus Published() => new()
    {
        CurrentVersion = "1.8.0", LatestVersion = "4.10.0", ReleaseName = "Stable fixture",
        CheckSucceeded = true, UpdateAvailable = true, DiscoveryState = "verified-release"
    };

    [Theory]
    [InlineData("http")]
    [InlineData("body")]
    [InlineData("over-bound")]
    [InlineData("transport-timeout")]
    [InlineData("invalid-envelope")]
    public async Task Envelope_failure_does_not_erase_a_published_release_or_offer_an_installer(string failure)
    {
        AppReleaseStatus status = Published();
        await Observe(status, _ => failure switch
        {
            "http" => Task.FromException<string>(new HttpRequestException("private fixture response")),
            "body" => Task.FromException<string>(new IOException("private fixture body")),
            "over-bound" => Task.FromException<string>(new InvalidDataException("private fixture size")),
            "transport-timeout" => Task.FromCanceled<string>(new CancellationToken(true)),
            _ => Task.FromResult("not a signed envelope")
        });
        AssertPublishedWithoutInstaller(status);
        Assert.DoesNotContain("private fixture", status.SecureInstallerMessage);
    }

    [Fact]
    public async Task A_bounded_envelope_wait_keeps_publication_even_after_late_transport_completion()
    {
        AppReleaseStatus status = Published();
        using var fallback = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await Observe(status, async token =>
        {
            using var observer = CancellationTokenSource.CreateLinkedTokenSource(token, fallback.Token);
            try { await Task.Delay(Timeout.Infinite, observer.Token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return "late bytes that must not reach signature review";
            }
            throw new InvalidOperationException("The read did not receive a separate deadline.");
        }, timeout: TimeSpan.FromMilliseconds(50));
        Assert.False(fallback.IsCancellationRequested);
        AssertPublishedWithoutInstaller(status);
        Assert.DoesNotContain("manifest rejected", status.SecureInstallerMessage);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_an_envelope_availability_result()
    {
        AppReleaseStatus status = Published();
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Observe(status, token =>
        {
            cancel.Cancel();
            return Task.FromCanceled<string>(token);
        }, cancel.Token));
        Assert.Equal(string.Empty, status.SecureInstallerMessage);
    }

    [Fact]
    public void Discovery_keeps_real_observation_after_existing_trust_gates()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "AppUpdateClient.cs"));
        int trust = source.IndexOf("if (!ReleaseTrustAnchor.IsConfigured)", StringComparison.Ordinal);
        int helper = source.IndexOf("try { AppUpdateInstallBoundary.ResolveProtectedHelperPath(); }", StringComparison.Ordinal);
        int envelope = source.IndexOf("await ObserveSignedEnvelopeAsync(status, latest, msi, ReleaseTrustAnchor.PublicKeyPem,", StringComparison.Ordinal);
        int discoveryFailure = source.IndexOf("catch (OperationCanceledException) when (ct.IsCancellationRequested)", StringComparison.Ordinal);
        Assert.True(trust >= 0 && trust < helper && helper < envelope && envelope < discoveryFailure);
        string path = source[envelope..discoveryFailure];
        Assert.Contains("SignedAppUpdateVerifier.MaximumEnvelopeBytes, githubToken, envelopeCt", path);
        Assert.Contains("return status;", path);
    }

    private static Task Observe(AppReleaseStatus status, Func<CancellationToken, Task<string>> read,
        CancellationToken ct = default, TimeSpan? timeout = null)
        => AppUpdateClient.ObserveSignedEnvelopeAsync(status, "4.10.0", new(), "non-key fixture marker", read, ct, timeout);

    private static void AssertPublishedWithoutInstaller(AppReleaseStatus status)
    {
        Assert.True(status.CheckSucceeded);
        Assert.True(status.UpdateAvailable);
        Assert.Equal("4.10.0", status.LatestVersion);
        Assert.Equal("verified-release", status.DiscoveryState);
        Assert.False(status.SecureInstallerReady);
        Assert.Null(status.SignedManifest);
        Assert.Null(status.SignedEnvelopeJson);
        Assert.Null(status.SourceCommit);
        Assert.Null(status.InstallerAssetApiUrl);
        Assert.NotEmpty(status.SecureInstallerMessage);
    }
}
