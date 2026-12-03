using System.Net;
using System.Text;
using PaRuX.Server.Connectors;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoogleDriveFolderReaderTests : IDisposable
{
    private const string DemoBearer = "synthetic-fixture-credential";
    private const string DemoFolder = "folder-fixture_21";
    private const string FolderMime = "application/vnd.google-apps.folder";
    private static readonly Uri Expected = new(
        "https://www.googleapis.com/drive/v3/files/folder-fixture_21?fields=id%2Cname%2CmimeType%2Ctrashed");
    private readonly GoogleDriveFolderApproval _approved = new(Guid.NewGuid(), "synthetic-sub", "fixture.apps.googleusercontent.com", DemoFolder);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-drive-fixture-" + Guid.NewGuid().ToString("N"));
    private readonly InternetSettingsService _internet;

    public GoogleDriveFolderReaderTests()
    {
        _internet = new InternetSettingsService(_root);
        _internet.SetEnabled(true);
    }

    [Fact]
    public async Task Only_the_exact_approved_folder_and_fields_are_requested_and_returned()
    {
        int calls = 0;
        var transport = new FixtureTransport((request, _) =>
        {
            calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(Expected.AbsoluteUri, request.RequestUri?.AbsoluteUri);
            Assert.Null(request.Content);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(DemoBearer, request.Headers.Authorization?.Parameter);
            return Task.FromResult(JsonFolder(DemoFolder, "Cartella di prova", FolderMime, false));
        });
        using var reader = Reader(Grant(), transport);
        GoogleDriveFolderReadResult result = await reader.ReadAsync(_approved, CancellationToken.None);

        Assert.Equal(1, calls);
        Assert.Equal(GoogleDriveFolderReadStatus.Success, result.Status);
        Assert.Equal(new GoogleDriveFolderMetadata(DemoFolder, "Cartella di prova"), result.Folder);
        Assert.DoesNotContain("Cartella di prova", result.ToString());
        Assert.DoesNotContain(DemoBearer, Grant().ToString());
    }

    [Theory]
    [InlineData("root")]
    [InlineData("appDataFolder")]
    [InlineData("folder with spaces")]
    [InlineData("Cartella città")]
    public async Task Nonopaque_or_alias_folder_ids_are_refused_without_acquiring_a_grant(string folder)
    {
        int grantCalls = 0;
        using var reader = new GoogleDriveFolderReader(new FixtureGrants((_, _) =>
        {
            grantCalls++;
            return ValueTask.FromResult<GoogleDriveFolderGrant?>(Grant());
        }), _internet, UnusedTransport());
        Assert.Equal(GoogleDriveFolderReadStatus.GrantRequired,
            (await reader.ReadAsync(_approved with { FolderId = folder }, CancellationToken.None)).Status);
        Assert.Equal(0, grantCalls);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("approval")]
    [InlineData("account")]
    [InlineData("client")]
    [InlineData("folder")]
    [InlineData("scope")]
    [InlineData("issuer")]
    [InlineData("application")]
    [InlineData("expiry")]
    public async Task Nonmatching_unapproved_or_expired_attestation_is_never_sent(string mismatch)
    {
        var grantApproval = mismatch switch
        {
            "owner" => _approved with { OwnerSessionId = Guid.NewGuid() },
            "account" => _approved with { AccountSubject = "other-sub" },
            "client" => _approved with { OAuthClientId = "fixture-two.apps.googleusercontent.com" },
            "folder" => _approved with { FolderId = "different-fixture-folder" },
            _ => _approved
        };
        var grant = new GoogleDriveFolderGrant(grantApproval, ownerApproved: mismatch != "approval",
            delegated: mismatch != "application",
            mismatch == "issuer" ? "https://example.test" : GoogleDriveFolderGrant.CanonicalIssuer,
            mismatch == "scope" ? "https://www.googleapis.com/auth/drive.file" : GoogleDriveFolderGrant.RequiredScope,
            mismatch == "expiry" ? DateTimeOffset.UtcNow.AddSeconds(-1) : DateTimeOffset.UtcNow.AddHours(1), DemoBearer);
        using var reader = Reader(grant, UnusedTransport());
        Assert.Equal(GoogleDriveFolderReadStatus.GrantRequired, (await reader.ReadAsync(_approved, CancellationToken.None)).Status);
    }

    [Fact]
    public void A_grant_does_not_apply_to_an_unapproved_request_shape()
    {
        GoogleDriveFolderGrant grant = Grant();
        using var wrongMethod = new HttpRequestMessage(HttpMethod.Post, Expected);
        using var wrongResource = new HttpRequestMessage(HttpMethod.Get,
            new Uri("https://www.googleapis.com/drive/v3/files/different-fixture-folder"));
        Assert.False(grant.TryAuthorize(wrongMethod, _approved, DateTimeOffset.UtcNow));
        Assert.False(grant.TryAuthorize(wrongResource, _approved, DateTimeOffset.UtcNow));
        Assert.Null(wrongMethod.Headers.Authorization);
        Assert.Null(wrongResource.Headers.Authorization);
    }

    [Theory]
    [InlineData("another_id", "Name", FolderMime, false, "InvalidResponse")]
    [InlineData(DemoFolder, "Name", "application/vnd.google-apps.document", false, "NotAvailable")]
    [InlineData(DemoFolder, "Name", FolderMime, true, "NotAvailable")]
    [InlineData(DemoFolder, DemoBearer, FolderMime, false, "InvalidResponse")]
    public async Task Only_a_live_matching_folder_is_returned(string id, string name, string mime, bool trashed, string status)
    {
        using var reader = Reader(Grant(), new FixtureTransport((_, _) => Task.FromResult(JsonFolder(id, name, mime, trashed))));
        GoogleDriveFolderReadResult result = await reader.ReadAsync(_approved, CancellationToken.None);
        Assert.Equal(status, result.Status.ToString());
        Assert.Null(result.Folder);
    }

    [Fact]
    public async Task Duplicate_required_fields_and_oversized_response_are_rejected()
    {
        using var duplicate = Reader(Grant(), new FixtureTransport((_, _) => Task.FromResult(JsonResponse(
            """{"id":"folder-fixture_21","name":"name","name":"label","mimeType":"application/vnd.google-apps.folder","trashed":false}"""))));
        Assert.Equal(GoogleDriveFolderReadStatus.InvalidResponse, (await duplicate.ReadAsync(_approved, CancellationToken.None)).Status);

        using var large = Reader(Grant(), new FixtureTransport((_, _) => Task.FromResult(
            JsonResponse(new string('a', GoogleDriveFolderReader.MaximumResponseBytes + 1)))));
        Assert.Equal(GoogleDriveFolderReadStatus.InvalidResponse, (await large.ReadAsync(_approved, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Body_limit_is_enforced_even_when_the_provider_does_not_send_a_length()
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new NonSeekableBytes(new byte[GoogleDriveFolderReader.MaximumResponseBytes + 1]))
        };
        response.Content.Headers.ContentType = new("application/json");
        Assert.Null(response.Content.Headers.ContentLength);
        using var reader = Reader(Grant(), new FixtureTransport((_, _) => Task.FromResult(response)));
        Assert.Equal(GoogleDriveFolderReadStatus.InvalidResponse, (await reader.ReadAsync(_approved, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Redirect_is_refused_without_following_and_production_transport_disables_redirects()
    {
        using var production = GoogleDriveFolderReader.CreateGlobalTransport();
        Assert.False(production.AllowAutoRedirect);
        Assert.False(production.UseCookies);
        int calls = 0;
        using var reader = Reader(Grant(), new FixtureTransport((_, _) =>
        {
            calls++;
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://example.test/fixture");
            return Task.FromResult(response);
        }));
        Assert.Equal(GoogleDriveFolderReadStatus.InvalidResponse, (await reader.ReadAsync(_approved, CancellationToken.None)).Status);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Switching_offline_before_grant_completion_prevents_dispatch()
    {
        var source = new FixtureGrants((_, _) =>
        {
            _internet.SetEnabled(false);
            return ValueTask.FromResult<GoogleDriveFolderGrant?>(Grant());
        });
        using var reader = new GoogleDriveFolderReader(source, _internet, UnusedTransport());
        Assert.Equal(GoogleDriveFolderReadStatus.Offline, (await reader.ReadAsync(_approved, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task Revocation_during_noncooperative_transport_suppresses_the_late_response()
    {
        using var revoked = new CancellationTokenSource();
        var received = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reader = Reader(Grant(revoked.Token), new FixtureTransport((_, token) =>
        {
            received.SetResult(token);
            return held.Task;
        }));
        Task<GoogleDriveFolderReadResult> pending = reader.ReadAsync(_approved, CancellationToken.None);
        CancellationToken requestToken = await received.Task.WaitAsync(TimeSpan.FromSeconds(2));
        revoked.Cancel();
        GoogleDriveFolderReadResult result = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(requestToken.IsCancellationRequested);
        Assert.Equal(GoogleDriveFolderReadStatus.GrantRequired, result.Status);
        Assert.Null(result.Folder);
        held.SetResult(JsonFolder(DemoFolder, "Late response", FolderMime, false));
    }

    private GoogleDriveFolderGrant Grant(CancellationToken revoked = default) => new(_approved, ownerApproved: true, delegated: true,
        GoogleDriveFolderGrant.CanonicalIssuer, GoogleDriveFolderGrant.RequiredScope, DateTimeOffset.UtcNow.AddHours(1),
        DemoBearer, revoked);

    private GoogleDriveFolderReader Reader(GoogleDriveFolderGrant grant, FixtureTransport transport) =>
        new(new FixtureGrants((_, _) => ValueTask.FromResult<GoogleDriveFolderGrant?>(grant)), _internet, transport);

    private static FixtureTransport UnusedTransport() => new((_, _) => throw new InvalidOperationException("Fixture must not dispatch."));

    private static HttpResponseMessage JsonFolder(string id, string name, string mimeType, bool trashed) =>
        JsonResponse(System.Text.Json.JsonSerializer.Serialize(new { id, name, mimeType, trashed, ignored = "not returned" }));

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class NonSeekableBytes(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    private sealed class FixtureGrants(Func<GoogleDriveFolderApproval, CancellationToken, ValueTask<GoogleDriveFolderGrant?>> fixture)
        : IGoogleDriveFolderGrantSource
    {
        public ValueTask<GoogleDriveFolderGrant?> AcquireAsync(GoogleDriveFolderApproval approval, CancellationToken cancellationToken) =>
            fixture(approval, cancellationToken);
    }

    private sealed class FixtureTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fixture) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fixture(request, cancellationToken);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
