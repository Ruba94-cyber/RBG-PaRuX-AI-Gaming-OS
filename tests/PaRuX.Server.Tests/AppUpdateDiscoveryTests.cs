using System.Net;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AppUpdateDiscoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GitHub_404_never_proves_that_no_update_exists(bool authenticated)
    {
        AppReleaseStatus result = AppUpdateClient.DiscoveryHttpFailure(
            "1.8.0", HttpStatusCode.NotFound, authenticated);

        Assert.False(result.CheckSucceeded);
        Assert.False(result.UpdateAvailable);
        Assert.Equal("unknown-not-found-or-inaccessible", result.DiscoveryState);
        Assert.Equal(authenticated, result.DiscoveryAuthenticated);
        Assert.Contains("cannot verify", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not performed", result.SecureInstallerMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Unauthenticated_404_explains_the_private_repository_ambiguity_and_opt_in_auth()
    {
        AppReleaseStatus result = AppUpdateClient.DiscoveryHttpFailure(
            "1.8.0", HttpStatusCode.NotFound, authenticated: false);

        Assert.Contains("Private repositories", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(AppUpdateClient.GitHubUpdateTokenEnvironmentVariable, result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rejected_credentials_are_not_reported_as_a_successful_release_check()
    {
        AppReleaseStatus result = AppUpdateClient.DiscoveryHttpFailure(
            "1.8.0", HttpStatusCode.Unauthorized, authenticated: true);

        Assert.False(result.CheckSucceeded);
        Assert.Equal("authentication-rejected", result.DiscoveryState);
        Assert.True(result.DiscoveryAuthenticated);
        Assert.Contains("unknown", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Forbidden_or_rate_limited_discovery_is_explicitly_unverified()
    {
        AppReleaseStatus result = AppUpdateClient.DiscoveryHttpFailure(
            "1.8.0", HttpStatusCode.Forbidden, authenticated: true);

        Assert.False(result.CheckSucceeded);
        Assert.Equal("forbidden-or-rate-limited", result.DiscoveryState);
        Assert.Contains("prevented update verification", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Other_http_failures_do_not_collapse_to_no_update()
    {
        AppReleaseStatus result = AppUpdateClient.DiscoveryHttpFailure(
            "1.8.0", HttpStatusCode.ServiceUnavailable, authenticated: false);

        Assert.False(result.CheckSucceeded);
        Assert.Equal("http-error", result.DiscoveryState);
        Assert.Contains("unknown", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> f) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => f(r, ct);
    }

    private static Task<AppReleaseStatus> Check(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> f, TimeSpan? timeout = null,
        CancellationToken ct = default, string installedVersion = "1.8.0")
        => AppUpdateClient.Current.CheckLatestAsync(
            new HttpClient(new StubHandler(f)) { Timeout = timeout ?? TimeSpan.FromSeconds(5) },
            "http://127.0.0.1/releases/latest", null, installedVersion, ct);

    private static Task<HttpResponseMessage> Respond(HttpStatusCode c, string body = "")
        => Task.FromResult(new HttpResponseMessage(c) { Content = new StringContent(body) });

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "authentication-rejected")]
    [InlineData(HttpStatusCode.Forbidden, "forbidden-or-rate-limited")]
    [InlineData(HttpStatusCode.NotFound, "unknown-not-found-or-inaccessible")]
    [InlineData(HttpStatusCode.InternalServerError, "http-error")]
    public async Task Http_failures_yield_distinct_unverified_states(HttpStatusCode code, string state)
    {
        AppReleaseStatus r = await Check((_, _) => Respond(code));
        Assert.False(r.CheckSucceeded);
        Assert.False(r.UpdateAvailable);
        Assert.Equal(state, r.DiscoveryState);
        Assert.DoesNotContain("up to date", r.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not older", r.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("not json {{")]
    [InlineData("{}")]
    [InlineData("")]
    public async Task Garbage_or_empty_json_is_invalid_metadata_not_no_update(string body)
    {
        AppReleaseStatus r = await Check((_, _) => Respond(HttpStatusCode.OK, body));
        Assert.False(r.CheckSucceeded);
        Assert.Equal("invalid-release-metadata", r.DiscoveryState);
        Assert.DoesNotContain("not older", r.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Exact_limit_fragmented_release_metadata_is_accepted_with_or_without_length(bool hasLength)
    {
        const int cap = 2 * 1024 * 1024;
        using var source = new MetadataStream(PaddedRelease(cap));
        using var content = new StreamContent(source);
        if (hasLength) content.Headers.ContentLength = cap;
        AppReleaseStatus result = await Check((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));

        Assert.True(result.CheckSucceeded);
        Assert.False(result.UpdateAvailable);
        Assert.Equal(cap, source.Consumed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Oversize_release_listing_cannot_confirm_a_release(bool hasLength)
    {
        const int cap = 2 * 1024 * 1024;
        using var source = new MetadataStream(PaddedRelease(cap + 8192));
        using var content = new StreamContent(source);
        if (hasLength) content.Headers.ContentLength = cap + 8192;
        AppReleaseStatus result = await Check((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));

        Assert.False(result.CheckSucceeded);
        Assert.False(result.UpdateAvailable);
        Assert.Equal("invalid-release-metadata", result.DiscoveryState);
        Assert.Equal(hasLength ? 0 : cap + 1, source.Consumed);
    }

    [Theory]
    [InlineData(HttpStatusCode.Created, null, "http-error")]
    [InlineData(HttpStatusCode.NonAuthoritativeInformation, null, "http-error")]
    [InlineData(HttpStatusCode.PartialContent, "bytes 0-63/128", "http-error")]
    [InlineData(HttpStatusCode.PartialContent, null, "http-error")]
    [InlineData(HttpStatusCode.OK, "bytes 0-63/128", "invalid-release-metadata")]
    [InlineData(HttpStatusCode.OK, "unknown range value", "invalid-release-metadata")]
    [InlineData(HttpStatusCode.Found, null, "http-error")]
    public async Task Only_a_whole_200_response_can_confirm_release_availability(
        HttpStatusCode status, string? contentRange, string expectedState)
    {
        using var source = new MetadataStream(PaddedRelease(64));
        using var content = new StreamContent(source);
        if (contentRange is not null)
            Assert.True(content.Headers.TryAddWithoutValidation("Content-Range", contentRange));
        int calls = 0;
        AppReleaseStatus result = await Check((_, _) =>
        {
            calls++;
            var response = new HttpResponseMessage(status) { Content = content };
            if (status == HttpStatusCode.Found)
                response.Headers.Location = new Uri("https://fixture.invalid/unreviewed-release");
            return Task.FromResult(response);
        });

        Assert.Equal(1, calls);
        Assert.Equal(0, source.Consumed);
        Assert.False(result.CheckSucceeded);
        Assert.False(result.UpdateAvailable);
        Assert.False(result.SecureInstallerReady);
        Assert.Equal(expectedState, result.DiscoveryState);
        Assert.DoesNotContain("fixture.invalid", result.Message);
    }

    [Fact]
    public void Discovery_uses_the_direct_client_without_removing_signed_asset_redirect_support()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string text = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "AppUpdateClient.cs"));
        int discovery = text.IndexOf("private static HttpClient CreateApiClient()", StringComparison.Ordinal);
        int download = text.IndexOf("private static HttpClient CreateDownloadClient()", discovery, StringComparison.Ordinal);
        int common = text.IndexOf("private static HttpClient CreateGitHubClient(", download, StringComparison.Ordinal);
        Assert.True(discovery >= 0 && download > discovery && common > download);
        Assert.Contains("allowAutoRedirect: false", text[discovery..download]);
        Assert.Contains("allowAutoRedirect: true", text[download..common]);
        Assert.Contains("AllowAutoRedirect = allowAutoRedirect", text[common..]);
        Assert.Contains("UseDefaultCredentials = false", text[common..]);
    }

    [Fact]
    public async Task A_complete_json_prefix_does_not_confirm_a_truncated_response()
    {
        using var source = new MetadataStream(PaddedRelease(64));
        using var content = new StreamContent(source);
        content.Headers.ContentLength = 128;
        AppReleaseStatus result = await Check((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));

        Assert.False(result.CheckSucceeded);
        Assert.False(result.UpdateAvailable);
        Assert.Equal("invalid-release-metadata", result.DiscoveryState);
    }

    [Fact]
    public async Task A_stalled_body_after_headers_still_hits_the_release_deadline()
    {
        using var source = new MetadataStream(PaddedRelease(64), stall: true);
        using var content = new StreamContent(source);
        AppReleaseStatus result = await Check((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }),
            TimeSpan.FromMilliseconds(150));

        Assert.False(result.CheckSucceeded);
        Assert.Equal("timeout", result.DiscoveryState);
    }

    private static byte[] PaddedRelease(int size)
    {
        byte[] response = new byte[size];
        Array.Fill(response, (byte)' ');
        """{"tag_name":"v1.8.0","draft":false,"prerelease":false}"""u8.CopyTo(response);
        return response;
    }

    private sealed class MetadataStream(byte[] payload, bool stall = false) : Stream
    {
        public int Consumed { get; private set; }
        public override bool CanRead => true;
        public override bool CanWrite => false;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (stall) await Task.Delay(Timeout.Infinite, ct);
            ct.ThrowIfCancellationRequested();
            int amount = Math.Min(701, Math.Min(buffer.Length, payload.Length - Consumed));
            payload.AsSpan(Consumed, amount).CopyTo(buffer.Span);
            Consumed += amount;
            return amount;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Timeout_is_a_typed_unverified_result_not_a_cancellation_or_no_update()
    {
        AppReleaseStatus r = await Check(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage();
        }, TimeSpan.FromMilliseconds(150));
        Assert.False(r.CheckSucceeded);
        Assert.Equal("timeout", r.DiscoveryState);
        Assert.Contains("unknown", r.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Caller_cancellation_still_propagates()
    {
        using var cts = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Check(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage();
        }, null, cts.Token));
    }

    [Theory]
    [InlineData("""{"tag_name":"nightly","draft":false,"prerelease":false}""")]
    [InlineData("""{"tag_name":"v1.8.0-rc.2","draft":false,"prerelease":false}""")]
    [InlineData("""{"tag_name":"v1.8.0+build","draft":false,"prerelease":false}""")]
    [InlineData("""{"tag_name":"v1.8.0.0","draft":false,"prerelease":false}""")]
    [InlineData("""{"tag_name":"v256.0.0","draft":false,"prerelease":false}""")]
    [InlineData("""{"tag_name":"v1.08.0","draft":false,"prerelease":false}""")]
    [InlineData("""{"tag_name":"vv1.8.0","draft":false,"prerelease":false}""")]
    [InlineData("""{"tag_name":" v1.8.0 ","draft":false,"prerelease":false}""")]
    [InlineData("""{"tag_name":"v1.9.0","draft":true,"prerelease":false}""")]
    [InlineData("""{"tag_name":"v1.7.0","draft":false,"prerelease":true}""")]
    [InlineData("""{"tag_name":"v1.9.0","draft":true,"draft":false,"prerelease":false}""")]
    [InlineData("""{"tag_name":"v1.9.0","draft":false,"PreRelease":true,"prerelease":false}""")]
    [InlineData("""{"tag_name":"v1.8.0","draft":false,"Draft":false,"prerelease":false}""")]
    public async Task Nonstable_or_invalid_release_metadata_cannot_confirm_update_availability(string body)
    {
        int calls = 0;
        AppReleaseStatus release = await Check((request, _) =>
        {
            calls++;
            Assert.Equal("/releases/latest", request.RequestUri?.AbsolutePath);
            return Respond(HttpStatusCode.OK, body);
        });

        Assert.Equal(1, calls);
        Assert.False(release.CheckSucceeded);
        Assert.False(release.UpdateAvailable);
        Assert.False(release.SecureInstallerReady);
        Assert.Null(release.LatestVersion);
        Assert.Equal("invalid-release-metadata", release.DiscoveryState);
        Assert.DoesNotContain("not older", release.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("v1.7.0")]
    [InlineData("v1.8.0")]
    [InlineData("v1.9.0")]
    public async Task A_correct_tag_never_substitutes_for_explicit_stable_flags(string tag)
    {
        string[] invalid =
        [
            "", ",\"draft\":false", ",\"prerelease\":false",
            ",\"draft\":null,\"prerelease\":false", ",\"draft\":false,\"prerelease\":null",
            ",\"draft\":\"false\",\"prerelease\":false", ",\"draft\":false,\"prerelease\":0"
        ];
        foreach (string flags in invalid)
        {
            string body = "{\"tag_name\":\"" + tag + "\"" + flags + "}";
            AppReleaseStatus release = await Check((_, _) => Respond(HttpStatusCode.OK, body));
            Assert.False(release.CheckSucceeded, $"Version {tag} with flags '{flags}' must not certify publication.");
            Assert.False(release.UpdateAvailable);
            Assert.False(release.SecureInstallerReady);
            Assert.Null(release.LatestVersion);
            Assert.Equal("invalid-release-metadata", release.DiscoveryState);
        }
    }

    [Theory]
    [InlineData("v4.10.0", "4.9.9", "4.10.0", true)]
    [InlineData("v4.10.0", "4.10.0", "4.10.0", false)]
    [InlineData("v4.10.0", "4.11.0", "4.10.0", false)]
    [InlineData("1.8.0", "1.8.0", "1.8.0", false)]
    [InlineData("V1.8.0", "1.7.9", "1.8.0", true)]
    public async Task Stable_release_catalogs_compare_numerically_without_certifying_missing_assets(
        string tag, string installed, string expected, bool newer)
    {
        int calls = 0;
        AppReleaseStatus release = await Check((request, _) =>
        {
            calls++;
            Assert.Equal("/releases/latest", request.RequestUri?.AbsolutePath);
            return Respond(HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(new
            {
                tag_name = tag, draft = false, prerelease = false, published_at = "2026-01-01T10:00:00Z",
                name = "Stable fixture", assets = Array.Empty<object>()
            }));
        }, installedVersion: installed);

        Assert.Equal(1, calls);
        Assert.True(release.CheckSucceeded);
        Assert.Equal("verified-release", release.DiscoveryState);
        Assert.Equal(expected, release.LatestVersion);
        Assert.Equal(newer, release.UpdateAvailable);
        Assert.False(release.SecureInstallerReady);
    }

    [Fact]
    public async Task Unknown_installed_version_cannot_certify_any_comparison_or_request_assets()
    {
        int calls = 0;
        AppReleaseStatus release = await Check((_, _) =>
        {
            calls++;
            return Respond(HttpStatusCode.OK, """{"tag_name":"v4.10.0","draft":false,"prerelease":false}""");
        }, installedVersion: "unconfirmed");

        Assert.Equal(0, calls);
        Assert.False(release.CheckSucceeded);
        Assert.False(release.UpdateAvailable);
        Assert.False(release.SecureInstallerReady);
        Assert.Equal("invalid-installed-version", release.DiscoveryState);
    }

    [Theory]
    [InlineData("https://github.com/Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS/releases/tag/v4.10.0", true)]
    [InlineData("https://github.com/Ruba94-cyber/PaRuX-AI-Gaming-OS/releases/tag/v4.10.0", true)]
    [InlineData("http://github.com/Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS/releases/tag/v4.10.0", false)]
    [InlineData("https://github.com/Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS/releases/tag/v4.10.0?next=1", false)]
    [InlineData("https://github.com/Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS/releases/tag/v4.10.1", false)]
    [InlineData("https://github.com:443/Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS/releases/tag/v4.10.0", false)]
    [InlineData("https://updates.invalid/Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS/releases/tag/v4.10.0", false)]
    [InlineData(null, false)]
    public async Task Informational_link_needs_the_exact_official_observed_tag(string? link, bool accepted)
    {
        AppReleaseStatus release = await Check((_, _) => Respond(HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(new
        {
            tag_name = "v4.10.0", html_url = link, draft = false, prerelease = false
        })));
        Assert.True(release.CheckSucceeded);
        Assert.True(release.UpdateAvailable);
        Assert.False(release.SecureInstallerReady);
        Assert.Equal(accepted ? link : null, release.ReleaseUrl);
    }

    [Fact]
    public async Task Verified_current_release_is_the_only_success_without_update()
    {
        AppReleaseStatus r = await Check((_, _) => Respond(HttpStatusCode.OK, """{"tag_name":"v1.8.0","name":"x","draft":false,"prerelease":false}"""));
        Assert.True(r.CheckSucceeded);
        Assert.False(r.UpdateAvailable);
        Assert.Equal("verified-release", r.DiscoveryState);
    }
}
