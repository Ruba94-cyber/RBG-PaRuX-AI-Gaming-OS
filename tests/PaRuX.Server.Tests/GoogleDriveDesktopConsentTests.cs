using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using PaRuX.Server.Connectors;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoogleDriveDesktopConsentTests : IDisposable
{
    private const string Publisher = "synthetic-publisher.apps.googleusercontent.com";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-drive-consent-" + Guid.NewGuid().ToString("N"));
    private readonly InternetSettingsService _internet;
    private readonly CancellationTokenSource _role = new();
    private readonly GoogleDriveOwnerContext _owner;
    private readonly IPEndPoint _loopback = new(IPAddress.Loopback, 54231);

    public GoogleDriveDesktopConsentTests()
    {
        _internet = new(_root);
        _owner = new(Guid.NewGuid(), Guid.NewGuid(), true, _role.Token);
    }

    [Fact]
    public void Consent_does_not_exist_until_desktop_owner_approves_while_internet_is_on()
    {
        Assert.Null(Begin());
        _internet.SetEnabled(true);
        Assert.Null(Begin(reviewed: false));
        Assert.Null(GoogleDriveDesktopConsent.Begin(_owner with { IsOwner = false }, _owner.ProfileId,
            Publisher, _loopback, true, _internet));
        Assert.Null(GoogleDriveDesktopConsent.Begin(_owner, Guid.NewGuid(),
            Publisher, _loopback, true, _internet));
        Assert.Null(GoogleDriveDesktopConsent.Begin(_owner, _owner.ProfileId,
            "synthetic-publisher.example.com", _loopback, true, _internet));
        Assert.Null(GoogleDriveDesktopConsent.Begin(_owner, _owner.ProfileId,
            Publisher, new IPEndPoint(IPAddress.IPv6Loopback, 54231), true, _internet));
        using var approved = Begin();
        Assert.NotNull(approved);
    }

    [Fact]
    public void Only_the_exact_owner_and_listener_can_consume_pkce_once()
    {
        _internet.SetEnabled(true);
        using var consent = Begin()!;
        var uri = consent.ReviewAuthorizationUri(_owner)!;
        var query = QueryHelpers.ParseQuery(uri.Query);
        Assert.Equal("https://accounts.google.com/o/oauth2/v2/auth", uri.GetLeftPart(UriPartial.Path));
        Assert.Equal($"http://127.0.0.1:{_loopback.Port}", query["redirect_uri"].ToString());
        Assert.Equal(Publisher, query["client_id"].ToString());
        Assert.Equal("openid https://www.googleapis.com/auth/drive.metadata.readonly", query["scope"].ToString());
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        Assert.Equal("online", query["access_type"].ToString());
        Assert.Equal("false", query["include_granted_scopes"].ToString());
        Assert.DoesNotContain("code_verifier", query.Keys);
        string state = query["state"].ToString();
        Assert.Equal(43, state.Length);
        Assert.DoesNotContain(state, consent.ToString());
        string nonce = query["nonce"].ToString();
        Assert.Equal(43, nonce.Length);
        Assert.All(nonce, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
        Assert.NotEqual(state, nonce);
        Assert.NotEqual(query["code_challenge"].ToString(), nonce);
        Assert.DoesNotContain(nonce, consent.ToString());

        var differentOwner = _owner with { OwnerSessionId = Guid.NewGuid() };
        Assert.Null(consent.ReviewAuthorizationUri(differentOwner));
        Assert.Null(consent.Consume(differentOwner, _loopback, state));
        Assert.Null(consent.Consume(_owner, new IPEndPoint(IPAddress.Loopback, _loopback.Port + 1), state));
        Assert.Null(consent.Consume(_owner, _loopback, state + "-extra"));
        Assert.Null(consent.Consume(_owner, _loopback, state, new CancellationToken(true)));

        var exchange = consent.Consume(_owner, _loopback, state);
        Assert.NotNull(exchange);
        Assert.Equal(Publisher, exchange.ClientId);
        Assert.Equal(query["redirect_uri"].ToString(), exchange.RedirectUri);
        Assert.Equal(query["code_challenge"].ToString(),
            Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(exchange.CodeVerifier))));
        Assert.DoesNotContain(exchange.CodeVerifier, exchange.ToString());
        Assert.DoesNotContain(nonce, exchange.ToString());
        Assert.NotEqual(exchange.CodeVerifier, nonce);
        Assert.Null(exchange.TryTakeExpectedOidcNonceDigest(differentOwner, Publisher));
        Assert.Null(exchange.TryTakeExpectedOidcNonceDigest(_owner, "other-fixture.apps.googleusercontent.com"));
        byte[] digest = Assert.IsType<byte[]>(exchange.TryTakeExpectedOidcNonceDigest(_owner, Publisher));
        Assert.Equal(SHA256.HashData(Encoding.ASCII.GetBytes(nonce)), digest);
        Assert.Null(exchange.TryTakeExpectedOidcNonceDigest(_owner, Publisher));
        Assert.Null(consent.Consume(_owner, _loopback, state));
        Assert.Null(consent.ReviewAuthorizationUri(_owner));
    }

    [Fact]
    public async Task Concurrent_callbacks_cannot_both_receive_exchange_inputs()
    {
        _internet.SetEnabled(true);
        using var consent = Begin()!;
        string state = QueryHelpers.ParseQuery(consent.ReviewAuthorizationUri(_owner)!.Query)["state"].ToString();
        var inputs = await Task.WhenAll(
            Task.Run(() => consent.Consume(_owner, _loopback, state)),
            Task.Run(() => consent.Consume(_owner, _loopback, state)));
        Assert.Single(inputs, input => input != null);
    }

    [Theory]
    [InlineData("role")]
    [InlineData("internet")]
    [InlineData("expiry")]
    [InlineData("rollback")]
    public void Stale_consent_does_not_revive(string reason)
    {
        _internet.SetEnabled(true);
        var clock = new TestClock();
        using var consent = Begin(clock: clock)!;
        string state = QueryHelpers.ParseQuery(consent.ReviewAuthorizationUri(_owner)!.Query)["state"].ToString();
        if (reason == "role") _role.Cancel();
        else if (reason == "internet")
        {
            _internet.SetEnabled(false);
            _internet.SetEnabled(true);
        }
        else clock.Age = reason == "rollback" ? TimeSpan.FromTicks(-1) : TimeSpan.FromMinutes(5);
        Assert.Null(consent.Consume(_owner, _loopback, state));
        Assert.Null(consent.ReviewAuthorizationUri(_owner));
    }

    [Fact]
    public async Task Callback_handoff_preserves_the_exact_nonce_digest_and_never_accepts_returned_nonce()
    {
        _internet.SetEnabled(true);
        var clock = new TestClock();
        using var first = Begin(clock: clock)!;
        using var second = Begin(clock: clock)!;
        var query = QueryHelpers.ParseQuery(first.ReviewAuthorizationUri(_owner)!.Query);
        string nonce = query["nonce"].ToString();
        string state = query["state"].ToString();
        string otherNonce = QueryHelpers.ParseQuery(second.ReviewAuthorizationUri(_owner)!.Query)["nonce"].ToString();
        Assert.NotEqual(nonce, otherNonce);
        var status = GoogleDriveDesktopCallback.Handle(first, _owner, _loopback, IPAddress.Loopback,
            "GET", "/", "?code=fixture-code&state=" + state + "&nonce=" + otherNonce, out var spoofed);
        Assert.Equal(GoogleDriveDesktopCallbackStatus.Rejected, status);
        Assert.Null(spoofed);

        status = GoogleDriveDesktopCallback.Handle(first, _owner, _loopback, IPAddress.Loopback,
            "GET", "/", "?code=fixture-code&state=" + state, out var authorization);
        Assert.Equal(GoogleDriveDesktopCallbackStatus.CodeAccepted, status);
        Assert.NotNull(authorization);
        var result = new GoogleDriveDesktopLoopbackResult(status, new GoogleDriveDesktopLoopbackResult.Handoff(
            authorization, _owner, Publisher, _internet, _internet.SwitchOffToken, default, clock, clock.GetTimestamp()));
        Assert.DoesNotContain(nonce, result.ToString()!);
        Assert.Null(result.TryTakeAuthorization(_owner with { ProfileId = Guid.NewGuid() }, Publisher));
        var accepted = Assert.IsType<GoogleDriveDesktopCallbackAuthorization>(result.TryTakeAuthorization(_owner, Publisher));
        Assert.Null(result.TryTakeAuthorization(_owner, Publisher));
        Assert.DoesNotContain(nonce, accepted.ToString());
        byte[]?[] takes = await Task.WhenAll(
            Task.Run(() => accepted.Exchange.TryTakeExpectedOidcNonceDigest(_owner, Publisher)),
            Task.Run(() => accepted.Exchange.TryTakeExpectedOidcNonceDigest(_owner, Publisher)));
        byte[] digest = Assert.IsType<byte[]>(Assert.Single(takes, value => value is not null));
        Assert.Equal(SHA256.HashData(Encoding.ASCII.GetBytes(nonce)), digest);
        Assert.False(SHA256.HashData(Encoding.ASCII.GetBytes(otherNonce)).AsSpan().SequenceEqual(digest));
    }

    [Theory]
    [InlineData("role")]
    [InlineData("internet")]
    [InlineData("caller")]
    [InlineData("callback")]
    [InlineData("expiry")]
    [InlineData("clock-rollback")]
    public void Consumed_consent_nonce_digest_does_not_outlive_its_exact_scope(string reason)
    {
        _internet.SetEnabled(true);
        using var caller = new CancellationTokenSource();
        using var callback = new CancellationTokenSource();
        var clock = new TestClock();
        using var consent = GoogleDriveDesktopConsent.Begin(_owner, _owner.ProfileId, Publisher, _loopback, true,
            _internet, clock, caller.Token, started: 0)!;
        string state = QueryHelpers.ParseQuery(consent.ReviewAuthorizationUri(_owner)!.Query)["state"].ToString();
        var exchange = Assert.IsType<GoogleDriveDesktopConsent.ExchangeInputs>(
            consent.Consume(_owner, _loopback, state, callback.Token));

        switch (reason)
        {
            case "role": _role.Cancel(); break;
            case "internet": _internet.SetEnabled(false); _internet.SetEnabled(true); break;
            case "caller": caller.Cancel(); break;
            case "callback": callback.Cancel(); break;
            case "expiry": clock.Age = GoogleDriveDesktopConsent.Lifetime; break;
            case "clock-rollback": clock.Age = TimeSpan.FromTicks(-1); break;
        }
        Assert.Null(exchange.TryTakeExpectedOidcNonceDigest(_owner, Publisher));
        clock.Age = TimeSpan.Zero;
        Assert.Null(exchange.TryTakeExpectedOidcNonceDigest(_owner, Publisher)); // A stale read destroys the binding.
    }

    [Fact]
    public void Nonce_binding_uses_the_original_attempt_start_not_the_listener_ready_time()
    {
        _internet.SetEnabled(true);
        var clock = new TestClock { Age = GoogleDriveDesktopConsent.Lifetime - TimeSpan.FromSeconds(1) };
        using var consent = GoogleDriveDesktopConsent.Begin(_owner, _owner.ProfileId, Publisher, _loopback, true,
            _internet, clock, started: 0)!;
        string state = QueryHelpers.ParseQuery(consent.ReviewAuthorizationUri(_owner)!.Query)["state"].ToString();
        var exchange = Assert.IsType<GoogleDriveDesktopConsent.ExchangeInputs>(consent.Consume(_owner, _loopback, state));
        clock.Age += TimeSpan.FromSeconds(1);
        Assert.Null(exchange.TryTakeExpectedOidcNonceDigest(_owner, Publisher));
    }

    private GoogleDriveDesktopConsent? Begin(bool reviewed = true, TimeProvider? clock = null) =>
        GoogleDriveDesktopConsent.Begin(_owner, _owner.ProfileId, Publisher, _loopback, reviewed, _internet, clock);

    private sealed class TestClock : TimeProvider
    {
        internal TimeSpan Age { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Age.Ticks;
    }

    public void Dispose()
    {
        _role.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
