using System.Net;
using PaRuX.Server.Connectors;
using Xunit;
using Binding = PaRuX.Server.Connectors.MicrosoftOAuthTransactions.Binding;

namespace PaRuX.Server.Tests;

public sealed class MicrosoftOAuthCallbackTests
{
    private static readonly IPEndPoint Listener = new(IPAddress.Loopback, 18233);
    private static readonly string Path = MicrosoftOAuthTransactions.CallbackPath;
    private static readonly string Registered = $"http://127.0.0.1:18233{Path}";

    [Fact]
    public void Only_the_exact_local_query_grants_one_redacted_exchange()
    {
        using var store = new MicrosoftOAuthTransactions();
        Binding binding = OwnerBinding();
        string state = Begin(store, binding);
        string query = $"?code=fixture%2Bcode%2Fvalue%3D&state={state}&session_state={Guid.NewGuid():D}";
        Assert.Equal(MicrosoftOAuthCallbackStatus.CodeAccepted, Handle(store, binding, query, out var authorization));
        Assert.NotNull(authorization);
        Assert.Equal("fixture+code/value=", authorization.Code);
        Assert.Equal(binding, authorization.Exchange.Binding);
        Assert.Equal(43, authorization.Exchange.CodeVerifier.Length);
        Assert.DoesNotContain(authorization.Code, authorization.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(authorization.Exchange.CodeVerifier, authorization.ToString(), StringComparison.Ordinal);
        Assert.Equal(MicrosoftOAuthCallbackStatus.Rejected, Handle(store, binding, query, out authorization));
        Assert.Null(authorization);
    }

    [Fact]
    public void Matching_provider_denial_with_description_consumes_state_without_auth()
    {
        using var store = new MicrosoftOAuthTransactions();
        Binding binding = OwnerBinding();
        string state = Begin(store, binding);
        Assert.Equal(MicrosoftOAuthCallbackStatus.ProviderDenied,
            Handle(store, binding, $"?state={state}&error=access_denied&error_description=Consent+canceled", out var authorization));
        Assert.Null(authorization);
        Assert.Equal(MicrosoftOAuthCallbackStatus.Rejected,
            Handle(store, binding, $"?state={state}&code=unused", out authorization));
        Assert.Null(authorization);
    }

    [Theory]
    [InlineData("?code=sample")]
    [InlineData("?state=STATE")]
    [InlineData("?code=sample&state=STATE&state=STATE")]
    [InlineData("?code=sample&state=STATE&%73tate=STATE")]
    [InlineData("?code=sample&code=sample&state=STATE")]
    [InlineData("?code=sample&state=STATE&error=access_denied")]
    [InlineData("?code=sample&state=STATE&error_description=unsupported")]
    [InlineData("?code=sample&state=STATE&access_token=not-supported")]
    [InlineData("?code=sample&state=STATE&session_state=not-a-guid")]
    [InlineData("?code=sample&state=STATE#fragment")]
    [InlineData("?code=sample&state=STATE&")]
    [InlineData("?code=%&state=STATE")]
    [InlineData("?code=%FF&state=STATE")]
    [InlineData("?code=%00&state=STATE")]
    [InlineData("?code=raw+space&state=STATE")]
    [InlineData("?error=arbitrary&state=STATE")]
    [InlineData("?error=access_denied&state=STATE&error_description=control%0A")]
    public void Malformed_query_fails_without_consuming_the_valid_state(string format)
    {
        using var store = new MicrosoftOAuthTransactions();
        Binding binding = OwnerBinding();
        string state = Begin(store, binding);
        Assert.Equal(MicrosoftOAuthCallbackStatus.Rejected,
            Handle(store, binding, format.Replace("STATE", state, StringComparison.Ordinal), out var authorization));
        Assert.Null(authorization);
        Assert.Equal(MicrosoftOAuthCallbackStatus.CodeAccepted,
            Handle(store, binding, $"?code=sample&state={state}", out _));
    }

    [Fact]
    public void Wrong_binding_redirect_socket_method_or_path_does_not_consume_state()
    {
        using var store = new MicrosoftOAuthTransactions();
        Binding binding = OwnerBinding();
        string state = Begin(store, binding);
        string query = $"?code=fixture&state={state}";
        Assert.Equal(MicrosoftOAuthCallbackStatus.Rejected,
            Handle(store, binding with { OwnerSessionId = Guid.NewGuid() }, query, out _));
        Assert.Equal(MicrosoftOAuthCallbackStatus.Rejected,
            Handle(store, binding with { TenantId = Guid.NewGuid() }, query, out _));
        Assert.Equal(MicrosoftOAuthCallbackStatus.Rejected,
            Handle(store, binding with { ClientId = Guid.NewGuid() }, query, out _));
        Assert.Equal(MicrosoftOAuthCallbackStatus.Rejected, Handle(store, binding, query, out _, method: "POST"));
        Assert.Equal(MicrosoftOAuthCallbackStatus.Rejected, Handle(store, binding, query, out _, rawPath: Path + "/"));
        Assert.Equal(MicrosoftOAuthCallbackStatus.Rejected,
            Handle(store, binding, query, out _, registered: $"http://localhost:18233{Path}"));
        Assert.Equal(MicrosoftOAuthCallbackStatus.Rejected,
            Handle(store, binding, query, out _, local: new IPEndPoint(IPAddress.Any, Listener.Port)));
        Assert.Equal(MicrosoftOAuthCallbackStatus.Rejected,
            Handle(store, binding, query, out _, local: new IPEndPoint(IPAddress.Loopback, Listener.Port + 1)));
        Assert.Equal(MicrosoftOAuthCallbackStatus.Rejected,
            Handle(store, binding, query, out _, remote: IPAddress.Parse("192.0.2.1")));
        Assert.Equal(MicrosoftOAuthCallbackStatus.Rejected,
            Handle(store, binding, query + new string('a', 13 * 1024), out _));
        Assert.Equal(MicrosoftOAuthCallbackStatus.CodeAccepted, Handle(store, binding, query, out _));
    }

    [Fact]
    public void Cancellation_returns_no_auth_and_owner_cancellation_invalidates_the_attempt()
    {
        using var store = new MicrosoftOAuthTransactions();
        Binding binding = OwnerBinding();
        Assert.True(store.TryBegin(binding, out var request));
        string query = $"?code=fixture&state={request!.State}";
        Assert.Equal(MicrosoftOAuthCallbackStatus.Cancelled,
            Handle(store, binding, query, out var authorization, ct: new CancellationToken(canceled: true)));
        Assert.Null(authorization);
        Assert.True(store.TryCancel(binding.OwnerSessionId, request.TransactionId));
        Assert.Equal(MicrosoftOAuthCallbackStatus.Rejected, Handle(store, binding, query, out authorization));
        Assert.Null(authorization);
    }

    private static Binding OwnerBinding() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Registered,
        MicrosoftOAuthTransactions.MailReadBasicScope);

    private static string Begin(MicrosoftOAuthTransactions store, Binding binding)
    {
        Assert.True(store.TryBegin(binding, out var request));
        return request!.State;
    }

    private static MicrosoftOAuthCallbackStatus Handle(MicrosoftOAuthTransactions store, Binding binding, string query,
        out MicrosoftOAuthCallbackAuthorization? authorization, string method = "GET", string? rawPath = null,
        string? registered = null, IPEndPoint? local = null, IPAddress? remote = null, CancellationToken ct = default) =>
        MicrosoftOAuthCallback.Handle(store, binding, registered ?? Registered, local ?? Listener,
            remote ?? IPAddress.Loopback, method, rawPath ?? Path, query, out authorization, ct);
}
