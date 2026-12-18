using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AppUpdateEnvelopeAvailabilityTests
{
    [Theory]
    [InlineData(206, false)]
    [InlineData(202, false)]
    [InlineData(200, true)]
    [InlineData(404, false)]
    public async Task Published_envelope_requires_a_whole_200_response_before_reading(int statusCode, bool contentRange)
    {
        byte[] bytes = "{}"u8.ToArray();
        using var source = new TrackingStream(bytes);
        using var content = new StreamContent(source);
        content.Headers.ContentLength = bytes.Length;
        if (contentRange)
            content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-1/4");
        using var response = new HttpResponseMessage((System.Net.HttpStatusCode)statusCode) { Content = content };

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            AppUpdateClient.ReadPublishedEnvelopeAsync(response, PublishedAsset(bytes, true), CancellationToken.None));
        Assert.Equal(0, source.ReadCalls);
    }

    private sealed class TrackingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public int ReadCalls { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private static async Task<string> ReadContent(
        HttpContent content, AppUpdateClient.ReleaseAsset asset, CancellationToken ct)
    {
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = content };
        return await AppUpdateClient.ReadPublishedEnvelopeAsync(response, asset, ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Published_envelope_preserves_exact_utf8_with_or_without_independent_digest(bool hasDigest)
    {
        byte[] bytes = """{"note":"È già firmato"}"""u8.ToArray();
        using var content = new ByteArrayContent(bytes);
        var release = PublishedAsset(bytes, hasDigest);

        string text = await ReadContent(content, release, CancellationToken.None);

        Assert.Equal(System.Text.Encoding.UTF8.GetString(bytes), text);
    }

    [Theory]
    [InlineData("advertised-length")]
    [InlineData("truncated-body")]
    [InlineData("extra-byte")]
    [InlineData("wrong-digest")]
    [InlineData("malformed-digest")]
    [InlineData("invalid-utf8")]
    public async Task Published_envelope_rejects_contradictory_exact_byte_evidence(string conflict)
    {
        byte[] valid = """{"manifest":"fixture"}"""u8.ToArray();
        byte[] readable = conflict switch
        {
            "truncated-body" => valid[..^1],
            "extra-byte" => [.. valid, (byte)' '],
            "invalid-utf8" => [0xff, .. valid[1..]],
            _ => valid
        };
        using var content = new StreamContent(new MemoryStream(readable));
        var release = PublishedAsset(conflict == "invalid-utf8" ? readable : valid, hasDigest: true);
        // Assert against contradictory body even when the transport claims the expected length.
        content.Headers.ContentLength = conflict == "advertised-length" ? valid.Length + 1 : valid.Length;
        if (conflict == "wrong-digest") release.Digest = "sha256:" + new string('0', 64);
        if (conflict == "malformed-digest") release.Digest = "sha256:" + new string('0', 63);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ReadContent(content, release, CancellationToken.None));
    }

    [Fact]
    public async Task Published_envelope_keeps_caller_cancellation()
    {
        byte[] bytes = "{}"u8.ToArray();
        using var content = new ByteArrayContent(bytes);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ReadContent(content, PublishedAsset(bytes, true), cancel.Token));
    }

    [Fact]
    public async Task A_conflicting_download_keeps_release_informational_and_offers_no_installer()
    {
        byte[] valid = "{}"u8.ToArray();
        using var content = new ByteArrayContent(valid);
        var release = PublishedAsset(valid, hasDigest: true);
        release.Digest = "sha256:" + new string('0', 64);
        AppReleaseStatus status = Published();

        await Observe(status, ct => ReadContent(content, release, ct));

        AssertPublishedWithoutInstaller(status);
        Assert.DoesNotContain("manifest rejected", status.SecureInstallerMessage, StringComparison.OrdinalIgnoreCase);
    }

    private static AppUpdateClient.ReleaseAsset PublishedAsset(byte[] bytes, bool hasDigest) => new()
    {
        Size = bytes.Length,
        Digest = hasDigest ? "sha256:" + Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(bytes)) : null
    };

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
        Assert.Contains("envelope, githubToken, envelopeCt", path);
        int acquire = source.IndexOf("return await ReadPublishedEnvelopeAsync(response, envelope, ct)", StringComparison.Ordinal);
        int bounded = source.IndexOf("envelope.Size > SignedAppUpdateVerifier.MaximumEnvelopeBytes", StringComparison.Ordinal);
        int assetSelection = source.IndexOf("internal static (ReleaseAsset Msi, ReleaseAsset Envelope)? SelectInstallerAssets", StringComparison.Ordinal);
        Assert.True(acquire >= 0 && acquire < bounded && bounded < assetSelection);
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
