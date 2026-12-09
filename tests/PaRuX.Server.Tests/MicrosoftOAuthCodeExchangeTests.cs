using System.Net;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using PaRuX.Server.Connectors;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MicrosoftOAuthCodeExchangeTests : IDisposable
{
    private const string FixtureBearer = "fixture.opaque-access";
    private const string FixtureCode = "fixture+code&value";
    private static readonly string FixtureVerifier = new('Z', 43);
    private const string Success = """
        {"access_token":"fixture.opaque-access","token_type":"Bearer","scope":"Mail.ReadBasic","expires_in":3300,"ext_expires_in":3600}
        """;
    private readonly DirectoryInfo _state = Directory.CreateTempSubdirectory("parux-fixture-pkce-");
    private readonly CancellationTokenSource _role = new();
    private readonly InternetSettingsService _internet;
    private readonly MicrosoftOAuthTransactions.Binding _binding = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        "http://127.0.0.1:55112" + MicrosoftOAuthTransactions.CallbackPath, MicrosoftOAuthTransactions.MailReadBasicScope);

    public MicrosoftOAuthCodeExchangeTests()
    {
        _internet = new(_state.FullName);
        _internet.SetEnabled(true);
    }

    private MicrosoftOAuthDesktopLoopbackResult Callback(CancellationToken originalCaller = default)
    {
        var authorization = new MicrosoftOAuthCallbackAuthorization(FixtureCode, new(_binding, FixtureVerifier));
        return new(MicrosoftOAuthCallbackStatus.CodeAccepted, new(authorization, _binding.OwnerSessionId, _role.Token,
            _internet, _internet.SwitchOffToken, originalCaller, TimeProvider.System, TimeProvider.System.GetTimestamp()));
    }

    [Fact]
    public async Task Only_exact_reviewed_native_binding_can_redeem_once_and_claim_opaque_access()
    {
        var callback = Callback();
        using var wrongEpoch = new CancellationTokenSource();
        var adapter = new MicrosoftOAuthCodeExchange(() => new FixtureHandler(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://login.microsoftonline.com/" + _binding.TenantId.ToString("D") + "/oauth2/v2.0/token",
                request.RequestUri?.OriginalString);
            Assert.Equal("application/x-www-form-urlencoded", request.Content?.Headers.ContentType?.MediaType);
            Assert.Null(request.Headers.Authorization);
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal(6, form.Count);
            Assert.Equal(_binding.ClientId.ToString("D"), form["client_id"].ToString());
            Assert.Equal(FixtureCode, form["code"].ToString());
            Assert.Equal(FixtureVerifier, form["code_verifier"].ToString());
            Assert.Equal(_binding.RedirectUri, form["redirect_uri"].ToString());
            Assert.Equal(_binding.Scope, form["scope"].ToString());
            Assert.Equal("authorization_code", form["grant_type"].ToString());
            return Reply(HttpStatusCode.OK, Success);
        }));
        foreach (MicrosoftOAuthTransactions.Binding mismatch in new[]
        {
            _binding with { TenantId = Guid.NewGuid() }, _binding with { ClientId = Guid.NewGuid() },
            _binding with { OwnerSessionId = Guid.NewGuid() }, _binding with { RedirectUri = _binding.RedirectUri.Replace("55112", "55113") },
            _binding with { Scope = "Mail.ReadWrite" }
        })
            Assert.Equal(MicrosoftOAuthCodeExchange.Status.NoCurrentAuthorization,
                (await adapter.RedeemAsync(callback, mismatch, _role.Token)).Outcome);
        Assert.Equal(MicrosoftOAuthCodeExchange.Status.NoCurrentAuthorization,
            (await adapter.RedeemAsync(callback, _binding, wrongEpoch.Token)).Outcome);

        MicrosoftOAuthCodeExchange.Result result = await adapter.RedeemAsync(callback, _binding, _role.Token);
        Assert.Equal(MicrosoftOAuthCodeExchange.Status.AccessObserved, result.Outcome);
        var access = Assert.IsType<MicrosoftOAuthCodeExchange.AccessObservation>(result.Access);
        Assert.DoesNotContain(FixtureBearer, result.ToString());
        Assert.DoesNotContain(FixtureBearer, access.ToString());
        Assert.Null(access.TryTakeOpaqueAccess(_binding, wrongEpoch.Token));
        Assert.Equal(FixtureBearer, access.TryTakeOpaqueAccess(_binding, _role.Token));
        Assert.Null(access.TryTakeOpaqueAccess(_binding, _role.Token));
        Assert.Equal(MicrosoftOAuthCodeExchange.Status.NoCurrentAuthorization,
            (await adapter.RedeemAsync(callback, _binding, _role.Token)).Outcome);
    }

    [Theory]
    [InlineData("redirect")]
    [InlineData("error")]
    [InlineData("duplicates")]
    [InlineData("broader")]
    [InlineData("lifetime")]
    [InlineData("refresh")]
    [InlineData("unsupported-content")]
    [InlineData("oversize")]
    public async Task Refusals_are_generic_and_no_response_yields_a_grant(string problem)
    {
        string payload = problem switch
        {
            "duplicates" => Success.Replace("\"token_type\"", "\"access_token\":\"duplicate-fixture\",\"token_type\""),
            "broader" => Success.Replace("Mail.ReadBasic", "Mail.ReadBasic Mail.Send"),
            "lifetime" => Success.Replace("3300", "0"),
            "refresh" => Success.Replace("\"token_type\"", "\"refresh_token\":\"refresh-fixture\",\"token_type\""),
            "oversize" => new string('x', MicrosoftOAuthCodeExchange.MaximumResponseBytes + 1),
            _ => Success
        };
        var adapter = new MicrosoftOAuthCodeExchange(() => new FixtureHandler((_, _) =>
            Task.FromResult(Reply(problem == "redirect" ? HttpStatusCode.Redirect
                : problem == "error" ? HttpStatusCode.BadRequest : HttpStatusCode.OK, payload,
                problem == "unsupported-content" ? "text/plain" : "application/json"))));
        var result = await adapter.RedeemAsync(Callback(), _binding, _role.Token);
        Assert.Equal(problem is "redirect" or "error" ? MicrosoftOAuthCodeExchange.Status.Refused
            : MicrosoftOAuthCodeExchange.Status.InvalidResponse, result.Outcome);
        Assert.Null(result.Access);
        Assert.DoesNotContain("fixture", result.ToString());
    }

    [Theory]
    [InlineData("role")]
    [InlineData("internet")]
    [InlineData("caller")]
    public async Task Revocation_suppresses_even_a_late_non_cooperative_response(string boundary)
    {
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var caller = new CancellationTokenSource();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deferred = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new MicrosoftOAuthCodeExchange(() => new FixtureHandler((_, _) =>
        {
            arrived.SetResult();
            return deferred.Task;
        }));
        Task<MicrosoftOAuthCodeExchange.Result> pending = adapter.RedeemAsync(Callback(), _binding, _role.Token, caller.Token);
        await arrived.Task.WaitAsync(wait.Token);
        try
        {
            switch (boundary)
            {
                case "role": _role.Cancel(); break;
                case "caller": caller.Cancel(); break;
                case "internet": _internet.SetEnabled(false); _internet.SetEnabled(true); break;
            }
            var result = await pending.WaitAsync(wait.Token);
            Assert.Equal(MicrosoftOAuthCodeExchange.Status.Cancelled, result.Outcome);
            Assert.Null(result.Access);
        }
        finally { deferred.TrySetResult(Reply(HttpStatusCode.OK, Success)); }
    }

    [Fact]
    public async Task Old_Internet_epoch_does_not_dispatch_and_later_revocation_withholds_unclaimed_access()
    {
        var stale = Callback();
        _internet.SetEnabled(false);
        _internet.SetEnabled(true);
        var neverDispatch = new MicrosoftOAuthCodeExchange(() => throw new InvalidOperationException("Unexpected fixture transport."));
        Assert.Equal(MicrosoftOAuthCodeExchange.Status.NoCurrentAuthorization,
            (await neverDispatch.RedeemAsync(stale, _binding, _role.Token)).Outcome);

        var adapter = new MicrosoftOAuthCodeExchange(() => new FixtureHandler((_, _) => Task.FromResult(Reply(HttpStatusCode.OK, Success))));
        var result = await adapter.RedeemAsync(Callback(), _binding, _role.Token);
        Assert.Equal(MicrosoftOAuthCodeExchange.Status.AccessObserved, result.Outcome);
        _internet.SetEnabled(false);
        _internet.SetEnabled(true);
        Assert.Null(result.Access?.TryTakeOpaqueAccess(_binding, _role.Token));
    }

    private static HttpResponseMessage Reply(HttpStatusCode status, string body, string type = "application/json") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, type) };

    private sealed class FixtureHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => handler(request, ct);
    }

    public void Dispose()
    {
        _role.Dispose();
        _state.Delete(recursive: true);
    }
}
