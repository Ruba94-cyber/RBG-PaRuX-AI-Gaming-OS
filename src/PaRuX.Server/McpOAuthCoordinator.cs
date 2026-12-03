using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;
using ModelContextProtocol.Authentication;

namespace PaRuX.Server;

/// <summary>
/// Runs the browser half of the MCP OAuth 2.1 authorization-code flow for PaRuX Core.
///
/// The SDK asks a client to hand the user an authorization URL and give back the authorization
/// response so the SDK can validate the returned state and issuer before exchanging the code. The usual implementation of that is "launch a browser" -
/// which is wrong for PaRuX Core, because Core is a background process and, once it runs headless
/// on a Linux box, there may be no browser and no one sitting at the machine at all.
///
/// So the URL is <em>published</em> instead: it appears on the server's status, where the desktop
/// app can open it and a headless user can copy it. The redirect is caught by a one-shot loopback
/// listener on an ephemeral port, which is what the MCP spec expects from a public client and is
/// the only part of this that has to run on the same machine as Core.
///
/// A pending authorization is bounded. If nobody approves it, it expires rather than holding a
/// listener and a connection attempt open forever.
/// </summary>
internal sealed class McpOAuthCoordinator
{
    internal static TimeSpan AuthorizationTimeout { get; set; } = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, string> _pending = new(StringComparer.Ordinal);

    /// <summary>
    /// A loopback redirect URI on a free ephemeral port. MCP treats PaRuX as a public client, and a
    /// public client's redirect has to be loopback - there is no PaRuX-owned web origin to send an
    /// authorization code to, and there should not be one: the code must never leave the machine
    /// that will hold the token.
    ///
    /// The port is picked by binding port 0 and immediately releasing it. That is a small race with
    /// anything else on the machine grabbing the same port in between, and it is the standard way
    /// to do this; the failure mode is a refused listener and a failed authorization the user can
    /// retry, not a wrong destination.
    /// </summary>
    internal static Uri AllocateLoopbackRedirect()
    {
        var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return new Uri($"http://127.0.0.1:{port}/parux-mcp-callback/");
    }

    /// <summary>The authorization URL a person still needs to visit for this server, or null.</summary>
    internal string? PendingAuthorizationUrl(string serverId) =>
        _pending.TryGetValue(serverId, out string? url) ? url : null;

    internal void Forget(string serverId) => _pending.TryRemove(serverId, out _);

    private const int MaximumQueryCharacters = 16_384;

    /// <summary>Captures the loopback response, but never attests that a code has been exchanged.</summary>
    internal Func<AuthorizationCallbackContext, CancellationToken, Task<AuthorizationResult?>> CreateCallbackHandler(string serverId) =>
        async (context, cancellationToken) =>
        {
            string? expectedState = ExpectedState(context.AuthorizationUri);
            if (expectedState is null || cancellationToken.IsCancellationRequested || !IsLoopbackRedirect(context.RedirectUri))
                return null;
            string authorizationUrl = context.AuthorizationUri.AbsoluteUri;
            _pending[serverId] = authorizationUrl;
            try
            {
                return await WaitForAuthorizationAsync(context.RedirectUri, expectedState, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _pending.TryRemove(new KeyValuePair<string, string>(serverId, authorizationUrl));
            }
        };

    /// <summary>The singleton OAuth state emitted by the SDK, never guessed or regenerated from the response.</summary>
    internal static string? ExpectedState(Uri authorizationUrl)
    {
        if (!authorizationUrl.IsAbsoluteUri || !TryFields(authorizationUrl.Query, out var fields)
            || !TryField(fields, "state", out string? state)) return null;
        return state;
    }

    /// <summary>Parse the actual response values; a valid provider refusal is terminal but supplies no code.</summary>
    internal static bool TryReadAuthorizationResponse(string query, string expectedState, out AuthorizationResult? authorization)
    {
        authorization = null;
        if (!ValidValue(expectedState) || !TryFields(query, out var fields)
            || !TryField(fields, "state", out string? actualState) || actualState is null
            || !FixedTimeEquals(actualState, expectedState)
            || !TryField(fields, "code", out string? code)
            || !TryField(fields, "iss", out string? issuer)
            || !TryField(fields, "error", out string? error)
            || (code is null) == (error is null))
            return false;

        if (code is not null)
        {
            // The SDK independently verifies state and checks the issuer according to server metadata.
            authorization = new AuthorizationResult { Code = code, State = actualState, Iss = issuer };
        }
        return true;
    }

    private static bool TryFields(string query, out Dictionary<string, StringValues> fields)
    {
        fields = new Dictionary<string, StringValues>(StringComparer.Ordinal);
        if (query.Length > MaximumQueryCharacters) return false;
        foreach (var field in QueryHelpers.ParseQuery(query))
        {
            // ParseQuery combines duplicate keys (including casing aliases). Require canonical OAuth parameter names
            // and validate that protocol fields contain only one value before consuming the loopback response.
            if (field.Key.Equals("state", StringComparison.OrdinalIgnoreCase) ||
                field.Key.Equals("code", StringComparison.OrdinalIgnoreCase) ||
                field.Key.Equals("iss", StringComparison.OrdinalIgnoreCase) ||
                field.Key.Equals("error", StringComparison.OrdinalIgnoreCase))
            {
                if (field.Key is not ("state" or "code" or "iss" or "error") || field.Value.Count != 1) return false;
                fields.Add(field.Key, field.Value);
            }
        }
        return true;
    }

    private static bool TryField(Dictionary<string, StringValues> fields, string name, out string? value)
    {
        value = null;
        if (!fields.TryGetValue(name, out StringValues entries)) return true;
        value = entries[0];
        return ValidValue(value);
    }

    private static bool ValidValue(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= MaximumQueryCharacters && !value.Any(char.IsControl);

    private static bool IsLoopbackRedirect(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttp && uri.Host == "127.0.0.1" &&
        uri.AbsolutePath == "/parux-mcp-callback/" && uri.Query.Length == 0 &&
        uri.Fragment.Length == 0 && uri.UserInfo.Length == 0;

    /// <summary>
    /// Waits on the one-shot loopback listener. Only a GET to the exact callback path with the expected
    /// state and one well-formed response can finish the wait. Malformed requests get a generic error.
    /// </summary>
    internal static async Task<AuthorizationResult?> WaitForAuthorizationAsync(Uri redirectUri, string? expectedState,
        CancellationToken cancellationToken, TimeSpan? timeoutOverride = null)
    {
        if (expectedState is null || !ValidValue(expectedState) || !IsLoopbackRedirect(redirectUri)
            || cancellationToken.IsCancellationRequested)
            return null;

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri.GetLeftPart(UriPartial.Path));
        try { listener.Start(); }
        catch (HttpListenerException) { return null; }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutOverride ?? AuthorizationTimeout);
        try
        {
            while (true)
            {
                HttpListenerContext context = await listener.GetContextAsync().WaitAsync(timeout.Token).ConfigureAwait(false);
                HttpListenerRequest request = context.Request;
                if (!request.IsLocal || request.HttpMethod != "GET" || request.Url is not { } url
                    || !string.Equals(url.AbsolutePath, redirectUri.AbsolutePath, StringComparison.Ordinal)
                    || !TryReadAuthorizationResponse(url.Query, expectedState, out AuthorizationResult? authorization))
                {
                    await RespondAsync(context, "This request was not the expected authorization response.", 400, timeout.Token).ConfigureAwait(false);
                    continue;
                }

                await RespondAsync(context, authorization is not null
                    ? "PaRuX received the authorization response and will verify it. You can close this tab."
                    : "Authorization was not completed. You can close this tab.", 200, timeout.Token).ConfigureAwait(false);
                return timeout.IsCancellationRequested ? null : authorization;
            }
        }
        catch (OperationCanceledException) { return null; }
        catch (HttpListenerException) { return null; }
        finally
        {
            try { listener.Stop(); } catch { }
        }
    }

    private static bool FixedTimeEquals(string a, string b) =>
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(a), System.Text.Encoding.UTF8.GetBytes(b));

    private static async Task RespondAsync(HttpListenerContext context, string message, int status, CancellationToken ct)
    {
        try
        {
            byte[] body = System.Text.Encoding.UTF8.GetBytes(
                "<!doctype html><meta charset=\"utf-8\"><title>PaRuX</title>"
                + "<body style=\"font:16px system-ui;padding:3rem\">"
                + WebUtility.HtmlEncode(message) + "</body>");
            context.Response.StatusCode = status;
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.ContentLength64 = body.Length;
            context.Response.Headers["Cache-Control"] = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            await context.Response.OutputStream.WriteAsync(body, ct).ConfigureAwait(false);
            context.Response.Close();
        }
        catch { /* the browser closing first is not a failure of the flow */ }
    }
}

/// <summary>
/// Persists the OAuth tokens the SDK obtains, encrypted, so restarting PaRuX Core does not send the
/// user back to a browser for every server they have already approved.
/// </summary>
internal sealed class McpProtectedTokenCache : ITokenCache
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly McpCredentialStore _store;
    private readonly string _serverId;

    internal McpProtectedTokenCache(McpCredentialStore store, string serverId)
    {
        _store = store;
        _serverId = serverId;
    }

    public ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
    {
        _store.Set(_serverId, McpCredentialStore.OAuthTokensKind,
            JsonSerializer.Serialize(tokens, JsonOptions));
        return ValueTask.CompletedTask;
    }

    public ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken)
    {
        string? json = _store.Get(_serverId, McpCredentialStore.OAuthTokensKind);
        if (string.IsNullOrWhiteSpace(json)) return ValueTask.FromResult<TokenContainer?>(null);
        try { return ValueTask.FromResult(JsonSerializer.Deserialize<TokenContainer>(json, JsonOptions)); }
        catch (JsonException) { return ValueTask.FromResult<TokenContainer?>(null); }
    }
}
