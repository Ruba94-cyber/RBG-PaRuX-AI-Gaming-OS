using System.Net;
using Microsoft.AspNetCore.WebUtilities;
using PaRuX.Server.Connectors;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoogleDriveDesktopCallbackTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-drive-callback-" + Guid.NewGuid().ToString("N"));
    private readonly IPEndPoint _listener = new(IPAddress.Loopback, 54232);
    private readonly CancellationTokenSource _role = new();
    private readonly InternetSettingsService _internet;
    private readonly GoogleDriveOwnerContext _owner;

    public GoogleDriveDesktopCallbackTests()
    {
        _internet = new(_root);
        _internet.SetEnabled(true);
        _owner = new(Guid.NewGuid(), Guid.NewGuid(), true, _role.Token);
    }

    [Fact]
    public void An_exact_provider_response_returns_redacted_exchange_data_once()
    {
        using var consent = Begin(out var state);
        string scope = Uri.EscapeDataString(GoogleDriveDesktopConsent.ConsentScope);
        string query = $"?code=fixture%2Bcode%2Fencoded%3D&state={state}&scope={scope}&authuser=0&prompt=consent";
        Assert.Equal(GoogleDriveDesktopCallbackStatus.CodeAccepted, Handle(consent, query, out var authorization));
        Assert.Equal("fixture+code/encoded=", authorization!.Code);
        Assert.Equal(43, authorization.Exchange.CodeVerifier.Length);
        Assert.DoesNotContain(authorization.Code, authorization.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(authorization.Exchange.CodeVerifier, authorization.ToString(), StringComparison.Ordinal);
        Assert.Equal(GoogleDriveDesktopCallbackStatus.Rejected, Handle(consent, query, out var replay));
        Assert.Null(replay);
    }

    [Theory]
    [InlineData("?code=fixture&code=repeat&state=STATE")]
    [InlineData("?code=fixture&state=STATE&State=STATE")]
    [InlineData("?code=fixture&state=STATE&%73tate=STATE")]
    [InlineData("?code=fixture&state=STATE&error=access_denied")]
    [InlineData("?code=fixture&state=STATE&scope=openid")]
    [InlineData("?code=fixture&state=STATE&scope=openid%20other")]
    [InlineData("?code=%F0%80%80%80&state=STATE")]
    [InlineData("?code=fixture%0A&state=STATE")]
    [InlineData("?code=fixture&state=STATE&")]
    public void Bad_or_ambiguous_query_does_not_consume_an_attempt(string input)
    {
        using var consent = Begin(out var state);
        Assert.Equal(GoogleDriveDesktopCallbackStatus.Rejected,
            Handle(consent, input.Replace("STATE", state, StringComparison.Ordinal), out var rejected));
        Assert.Null(rejected);
        Assert.Equal(GoogleDriveDesktopCallbackStatus.CodeAccepted, Handle(consent, $"?code=fixture&state={state}", out _));
    }

    [Fact]
    public void Matching_denial_is_terminal_without_leaving_exchange_inputs()
    {
        using var consent = Begin(out var state);
        Assert.Equal(GoogleDriveDesktopCallbackStatus.ProviderDenied,
            Handle(consent, $"?state={state}&error=access_denied&error_description=Consent+ended", out var denied));
        Assert.Null(denied);
        Assert.Equal(GoogleDriveDesktopCallbackStatus.Rejected, Handle(consent, $"?code=fixture&state={state}", out _));
    }

    [Fact]
    public void Wrong_socket_method_path_or_owner_cannot_finish_the_attempt()
    {
        using var consent = Begin(out var state);
        string query = $"?code=fixture&state={state}";
        foreach (var target in new[]
        {
            (_owner, _listener, IPAddress.IPv6Loopback, "GET", "/"),
            (_owner, new IPEndPoint(IPAddress.Loopback, 54233), IPAddress.Loopback, "GET", "/"),
            (_owner, _listener, IPAddress.Loopback, "POST", "/"),
            (_owner, _listener, IPAddress.Loopback, "GET", "/%2F"),
            (_owner with { ProfileId = Guid.NewGuid() }, _listener, IPAddress.Loopback, "GET", "/")
        })
        {
            Assert.Equal(GoogleDriveDesktopCallbackStatus.Rejected,
                GoogleDriveDesktopCallback.Handle(consent, target.Item1, target.Item2, target.Item3,
                    target.Item4, target.Item5, query, out var rejected));
            Assert.Null(rejected);
        }
        Assert.Equal(GoogleDriveDesktopCallbackStatus.Cancelled,
            GoogleDriveDesktopCallback.Handle(consent, _owner, _listener, IPAddress.Loopback, "GET", "/", query,
                out var canceled, new CancellationToken(true)));
        Assert.Null(canceled);
        Assert.Equal(GoogleDriveDesktopCallbackStatus.CodeAccepted, Handle(consent, query, out _));
    }

    private GoogleDriveDesktopConsent Begin(out string state)
    {
        var consent = GoogleDriveDesktopConsent.Begin(_owner, _owner.ProfileId,
            "synthetic-publisher.apps.googleusercontent.com", _listener, reviewed: true, _internet)!;
        state = QueryHelpers.ParseQuery(consent.ReviewAuthorizationUri(_owner)!.Query)["state"].ToString();
        return consent;
    }

    private GoogleDriveDesktopCallbackStatus Handle(GoogleDriveDesktopConsent consent, string query,
        out GoogleDriveDesktopCallbackAuthorization? result) =>
        GoogleDriveDesktopCallback.Handle(consent, _owner, _listener, IPAddress.Loopback, "GET", "/", query, out result);

    public void Dispose()
    {
        _role.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
