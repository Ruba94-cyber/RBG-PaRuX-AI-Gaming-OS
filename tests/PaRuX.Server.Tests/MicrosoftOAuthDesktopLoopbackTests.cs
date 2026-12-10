using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.WebUtilities;
using PaRuX.Server.Connectors;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MicrosoftOAuthExchangeAuthorityTests
{
    [Theory]
    [InlineData("owner")]
    [InlineData("caller")]
    [InlineData("internet-cycle")]
    [InlineData("clock-rollback")]
    [InlineData("expiry")]
    public void Authority_uses_original_properties_and_refuses_revoked_or_expired_epochs(string change)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-microsoft-authority-");
        try
        {
            var internet = new InternetSettingsService(temp.FullName);
            internet.SetEnabled(true);
            using var owner = new CancellationTokenSource();
            using var caller = new CancellationTokenSource();
            var clock = new TestClock();
            long start = clock.GetTimestamp();
            CancellationToken internetEpoch = internet.SwitchOffToken;
            var authority = new MicrosoftOAuthDesktopLoopbackResult.ExchangeAuthority(
                internet, internetEpoch, owner.Token, caller.Token, clock, start);

            Assert.Same(internet, authority.Internet);
            Assert.Same(clock, authority.Clock);
            Assert.Equal(owner.Token, authority.OwnerEpoch);
            Assert.Equal(caller.Token, authority.OriginalCaller);
            Assert.Equal(internetEpoch, authority.InternetEpoch);
            Assert.True(authority.IsCurrent);

            switch (change)
            {
                case "owner": owner.Cancel(); break;
                case "caller": caller.Cancel(); break;
                case "internet-cycle": internet.SetEnabled(false); internet.SetEnabled(true); break;
                case "clock-rollback": clock.Timestamp--; break;
                case "expiry": clock.Timestamp += MicrosoftOAuthTransactions.Lifetime.Ticks; break;
                default: throw new ArgumentOutOfRangeException(nameof(change));
            }
            Assert.False(authority.IsCurrent);
        }
        finally { temp.Delete(recursive: true); }
    }

    private sealed class TestClock : TimeProvider
    {
        internal long Timestamp = 2L * TimeSpan.TicksPerSecond;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Timestamp;
    }
}

public sealed class MicrosoftOAuthDesktopLoopbackTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-microsoft-listener-");
    private readonly CancellationTokenSource _role = new();
    private readonly InternetSettingsService _internet;
    private readonly Guid _owner = Guid.NewGuid();

    public MicrosoftOAuthDesktopLoopbackTests()
    {
        _internet = new(_root.FullName);
        _internet.SetEnabled(true);
    }

    [Fact]
    public async Task Exact_registered_ipv4_callback_accepts_one_synthetic_code_only()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (run, callback, state) = await OpenAsync(limit.Token);
        using var client = Client(callback);
        string receipt = callback.AbsolutePath + "?code=synthetic-code&state=" + state;
        using (var wrongHost = new HttpRequestMessage(HttpMethod.Get, receipt))
        {
            wrongHost.Headers.Host = "not-local.invalid";
            using HttpResponseMessage response = await client.SendAsync(wrongHost, limit.Token);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        using (HttpResponseMessage otherPath = await client.GetAsync(receipt.Replace("/callback?", "/%2Fcallback?", StringComparison.Ordinal), limit.Token))
            Assert.Equal(HttpStatusCode.NotFound, otherPath.StatusCode);
        using (HttpResponseMessage wrongState = await client.GetAsync(callback.AbsolutePath +
                   "?code=alternate&state=aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", limit.Token))
            Assert.Equal(HttpStatusCode.NotFound, wrongState.StatusCode);
        Assert.False(run.IsCompleted);

        using HttpResponseMessage accepted = await client.GetAsync(receipt, limit.Token);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.True(accepted.Headers.CacheControl?.NoStore == true);
        string content = await accepted.Content.ReadAsStringAsync(limit.Token);
        Assert.DoesNotContain("synthetic-code", content);
        Assert.DoesNotContain(state, content);

        MicrosoftOAuthDesktopLoopbackResult outcome = await run.WaitAsync(limit.Token);
        Assert.Equal(MicrosoftOAuthCallbackStatus.CodeAccepted, outcome.Status);
        using var wrongEpoch = new CancellationTokenSource();
        Assert.Null(outcome.TryTakeAuthorization(Guid.NewGuid(), _role.Token));
        Assert.Null(outcome.TryTakeAuthorization(_owner, wrongEpoch.Token));
        MicrosoftOAuthCallbackAuthorization? handoff = outcome.TryTakeAuthorization(_owner, _role.Token);
        Assert.Equal("synthetic-code", handoff?.Code);
        Assert.Equal(43, handoff?.Exchange.CodeVerifier.Length);
        Assert.Null(outcome.TryTakeAuthorization(_owner, _role.Token));
        Assert.DoesNotContain("synthetic-code", outcome.ToString());
        using var replay = Client(callback);
        await Assert.ThrowsAsync<HttpRequestException>(() => replay.GetAsync(receipt, limit.Token));
    }

    [Fact]
    public async Task An_exact_denial_shuts_down_without_exchanging_any_value()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (run, callback, state) = await OpenAsync(limit.Token);
        using var client = Client(callback);
        using HttpResponseMessage response = await client.GetAsync(callback.AbsolutePath
            + "?error=access_denied&state=" + state, limit.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        MicrosoftOAuthDesktopLoopbackResult outcome = await run.WaitAsync(limit.Token);
        Assert.Equal(MicrosoftOAuthCallbackStatus.ProviderDenied, outcome.Status);
        Assert.Null(outcome.TryTakeAuthorization(_owner, _role.Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Owner_or_Internet_revocation_closes_the_original_attempt(bool ownerChanged)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (run, callback, _) = await OpenAsync(limit.Token);
        if (ownerChanged) _role.Cancel(); else _internet.SetEnabled(false);
        var outcome = await run.WaitAsync(limit.Token);
        Assert.Equal(MicrosoftOAuthCallbackStatus.Cancelled, outcome.Status);
        Assert.Null(outcome.TryTakeAuthorization(_owner, _role.Token));
        using var client = Client(callback);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(callback.AbsolutePath, limit.Token));
    }

    [Fact]
    public async Task Wrong_owner_or_unreviewed_registration_never_yields_an_authorization_uri()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var binding = MakeBinding(((IPEndPoint)occupied.LocalEndpoint).Port);
        bool shown = false;
        foreach (var (owner, reviewed) in new[] { (Guid.NewGuid(), true), (_owner, false) })
        {
            var result = await MicrosoftOAuthDesktopLoopback.ReadOnceAsync(binding, owner, _role.Token,
                reviewed, _internet, _ => shown = true, limit.Token);
            Assert.Equal(MicrosoftOAuthCallbackStatus.Rejected, result.Status);
            Assert.Null(result.TryTakeAuthorization(_owner, _role.Token));
        }
        Assert.False(shown);
    }

    [Theory]
    [InlineData("role")]
    [InlineData("internet")]
    [InlineData("caller")]
    [InlineData("expiry")]
    public async Task Accepted_but_unclaimed_callback_is_unavailable_after_its_scope_ends(string boundary)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var flow = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        TestClock time = new();
        var (run, callback, state) = await OpenAsync(flow.Token, time);
        using var client = Client(callback);
        using HttpResponseMessage response = await client.GetAsync(
            callback.AbsolutePath + "?code=withheld-fixture&state=" + state, limit.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var outcome = await run.WaitAsync(limit.Token);
        Assert.Equal(MicrosoftOAuthCallbackStatus.CodeAccepted, outcome.Status);
        switch (boundary)
        {
            case "role": _role.Cancel(); break;
            case "internet":
                _internet.SetEnabled(false);
                _internet.SetEnabled(true); // A new network approval cannot restore this code.
                break;
            case "caller": flow.Cancel(); break;
            case "expiry": time.Advance(MicrosoftOAuthTransactions.Lifetime); break;
        }
        Assert.Null(outcome.TryTakeAuthorization(_owner, _role.Token));
        Assert.Null(outcome.TryTakeAuthorization(_owner, _role.Token));
    }

    private sealed class TestClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        internal void Advance(TimeSpan elapsed) => Interlocked.Add(ref _ticks, elapsed.Ticks);
    }

    [Fact]
    public async Task An_occupied_registered_port_does_not_fall_back_to_another_port()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Server.ExclusiveAddressUse = true;
        occupied.Start();
        bool shown = false;
        var binding = MakeBinding(((IPEndPoint)occupied.LocalEndpoint).Port);
        var result = await MicrosoftOAuthDesktopLoopback.ReadOnceAsync(binding, _owner, _role.Token,
            true, _internet, _ => shown = true, limit.Token);
        Assert.False(shown);
        Assert.Equal(MicrosoftOAuthCallbackStatus.Rejected, result.Status);
    }

    private MicrosoftOAuthTransactions.Binding MakeBinding(int port) => new(_owner, Guid.NewGuid(), Guid.NewGuid(),
        FormattableString.Invariant($"http://127.0.0.1:{port}{MicrosoftOAuthTransactions.CallbackPath}"),
        MicrosoftOAuthTransactions.MailReadBasicScope);

    private async Task<(Task<MicrosoftOAuthDesktopLoopbackResult> Run, Uri Callback, string State)> OpenAsync(
        CancellationToken ct, TimeProvider? clock = null)
    {
        int port;
        using (var reservation = new TcpListener(IPAddress.Loopback, 0))
        {
            reservation.Start();
            port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        }
        var binding = MakeBinding(port);
        var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<MicrosoftOAuthDesktopLoopbackResult> run = MicrosoftOAuthDesktopLoopback.ReadOnceAsync(
            binding, _owner, _role.Token, true, _internet, uri => ready.TrySetResult(uri), ct, clock);
        if (await Task.WhenAny(ready.Task, run).WaitAsync(ct) == run && !ready.Task.IsCompleted)
            throw new InvalidOperationException("The private synthetic listener did not start.");
        Uri intent = await ready.Task;
        var query = QueryHelpers.ParseQuery(intent.Query);
        Assert.Equal("https", intent.Scheme);
        Assert.Equal("login.microsoftonline.com", intent.Host);
        Assert.Equal("/" + binding.TenantId.ToString("D") + "/oauth2/v2.0/authorize", intent.AbsolutePath);
        Assert.Equal(binding.RedirectUri, query["redirect_uri"].ToString());
        Assert.Equal(binding.ClientId.ToString("D"), query["client_id"].ToString());
        Assert.Equal(MicrosoftOAuthTransactions.MailReadBasicScope, query["scope"].ToString());
        Assert.Equal("select_account", query["prompt"].ToString());
        Assert.False(query.ContainsKey("login_hint"));
        Assert.False(query.ContainsKey("domain_hint"));
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        Assert.False(query.ContainsKey("client_secret"));
        Assert.False(query.ContainsKey("code_verifier"));
        return (run, new Uri(binding.RedirectUri), query["state"].ToString());
    }

    private static HttpClient Client(Uri callback) => new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false
    }) { BaseAddress = callback, Timeout = TimeSpan.FromSeconds(5) };

    public void Dispose()
    {
        _role.Cancel();
        _role.Dispose();
        _root.Delete(recursive: true);
    }
}
