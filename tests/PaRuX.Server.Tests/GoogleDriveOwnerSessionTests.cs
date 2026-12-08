using System.Net;
using System.Text;
using PaRuX.Server.Connectors;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoogleDriveOwnerSessionTests : IDisposable
{
    private const string App = "synthetic-public.apps.googleusercontent.com";
    private const string Folder = "folder_fixture";
    private const string Bearer = "synthetic-test-bearer";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "drive-owner-fixture-" + Guid.NewGuid().ToString("N"));
    private readonly InternetSettingsService _internet;
    private readonly CancellationTokenSource _role = new();
    private readonly GoogleDriveOwnerContext _owner;
    private readonly GoogleDriveFolderApproval _reviewed;

    public GoogleDriveOwnerSessionTests()
    {
        _internet = new(_root);
        _internet.SetEnabled(true);
        _owner = new(Guid.NewGuid(), Guid.NewGuid(), true, _role.Token);
        _reviewed = new(_owner.OwnerSessionId, "account_fixture", App, Folder);
    }

    [Fact]
    public async Task Denied_by_default_and_bound_to_one_exact_owner_profile_publisher_and_folder()
    {
        int granted = 0, sent = 0;
        using var session = Create((a, _) =>
        {
            granted++;
            Assert.Equal(_reviewed, a);
            return ValueTask.FromResult<GoogleDriveFolderGrant?>(Grant(a));
        }, (r, _) =>
        {
            sent++;
            Assert.Equal(HttpMethod.Get, r.Method);
            Assert.Equal(GoogleDriveFolderReader.FolderEndpoint(Folder), r.RequestUri);
            return Task.FromResult(FolderResponse());
        });
        Assert.Equal(GoogleDriveFolderReadStatus.GrantRequired, (await session.ReadAsync(_owner)).Status);
        Assert.False(session.TryConnect(_owner, _reviewed, false));
        Assert.False(session.TryConnect(_owner with { IsOwner = false }, _reviewed, true));
        Assert.False(session.TryConnect(_owner with { ProfileId = Guid.NewGuid() }, _reviewed, true));
        Assert.False(session.TryConnect(_owner, _reviewed with { OAuthClientId = "other.apps.googleusercontent.com" }, true));
        Assert.False(session.TryConnect(_owner, _reviewed with { OwnerSessionId = Guid.NewGuid() }, true));
        Assert.True(session.TryConnect(_owner, _reviewed, true));
        Assert.False(session.TryConnect(_owner, _reviewed with { FolderId = "other-folder" }, true));
        Assert.Equal(0, granted);
        Assert.Equal(GoogleDriveFolderReadStatus.GrantRequired,
            (await session.ReadAsync(_owner with { OwnerSessionId = Guid.NewGuid() })).Status);
        Assert.Equal(GoogleDriveFolderReadStatus.Success, (await session.ReadAsync(_owner)).Status);
        Assert.Equal(1, granted);
        Assert.Equal(1, sent);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("publisher")]
    [InlineData("folder")]
    public async Task Mismatched_provider_attestation_never_reaches_transport(string mismatch)
    {
        using var session = Create((a, _) => ValueTask.FromResult<GoogleDriveFolderGrant?>(Grant(mismatch switch
        {
            "account" => a with { AccountSubject = "other_account" },
            "publisher" => a with { OAuthClientId = "other.apps.googleusercontent.com" },
            _ => a with { FolderId = "different_folder" }
        })), (_, _) => throw new InvalidOperationException("Transport must stay idle."));
        Assert.True(session.TryConnect(_owner, _reviewed, true));
        Assert.Equal(GoogleDriveFolderReadStatus.GrantRequired, (await session.ReadAsync(_owner)).Status);
    }

    [Theory]
    [InlineData("offline")]
    [InlineData("role")]
    [InlineData("disconnect")]
    public async Task Late_inflight_result_is_discarded_after_authority_ends(string outcome)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = Create((a, _) => ValueTask.FromResult<GoogleDriveFolderGrant?>(Grant(a)), (_, _) =>
        {
            started.SetResult();
            return late.Task;
        });
        Assert.True(session.TryConnect(_owner, _reviewed, true));
        var pending = session.ReadAsync(_owner);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (outcome == "offline") _internet.SetEnabled(false);
        else if (outcome == "role") _role.Cancel();
        else Assert.True(session.Disconnect(_owner));
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(outcome == "offline" ? GoogleDriveFolderReadStatus.Offline : GoogleDriveFolderReadStatus.GrantRequired, result.Status);
        Assert.Null(result.Folder);
        _internet.SetEnabled(true);
        Assert.False(session.TryConnect(_owner, _reviewed, true)); // Old dispatch still draining.
        late.SetResult(FolderResponse());
        Assert.NotEqual(GoogleDriveFolderReadStatus.Success, (await session.ReadAsync(_owner)).Status);
    }

    [Fact]
    public async Task Deadline_bounds_noncooperative_acquisition_and_prevents_repeated_work()
    {
        int acquisitions = 0;
        var late = new TaskCompletionSource<GoogleDriveFolderGrant?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = Create((_, _) =>
        {
            acquisitions++;
            return new(late.Task);
        }, (_, _) => throw new InvalidOperationException("Transport must stay idle."), TimeSpan.FromMilliseconds(100));
        Assert.True(session.TryConnect(_owner, _reviewed, true));
        Assert.Equal(GoogleDriveFolderReadStatus.TimedOut, (await session.ReadAsync(_owner)).Status);
        Assert.Equal(GoogleDriveFolderReadStatus.Unavailable, (await session.ReadAsync(_owner)).Status);
        Assert.Equal(1, acquisitions);
        late.SetResult(Grant(_reviewed));
    }

    private GoogleDriveOwnerSession Create(
        Func<GoogleDriveFolderApproval, CancellationToken, ValueTask<GoogleDriveFolderGrant?>> acquire,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, TimeSpan? budget = null) =>
        new(_owner.ProfileId, App, _internet, new Source(acquire), new Transport(send), budget);

    private static GoogleDriveFolderGrant Grant(GoogleDriveFolderApproval a) =>
        new(a, true, true, GoogleDriveFolderGrant.CanonicalIssuer, GoogleDriveFolderGrant.RequiredScope,
            DateTimeOffset.UtcNow.AddMinutes(2), Bearer);

    private static HttpResponseMessage FolderResponse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            """{"id":"folder_fixture","name":"Synthetic folder","mimeType":"application/vnd.google-apps.folder","trashed":false}""",
            Encoding.UTF8, "application/json")
    };

    private sealed class Source(
        Func<GoogleDriveFolderApproval, CancellationToken, ValueTask<GoogleDriveFolderGrant?>> action)
        : IGoogleDriveFolderGrantSource
    {
        public ValueTask<GoogleDriveFolderGrant?> AcquireAsync(GoogleDriveFolderApproval approval,
            CancellationToken cancellationToken) => action(approval, cancellationToken);
    }

    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> action)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) => action(request, cancellationToken);
    }

    public void Dispose()
    {
        _role.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
