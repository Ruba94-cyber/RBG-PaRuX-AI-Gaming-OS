using System.Net;
using ModelContextProtocol.Authentication;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Exercises the exact pinned SDK callback type using only synthetic values and an optional local listener.</summary>
public sealed class McpOAuthCallbackStateTests
{
    [Theory]
    [InlineData("https://auth.example/authorize?response_type=code&state=abc123&x=1", "abc123")]
    [InlineData("https://auth.example/authorize?state=a%20b%2Bc", "a b+c")]
    [InlineData("https://auth.example/authorize?response_type=code", null)]
    [InlineData("https://auth.example/authorize?mystate=fixture", null)]
    [InlineData("https://auth.example/authorize?state=", null)]
    [InlineData("https://auth.example/authorize?state=one&state=two", null)]
    [InlineData("https://auth.example/authorize?state=one&State=two", null)]
    public void Expected_state_is_a_single_nonempty_authorization_value(string url, string? expected) =>
        Assert.Equal(expected, McpOAuthCoordinator.ExpectedState(new Uri(url)));

    [Theory]
    [InlineData("?code=fixture-code")]
    [InlineData("?state=&code=fixture-code")]
    [InlineData("?state=second-state&code=fixture-code")]
    [InlineData("?state=fixture-state&state=fixture-state&code=fixture-code")]
    [InlineData("?state=fixture-state&state&code=fixture-code")]
    [InlineData("?State=fixture-state&code=fixture-code")]
    [InlineData("?state=fixture-state")]
    [InlineData("?state=fixture-state&code=")]
    [InlineData("?state=fixture-state&code=one&code=two")]
    [InlineData("?state=fixture-state&code=fixture-code&error=access_denied")]
    [InlineData("?state=fixture-state&code=fixture-code&iss=")]
    [InlineData("?state=fixture-state&code=fixture-code&iss=https%3A%2F%2Fauth.example&iss=https%3A%2F%2Fauth.example")]
    [InlineData("?state=fixture-state&error=access_denied&error=access_denied")]
    public void Incomplete_or_ambiguous_response_is_rejected_by_the_pure_parser(string query)
    {
        Assert.False(McpOAuthCoordinator.TryReadAuthorizationResponse(query, "fixture-state", out var result));
        Assert.Null(result);
    }

    [Fact]
    public void The_actual_callback_state_and_issuer_are_passed_through_without_normalization()
    {
        Assert.True(McpOAuthCoordinator.TryReadAuthorizationResponse(
            "?state=fixture+state%2B&code=fixture%2Bcode&iss=https%3A%2F%2Fauth.example%2Ftenant%2F",
            "fixture state+", out var result));
        Assert.NotNull(result);
        Assert.Equal("fixture state+", result.State);
        Assert.Equal("fixture+code", result.Code);
        Assert.Equal("https://auth.example/tenant/", result.Iss);
    }

    [Fact]
    public void A_provider_without_issuer_metadata_can_return_an_issuerless_response_to_the_sdk()
    {
        Assert.True(McpOAuthCoordinator.TryReadAuthorizationResponse(
            "?state=fixture-state&code=fixture-code", "fixture-state", out var result));
        Assert.NotNull(result);
        Assert.Null(result.Iss); // the SDK decides from provider metadata whether this is permitted
    }

    [Fact]
    public async Task Sdk_callback_returns_typed_loopback_values_without_claiming_authentication()
    {
        var coordinator = new McpOAuthCoordinator();
        Uri redirect = McpOAuthCoordinator.AllocateLoopbackRedirect();
        var options = new ClientOAuthOptions
        {
            RedirectUri = redirect,
            AuthorizationCallbackHandler = coordinator.CreateCallbackHandler("fixture")
        };
        Uri auth = new("https://auth.example/authorize?state=fixture-state");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<AuthorizationResult?> pending = options.AuthorizationCallbackHandler(
            new AuthorizationCallbackContext { AuthorizationUri = auth, RedirectUri = redirect }, timeout.Token);

        Assert.Equal(auth.AbsoluteUri, coordinator.PendingAuthorizationUrl("fixture"));
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using HttpResponseMessage response = await http.GetAsync(
            new Uri(redirect, "?code=fixture-code&state=fixture-state&iss=https%3A%2F%2Fauth.example"), timeout.Token);
        string body = await response.Content.ReadAsStringAsync(timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Contains("will verify", body);
        Assert.DoesNotContain("fixture-code", body);
        Assert.DoesNotContain("fixture-state", body);

        AuthorizationResult? result = await pending.WaitAsync(timeout.Token);
        Assert.NotNull(result);
        Assert.Equal("fixture-code", result.Code);
        Assert.Equal("fixture-state", result.State);
        Assert.Equal("https://auth.example", result.Iss);
        Assert.Null(coordinator.PendingAuthorizationUrl("fixture"));
    }

    [Fact]
    public async Task A_provider_refusal_returns_no_code_or_callback_details()
    {
        Uri redirect = McpOAuthCoordinator.AllocateLoopbackRedirect();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<AuthorizationResult?> pending = McpOAuthCoordinator.WaitForAuthorizationAsync(redirect, "fixture-state", timeout.Token);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using HttpResponseMessage response = await http.GetAsync(
            new Uri(redirect, "?error=access_denied&error_description=fixture-note&state=fixture-state"), timeout.Token);
        string body = await response.Content.ReadAsStringAsync(timeout.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Authorization was not completed", body);
        Assert.DoesNotContain("access_denied", body);
        Assert.DoesNotContain("fixture-note", body);
        Assert.Null(await pending.WaitAsync(timeout.Token));
    }

    [Fact]
    public async Task Without_callback_the_local_wait_times_out_without_a_result()
    {
        Uri redirect = McpOAuthCoordinator.AllocateLoopbackRedirect();
        Assert.Null(await McpOAuthCoordinator.WaitForAuthorizationAsync(
            redirect, "fixture-state", CancellationToken.None, TimeSpan.FromMilliseconds(120)).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task The_handler_does_not_publish_or_wait_without_a_valid_expected_state()
    {
        var coordinator = new McpOAuthCoordinator();
        Uri redirect = McpOAuthCoordinator.AllocateLoopbackRedirect();
        var handler = coordinator.CreateCallbackHandler("fixture");
        Assert.Null(await handler(new AuthorizationCallbackContext
        {
            AuthorizationUri = new Uri("https://auth.example/authorize?response_type=code"),
            RedirectUri = redirect
        }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Null(coordinator.PendingAuthorizationUrl("fixture"));
    }
}
