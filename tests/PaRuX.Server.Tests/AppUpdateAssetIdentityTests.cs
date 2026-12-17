using System.Text.Json;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AppUpdateAssetIdentityTests
{
    private const string Version = "5.0.1";
    private const string Stem = "PaRuX-" + Version + "-win-x64";
    private const string Repository = "Ruba94-cyber/RBG-PaRuX-AI-Gaming-OS";
    private const string LegacyRepository = SignedAppUpdateVerifier.Repository;
    private const string Browser = "https://github.com/" + Repository + "/releases/download/v" + Version + "/";
    private const string AssetApi = "https://api.github.com/repos/" + Repository + "/releases/assets/";
    private const string LegacyBrowser = "https://github.com/" + LegacyRepository + "/releases/download/v" + Version + "/";
    private const string LegacyAssetApi = "https://api.github.com/repos/" + LegacyRepository + "/releases/assets/";

    [Fact]
    public void One_exact_pair_is_admitted_independently_of_order_and_unrelated_assets()
    {
        AppUpdateClient.ReleaseAsset msi = Msi(), envelope = Envelope();
        var pair = AppUpdateClient.SelectInstallerAssets(Version, [envelope, new() { Name = "release-notes.txt" }, msi]);
        Assert.NotNull(pair);
        Assert.Same(msi, pair.Value.Msi);
        Assert.Same(envelope, pair.Value.Envelope);
    }

    [Theory]
    [InlineData("duplicate-msi")]
    [InlineData("duplicate-envelope")]
    [InlineData("case-variant")]
    [InlineData("same-asset-id")]
    [InlineData("same-asset-id-across-aliases")]
    [InlineData("wrong-browser-location")]
    [InlineData("wrong-api-repository")]
    [InlineData("size-unavailable")]
    [InlineData("envelope-oversize")]
    [InlineData("envelope-absent")]
    [InlineData("noncanonical-version")]
    public void Ambiguous_or_incomplete_published_candidates_are_not_admitted(string scenario)
    {
        AppUpdateClient.ReleaseAsset msi = Msi(), envelope = Envelope();
        string version = Version;
        AppUpdateClient.ReleaseAsset[] rows = [msi, envelope];
        switch (scenario)
        {
            case "duplicate-msi": rows = [msi, envelope, Msi()]; break;
            case "duplicate-envelope": rows = [msi, envelope, Envelope()]; break;
            case "case-variant": rows = [msi, envelope, new() { Name = msi.Name.ToLowerInvariant() }]; break;
            case "same-asset-id": envelope.ApiUrl = msi.ApiUrl; envelope.ReleaseFields = Uploaded(1); break;
            case "same-asset-id-across-aliases": envelope.ApiUrl = LegacyAssetApi + "1"; envelope.ReleaseFields = Uploaded(1); break;
            case "wrong-browser-location": envelope.BrowserDownloadUrl = Browser + "wrong.update.json"; break;
            case "wrong-api-repository": envelope.ApiUrl = "https://api.github.com/repos/example/example/releases/assets/2"; break;
            case "size-unavailable": msi.Size = 0; break;
            case "envelope-oversize": envelope.Size = SignedAppUpdateVerifier.MaximumEnvelopeBytes + 1; break;
            case "envelope-absent": rows = [msi]; break;
            case "noncanonical-version": version = "05.0.1"; break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario));
        }
        Assert.Null(AppUpdateClient.SelectInstallerAssets(version, rows));
    }

    [Theory]
    [InlineData(true, """{"id":2,"state":"uploaded"}""")]
    [InlineData(false, """{"id":1,"state":"uploaded"}""")]
    [InlineData(true, """{"id":1,"state":"starter"}""")]
    [InlineData(false, """{"id":2,"state":"starter"}""")]
    [InlineData(false, """{"id":2,"state":"Uploaded"}""")]
    [InlineData(false, """{"id":2,"state":true}""")]
    [InlineData(false, """{"id":2,"state":null}""")]
    [InlineData(false, """{"id":2}""")]
    [InlineData(false, """{"state":"uploaded"}""")]
    [InlineData(false, """{"id":"2","state":"uploaded"}""")]
    [InlineData(false, """{"id":2.0,"state":"uploaded"}""")]
    [InlineData(false, """{"id":null,"state":"uploaded"}""")]
    [InlineData(false, """{"ID":2,"state":"uploaded"}""")]
    [InlineData(false, """{"id":2,"State":"uploaded"}""")]
    [InlineData(false, """{"id":2,"state":"uploaded","State":"starter"}""")]
    public void Both_published_rows_need_their_exact_declared_id_and_uploaded_state(bool changeMsi, string fields)
    {
        AppUpdateClient.ReleaseAsset msi = Msi(), envelope = Envelope();
        (changeMsi ? msi : envelope).ReleaseFields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(fields);
        Assert.Null(AppUpdateClient.SelectInstallerAssets(Version, [msi, envelope]));
    }

    [Theory]
    [InlineData("https://example.invalid/repos/example/example/releases/assets/1")]
    [InlineData("http://api.github.com/repos/" + Repository + "/releases/assets/1")]
    [InlineData("https://api.github.com/repos/example/example/releases/assets/1")]
    [InlineData(AssetApi + "1?preview=1")]
    [InlineData(AssetApi + "01")]
    [InlineData(AssetApi + "1/")]
    public void Authenticated_download_refuses_a_noncanonical_target_before_creating_a_request(string apiUrl)
    {
        // Request construction only: no transport, real credentials or redirects.
        Assert.Throws<InvalidDataException>(() =>
            AppUpdateClient.CreateAssetDownloadRequest(Msi().BrowserDownloadUrl, apiUrl, "fixture"));
    }

    [Fact]
    public void Private_request_is_pinned_and_public_request_has_no_authorization()
    {
        AppUpdateClient.ReleaseAsset asset = Msi();
        using HttpRequestMessage privateRequest =
            AppUpdateClient.CreateAssetDownloadRequest(asset.BrowserDownloadUrl, asset.ApiUrl, "fixture");
        using HttpRequestMessage publicRequest =
            AppUpdateClient.CreateAssetDownloadRequest(asset.BrowserDownloadUrl, asset.ApiUrl, null);
        Assert.Equal(asset.ApiUrl, privateRequest.RequestUri!.OriginalString);
        Assert.Equal("Bearer", privateRequest.Headers.Authorization?.Scheme);
        Assert.Equal(asset.BrowserDownloadUrl, publicRequest.RequestUri!.OriginalString);
        Assert.Null(publicRequest.Headers.Authorization);
    }

    [Theory]
    [InlineData("""{"id":2,"state":"starter"}""")]
    [InlineData("""{"id":9,"state":"uploaded"}""")]
    [InlineData("""{"id":2,"state":true}""")]
    [InlineData("""{"id":2,"State":"uploaded"}""")]
    public async Task Unavailable_envelope_keeps_the_stable_publication_informational(string fields)
    {
        using var handler = new DiscoveryFixture(fields);
        using var http = new HttpClient(handler);
        AppReleaseStatus status = await AppUpdateClient.Current.CheckLatestAsync(http,
            "https://example.invalid/release-fixture", null, "4.10.0", CancellationToken.None);
        Assert.True(status.CheckSucceeded);
        Assert.True(status.UpdateAvailable);
        Assert.False(status.SecureInstallerReady);
        Assert.Null(status.SignedManifest);
        Assert.Contains("unambiguous", status.SecureInstallerMessage, StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("""{"id":9,"id":2,"state":"uploaded"}""")]
    [InlineData("""{"id":2,"state":"starter","st\u0061te":"uploaded"}""")]
    public async Task Repeated_identity_within_an_asset_keeps_existing_invalid_metadata_policy(string fields)
    {
        using var handler = new DiscoveryFixture(fields);
        using var http = new HttpClient(handler);
        AppReleaseStatus status = await AppUpdateClient.Current.CheckLatestAsync(http,
            "https://example.invalid/release-fixture", null, "4.10.0", CancellationToken.None);
        Assert.False(status.CheckSucceeded);
        Assert.False(status.SecureInstallerReady);
        Assert.Equal("invalid-release-metadata", status.DiscoveryState);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Discovery_keeps_an_ambiguous_release_informational_only()
    {
        using var handler = new DiscoveryFixture();
        using var http = new HttpClient(handler);
        AppReleaseStatus status = await AppUpdateClient.Current.CheckLatestAsync(http,
            "https://example.invalid/release-fixture", null, "4.10.0", CancellationToken.None);
        Assert.True(status.CheckSucceeded);
        Assert.True(status.UpdateAvailable);
        Assert.False(status.SecureInstallerReady);
        Assert.Null(status.SignedManifest);
        Assert.Contains("unambiguous", status.SecureInstallerMessage, StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(true, "\"30000\"")]
    [InlineData(false, "\"900\"")]
    [InlineData(false, "900.0")]
    [InlineData(false, "9e2")]
    [InlineData(false, "null")]
    [InlineData(false, "true")]
    [InlineData(false, "9223372036854775808")]
    public async Task Only_a_JSON_integer_can_supply_the_published_asset_size(bool msi, string wireSize)
    {
        using var handler = new DiscoveryFixture("""{"id":2,"state":"uploaded"}""",
            msi ? "30000" : "900", wireSize);
        using var http = new HttpClient(handler);
        AppReleaseStatus status = await AppUpdateClient.Current.CheckLatestAsync(http,
            "https://example.invalid/release-fixture", null, "4.10.0", CancellationToken.None);
        Assert.True(status.CheckSucceeded);
        Assert.True(status.UpdateAvailable);
        Assert.False(status.SecureInstallerReady);
        Assert.Null(status.SignedManifest);
        Assert.Contains("unambiguous", status.SecureInstallerMessage, StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
    }

    private sealed class DiscoveryFixture(string? envelopeFields = null, string? originalSize = null,
        string? wireSize = null) : HttpMessageHandler
    {
        internal int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            string body = System.Text.Json.JsonSerializer.Serialize(new
            {
                tag_name = "v" + Version,
                draft = false, prerelease = false,
                assets = envelopeFields is null ? new[] { Msi(), Envelope(), Msi() } : new[] { Msi(), Envelope() }
            });
            if (envelopeFields is not null)
            {
                const string declarations = ",\"id\":2,\"state\":\"uploaded\"";
                body = body.Replace(declarations, "," + envelopeFields[1..^1], StringComparison.Ordinal);
            }
            if (originalSize is not null)
                body = body.Replace("\"size\":" + originalSize, "\"size\":" + wireSize, StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Stated_historical_signed_identity_binds_to_exact_current_or_historical_release_metadata(bool legacy)
    {
        AppUpdateClient.ReleaseAsset msi = Msi(), envelope = Envelope();
        if (legacy)
        {
            msi.ApiUrl = LegacyAssetApi + "1";
            msi.BrowserDownloadUrl = LegacyBrowser + msi.Name;
            envelope.ApiUrl = LegacyAssetApi + "2";
            envelope.BrowserDownloadUrl = LegacyBrowser + envelope.Name;
        }
        Assert.NotNull(AppUpdateClient.SelectInstallerAssets(Version, [msi, envelope]));
        SignedAppUpdateManifest manifest = Manifest(msi.Size);
        Assert.Null(SignedAppUpdateVerifier.ValidateManifest(manifest));
        Assert.True(AppUpdateClient.MatchesSignedInstallerAsset(Version, manifest, msi));

        using HttpRequestMessage request =
            AppUpdateClient.CreateAssetDownloadRequest(msi.BrowserDownloadUrl, msi.ApiUrl, "fixture");
        Assert.Equal(AssetApi + "1", request.RequestUri!.OriginalString);
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
    }

    [Theory]
    [InlineData("manifest-version")]
    [InlineData("signed-current-namespace")]
    [InlineData("advertised-basename")]
    [InlineData("advertised-version")]
    [InlineData("advertised-size")]
    public void Alias_matching_does_not_weaken_the_signed_install_identity(string mismatch)
    {
        AppUpdateClient.ReleaseAsset msi = Msi();
        SignedAppUpdateManifest manifest = Manifest(msi.Size);
        switch (mismatch)
        {
            case "manifest-version": manifest.Version = "5.0.2"; break;
            case "signed-current-namespace": manifest.PackageUrl = Browser + msi.Name; break;
            case "advertised-basename": msi.BrowserDownloadUrl = Browser + "other.msi"; break;
            case "advertised-version": msi.BrowserDownloadUrl = msi.BrowserDownloadUrl.Replace("/v5.0.1/", "/v5.0.2/"); break;
            case "advertised-size": msi.Size++; break;
            default: throw new ArgumentOutOfRangeException(nameof(mismatch));
        }
        Assert.False(AppUpdateClient.MatchesSignedInstallerAsset(Version, manifest, msi));
        if (mismatch == "signed-current-namespace") Assert.NotNull(SignedAppUpdateVerifier.ValidateManifest(manifest));
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData("match", true, true)]
    [InlineData("different", true, false)]
    [InlineData("upper", false, false)]
    [InlineData("empty", false, false)]
    [InlineData("wrong-algorithm", false, false)]
    [InlineData("suffix", false, false)]
    public void Supplied_msi_digest_must_agree_with_the_signed_identity(
        string? published, bool selectsCandidate, bool matchesSignedPackage)
    {
        AppUpdateClient.ReleaseAsset msi = Msi();
        SignedAppUpdateManifest manifest = Manifest(msi.Size);
        msi.Digest = published switch
        {
            null => null,
            "match" => "sha256:" + manifest.PackageSha256,
            "different" => "sha256:" + new string('0', 64),
            "upper" => "sha256:" + new string('B', 64),
            "empty" => "",
            "wrong-algorithm" => "sha512:" + manifest.PackageSha256,
            _ => "sha256:" + manifest.PackageSha256 + " "
        };

        Assert.Equal(selectsCandidate, AppUpdateClient.SelectInstallerAssets(Version, [msi, Envelope()]).HasValue);
        Assert.Equal(matchesSignedPackage, AppUpdateClient.MatchesSignedInstallerAsset(Version, manifest, msi));
    }

    [Fact]
    public void Malformed_published_envelope_digest_is_not_an_installer_candidate()
    {
        AppUpdateClient.ReleaseAsset envelope = Envelope();
        envelope.Digest = "sha256:bad";
        Assert.Null(AppUpdateClient.SelectInstallerAssets(Version, [Msi(), envelope]));
    }

    private static SignedAppUpdateManifest Manifest(long size) => new()
    {
        Version = Version, SourceCommit = new string('a', 40), PackageSha256 = new string('b', 64),
        PackageUrl = LegacyBrowser + Stem + ".msi", PackageSizeBytes = size,
        IssuedUtc = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    };

    private static Dictionary<string, JsonElement> Uploaded(int id) => new()
    {
        ["id"] = JsonSerializer.SerializeToElement(id),
        ["state"] = JsonSerializer.SerializeToElement("uploaded")
    };

    private static AppUpdateClient.ReleaseAsset Msi() => new()
    {
        Name = Stem + ".msi", BrowserDownloadUrl = Browser + Stem + ".msi", ApiUrl = AssetApi + "1", Size = 30_000, ReleaseFields = Uploaded(1)
    };

    private static AppUpdateClient.ReleaseAsset Envelope() => new()
    {
        Name = Stem + ".update.json", BrowserDownloadUrl = Browser + Stem + ".update.json", ApiUrl = AssetApi + "2", Size = 900, ReleaseFields = Uploaded(2)
    };
}
