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
        Assert.Equal(GoogleDriveFolderReadStatus.GrantRequired, (await session.ReadAsync(_owner, null)).Status);
        Assert.Null(session.TryConnect(_owner, _reviewed, false));
        Assert.Null(session.TryConnect(_owner with { IsOwner = false }, _reviewed, true));
        Assert.Null(session.TryConnect(_owner with { ProfileId = Guid.NewGuid() }, _reviewed, true));
        Assert.Null(session.TryConnect(_owner, _reviewed with { OAuthClientId = "other.apps.googleusercontent.com" }, true));
        Assert.Null(session.TryConnect(_owner, _reviewed with { OwnerSessionId = Guid.NewGuid() }, true));
        var receipt = Assert.IsType<GoogleDriveOwnerSession.BindingReceipt>(session.TryConnect(_owner, _reviewed, true));
        Assert.Null(session.TryConnect(_owner, _reviewed with { FolderId = "other-folder" }, true));
        Assert.Equal(0, granted);
        Assert.Equal(GoogleDriveFolderReadStatus.GrantRequired,
            (await session.ReadAsync(_owner with { OwnerSessionId = Guid.NewGuid() }, receipt)).Status);
        Assert.Equal(GoogleDriveFolderReadStatus.Success, (await session.ReadAsync(_owner, receipt)).Status);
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
        var receipt = Assert.IsType<GoogleDriveOwnerSession.BindingReceipt>(session.TryConnect(_owner, _reviewed, true));
        Assert.Equal(GoogleDriveFolderReadStatus.GrantRequired, (await session.ReadAsync(_owner, receipt)).Status);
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
        var receipt = Assert.IsType<GoogleDriveOwnerSession.BindingReceipt>(session.TryConnect(_owner, _reviewed, true));
        var pending = session.ReadAsync(_owner, receipt);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (outcome == "offline") _internet.SetEnabled(false);
        else if (outcome == "role") _role.Cancel();
        else Assert.True(session.Disconnect(_owner, receipt));
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(outcome == "offline" ? GoogleDriveFolderReadStatus.Offline : GoogleDriveFolderReadStatus.GrantRequired, result.Status);
        Assert.Null(result.Folder);
        _internet.SetEnabled(true);
        Assert.Null(session.TryConnect(_owner, _reviewed, true)); // Old dispatch still draining.
        late.SetResult(FolderResponse());
        Assert.NotEqual(GoogleDriveFolderReadStatus.Success, (await session.ReadAsync(_owner, receipt)).Status);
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
        var receipt = Assert.IsType<GoogleDriveOwnerSession.BindingReceipt>(session.TryConnect(_owner, _reviewed, true));
        Assert.Equal(GoogleDriveFolderReadStatus.TimedOut, (await session.ReadAsync(_owner, receipt)).Status);
        Assert.Equal(GoogleDriveFolderReadStatus.Unavailable, (await session.ReadAsync(_owner, receipt)).Status);
        Assert.Equal(1, acquisitions);
        late.SetResult(Grant(_reviewed));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Reconnection_does_not_inherit_stale_read_or_disconnect_authority(bool sameBinding, bool disconnect)
    {
        int granted = 0, sent = 0;
        string replacementFolder = sameBinding ? Folder : "replacement_folder";
        var replacement = _reviewed with { AccountSubject = sameBinding ? _reviewed.AccountSubject : "replacement_account",
            FolderId = replacementFolder };
        using var session = Create((approved, _) =>
        {
            granted++;
            return ValueTask.FromResult<GoogleDriveFolderGrant?>(Grant(approved));
        }, (_, _) =>
        {
            sent++;
            return Task.FromResult(FolderResponse(replacementFolder));
        });
        var first = Assert.IsType<GoogleDriveOwnerSession.BindingReceipt>(session.TryConnect(_owner, _reviewed, true));
        Assert.True(session.Disconnect(_owner, first));
        var current = Assert.IsType<GoogleDriveOwnerSession.BindingReceipt>(session.TryConnect(_owner, replacement, true));
        Assert.NotSame(first, current);

        if (disconnect)
            Assert.False(session.Disconnect(_owner, first));
        else
            Assert.Equal(GoogleDriveFolderReadStatus.GrantRequired, (await session.ReadAsync(_owner, first)).Status);
        Assert.Equal(0, granted);
        Assert.Equal(0, sent);
        Assert.Equal(GoogleDriveFolderReadStatus.Success, (await session.ReadAsync(_owner, current)).Status);
        Assert.Equal(1, granted);
        Assert.Equal(1, sent);
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("session")]
    [InlineData("role")]
    [InlineData("epoch")]
    public async Task A_receipt_does_not_replace_owner_profile_and_role_authority(string mismatch)
    {
        using var anotherEpoch = new CancellationTokenSource();
        using var session = Create((_, _) => throw new InvalidOperationException("No grant expected."),
            (_, _) => throw new InvalidOperationException("No transport expected."));
        var receipt = Assert.IsType<GoogleDriveOwnerSession.BindingReceipt>(session.TryConnect(_owner, _reviewed, true));
        var wrong = mismatch switch
        {
            "profile" => _owner with { ProfileId = Guid.NewGuid() },
            "session" => _owner with { OwnerSessionId = Guid.NewGuid() },
            "role" => _owner with { IsOwner = false },
            _ => _owner with { RoleEpoch = anotherEpoch.Token }
        };
        Assert.Equal(GoogleDriveFolderReadStatus.GrantRequired, (await session.ReadAsync(wrong, receipt)).Status);
        Assert.False(session.Disconnect(wrong, receipt));
        Assert.True(session.Disconnect(_owner, receipt));
    }

    [Fact]
    public async Task A_current_owner_cannot_read_or_disconnect_without_a_binding_receipt()
    {
        using var session = Create((_, _) => throw new InvalidOperationException("No grant expected."),
            (_, _) => throw new InvalidOperationException("No transport expected."));
        var receipt = Assert.IsType<GoogleDriveOwnerSession.BindingReceipt>(session.TryConnect(_owner, _reviewed, true));
        Assert.False(session.Disconnect(_owner, null));
        Assert.Equal(GoogleDriveFolderReadStatus.GrantRequired, (await session.ReadAsync(_owner, null)).Status);
        Assert.True(session.Disconnect(_owner, receipt));
    }

    [Fact]
    public async Task Exact_local_disconnect_works_offline_without_visiting_the_provider()
    {
        using var session = Create((_, _) => throw new InvalidOperationException("No grant expected."),
            (_, _) => throw new InvalidOperationException("No transport expected."));
        var receipt = Assert.IsType<GoogleDriveOwnerSession.BindingReceipt>(session.TryConnect(_owner, _reviewed, true));
        _internet.SetEnabled(false);
        Assert.False(session.Disconnect(_owner with { ProfileId = Guid.NewGuid() }, receipt));
        Assert.True(session.Disconnect(_owner, receipt));
        Assert.False(session.Disconnect(_owner, receipt));
        Assert.Equal(GoogleDriveFolderReadStatus.GrantRequired, (await session.ReadAsync(_owner, receipt)).Status);
    }

    private GoogleDriveOwnerSession Create(
        Func<GoogleDriveFolderApproval, CancellationToken, ValueTask<GoogleDriveFolderGrant?>> acquire,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, TimeSpan? budget = null) =>
        new(_owner.ProfileId, App, _internet, new Source(acquire), new Transport(send), budget);

    private static GoogleDriveFolderGrant Grant(GoogleDriveFolderApproval a) =>
        new(a, true, true, GoogleDriveFolderGrant.CanonicalIssuer, GoogleDriveFolderGrant.RequiredScope,
            DateTimeOffset.UtcNow.AddMinutes(2), Bearer);

    private static HttpResponseMessage FolderResponse(string id = Folder) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            $$"""{"id":"{{id}}","name":"Synthetic folder","mimeType":"application/vnd.google-apps.folder","trashed":false}""",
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
