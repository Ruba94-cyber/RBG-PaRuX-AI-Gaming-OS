using System.Net;
using Microsoft.AspNetCore.WebUtilities;
using PaRuX.Server.Connectors;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoogleDriveDesktopLoopbackTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-drive-listener-" + Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource _role = new();
    private readonly InternetSettingsService _internet;
    private readonly GoogleDriveOwnerContext _owner;
    private const string Publisher = "synthetic-publisher.apps.googleusercontent.com";

    public GoogleDriveDesktopLoopbackTests()
    {
        _internet = new(_root);
        _internet.SetEnabled(true);
        _owner = new(Guid.NewGuid(), Guid.NewGuid(), true, _role.Token);
    }

    [Fact]
    public async Task Only_the_real_loopback_origin_accepts_the_exact_callback_then_releases_the_listener()
    {
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (run, callback, state) = await OpenAsync(caller.Token);
        Assert.Equal("http", callback.Scheme);
        Assert.Equal("127.0.0.1", callback.Host);
        Assert.True(callback.Port >= 1024);
        using var client = Client(callback);
        string query = $"?code=synthetic-code&state={state}";
        using (var request = new HttpRequestMessage(HttpMethod.Get, "/" + query))
        {
            request.Headers.Host = "not-local.invalid";
            using HttpResponseMessage wrongHost = await client.SendAsync(request, caller.Token);
            Assert.Equal(HttpStatusCode.NotFound, wrongHost.StatusCode);
        }
        using (HttpResponseMessage wrongPath = await client.GetAsync("/%2F" + query, caller.Token))
            Assert.Equal(HttpStatusCode.NotFound, wrongPath.StatusCode);
        using (HttpResponseMessage wrongState = await client.GetAsync("/?code=alternate&state=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                   caller.Token))
            Assert.Equal(HttpStatusCode.NotFound, wrongState.StatusCode);
        Assert.False(run.IsCompleted);

        using HttpResponseMessage response = await client.GetAsync("/" + query, caller.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore == true);
        string body = await response.Content.ReadAsStringAsync(caller.Token);
        Assert.DoesNotContain("synthetic-code", body, StringComparison.Ordinal);
        Assert.DoesNotContain(state, body, StringComparison.Ordinal);

        GoogleDriveDesktopLoopbackResult outcome = await run.WaitAsync(caller.Token);
        Assert.Equal(GoogleDriveDesktopCallbackStatus.CodeAccepted, outcome.Status);
        using var otherRole = new CancellationTokenSource();
        Assert.Null(outcome.TryTakeAuthorization(_owner with { ProfileId = Guid.NewGuid() }, Publisher));
        Assert.Null(outcome.TryTakeAuthorization(_owner with { OwnerSessionId = Guid.NewGuid() }, Publisher));
        Assert.Null(outcome.TryTakeAuthorization(_owner with { RoleEpoch = otherRole.Token }, Publisher));
        Assert.Null(outcome.TryTakeAuthorization(_owner, "other-fixture.apps.googleusercontent.com"));
        GoogleDriveDesktopCallbackAuthorization? authorization = outcome.TryTakeAuthorization(_owner, Publisher);
        Assert.Equal("synthetic-code", authorization?.Code);
        Assert.Equal(Publisher, authorization?.Exchange.ClientId);
        Assert.Equal(callback.OriginalString, authorization?.Exchange.RedirectUri);
        Assert.Equal(43, authorization?.Exchange.CodeVerifier.Length);
        Assert.Null(outcome.TryTakeAuthorization(_owner, Publisher));
        Assert.DoesNotContain("synthetic-code", outcome.ToString(), StringComparison.Ordinal);
        using var anotherClient = Client(callback);
        await Assert.ThrowsAsync<HttpRequestException>(() => anotherClient.GetAsync("/" + query, caller.Token));
    }

    [Fact]
    public async Task A_reviewed_denial_closes_without_exposing_exchange_inputs()
    {
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (run, callback, state) = await OpenAsync(caller.Token);
        using var client = Client(callback);
        using HttpResponseMessage response = await client.GetAsync($"/?error=access_denied&state={state}", caller.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        GoogleDriveDesktopLoopbackResult outcome = await run.WaitAsync(caller.Token);
        Assert.Equal(GoogleDriveDesktopCallbackStatus.ProviderDenied, outcome.Status);
        Assert.Null(outcome.TryTakeAuthorization(_owner, Publisher));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Revocation_closes_the_socket_without_any_code(bool ownerChange)
    {
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (run, callback, _) = await OpenAsync(caller.Token);
        if (ownerChange) _role.Cancel(); else _internet.SetEnabled(false);
        var outcome = await run.WaitAsync(caller.Token);
        Assert.Equal(GoogleDriveDesktopCallbackStatus.Cancelled, outcome.Status);
        Assert.Null(outcome.TryTakeAuthorization(_owner, Publisher));
        using var client = Client(callback);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("/", caller.Token));
    }

    [Fact]
    public async Task Unreviewed_or_wrong_profile_never_presents_an_authorization_uri()
    {
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        bool invoked = false;
        foreach (var (reviewed, profile, clientId) in new[] { (false, _owner.ProfileId, Publisher),
                     (true, Guid.NewGuid(), Publisher), (true, _owner.ProfileId, "invalid-client") })
        {
            var result = await GoogleDriveDesktopLoopback.ReadOnceAsync(_owner, profile, clientId, reviewed, _internet,
                _ => invoked = true, caller.Token);
            Assert.Equal(GoogleDriveDesktopCallbackStatus.Rejected, result.Status);
            Assert.Null(result.TryTakeAuthorization(_owner, Publisher));
        }
        Assert.False(invoked);
    }

    [Theory]
    [InlineData("role")]
    [InlineData("internet")]
    [InlineData("caller")]
    [InlineData("expiry")]
    public async Task Released_listener_does_not_expose_an_old_handoff(string boundary)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        TestClock clock = new();
        var (run, callback, state) = await OpenAsync(caller.Token, clock);
        using var client = Client(callback);
        using HttpResponseMessage reply = await client.GetAsync($"/?code=fixture-withheld&state={state}", timeout.Token);
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        GoogleDriveDesktopLoopbackResult outcome = await run.WaitAsync(timeout.Token);
        Assert.Equal(GoogleDriveDesktopCallbackStatus.CodeAccepted, outcome.Status);

        switch (boundary)
        {
            case "role": _role.Cancel(); break;
            case "internet": _internet.SetEnabled(false); _internet.SetEnabled(true); break;
            case "caller": caller.Cancel(); break;
            case "expiry": clock.Advance(GoogleDriveDesktopConsent.Lifetime); break;
        }

        Assert.Null(outcome.TryTakeAuthorization(_owner, Publisher));
        Assert.Null(outcome.TryTakeAuthorization(_owner, Publisher));
    }

    private sealed class TestClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        internal void Advance(TimeSpan value) => Interlocked.Add(ref _ticks, value.Ticks);
    }

    private async Task<(Task<GoogleDriveDesktopLoopbackResult> Run, Uri Callback, string State)> OpenAsync(
        CancellationToken ct, TimeProvider? clock = null)
    {
        var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<GoogleDriveDesktopLoopbackResult> run = GoogleDriveDesktopLoopback.ReadOnceAsync(_owner, _owner.ProfileId,
            Publisher, reviewed: true, _internet, uri => ready.TrySetResult(uri), ct, clock);
        if (await Task.WhenAny(ready.Task, run).WaitAsync(ct) == run && !ready.Task.IsCompleted)
            throw new InvalidOperationException($"Listener stopped before presenting intent: {(await run).Status}");
        Uri approval = await ready.Task;
        var query = QueryHelpers.ParseQuery(approval.Query);
        return (run, new Uri(query["redirect_uri"].ToString()), query["state"].ToString());
    }

    private static HttpClient Client(Uri callback) => new(new SocketsHttpHandler { UseProxy = false })
    {
        BaseAddress = callback,
        Timeout = TimeSpan.FromSeconds(5)
    };

    public void Dispose()
    {
        _role.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
