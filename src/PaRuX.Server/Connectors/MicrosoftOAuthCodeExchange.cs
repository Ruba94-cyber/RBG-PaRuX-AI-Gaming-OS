using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace PaRuX.Server.Connectors;

/// <summary>One native public-client PKCE redemption against the reviewed global Microsoft tenant.
/// https://learn.microsoft.com/en-us/entra/identity-platform/v2-oauth2-auth-code-flow
/// A successful response is an opaque Graph access observation, never proof of a selected account,
/// a durable grant, or permission to read mail. No retry, refresh, redirect, or sign-in route.</summary>
internal sealed class MicrosoftOAuthCodeExchange(Func<HttpMessageHandler>? testTransport = null)
{
    internal const int MaximumResponseBytes = 32 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    internal enum Status { NoCurrentAuthorization, Cancelled, Refused, InvalidResponse, Unavailable, AccessObserved }

    internal sealed class Result(Status outcome, AccessObservation? access = null)
    {
        internal Status Outcome => outcome;
        internal AccessObservation? Access => access;
        public override string ToString() => "Microsoft OAuth code exchange: " + outcome;
    }

    internal sealed class AccessObservation(string bearer, DateTimeOffset expiresUtc,
        MicrosoftOAuthTransactions.Binding binding, MicrosoftOAuthDesktopLoopbackResult.ExchangeAuthority scope,
        CancellationToken caller)
    {
        private string? _bearer = bearer;
        internal DateTimeOffset ExpiresUtc => expiresUtc;

        // A downstream trusted identity/acquisition adapter must independently attest the
        // selected tenant/account before authorizing any Graph read. Do not decode bearer claims.
        internal string? TryTakeOpaqueAccess(MicrosoftOAuthTransactions.Binding expected,
            CancellationToken verifiedOwnerEpoch)
        {
            if (expected != binding || verifiedOwnerEpoch != scope.OwnerEpoch)
                return null;
            string? value = Interlocked.Exchange(ref _bearer, null);
            return !caller.IsCancellationRequested && scope.IsCurrent && scope.Clock.GetUtcNow() < expiresUtc ? value : null;
        }

        public override string ToString() => "Unverified Microsoft Graph access observation (redacted)";
    }

    internal async Task<Result> RedeemAsync(MicrosoftOAuthDesktopLoopbackResult callback,
        MicrosoftOAuthTransactions.Binding trustedBinding, CancellationToken verifiedOwnerEpoch,
        CancellationToken caller = default)
    {
        if (caller.IsCancellationRequested || verifiedOwnerEpoch.IsCancellationRequested) return new(Status.Cancelled);
        if (callback.Status != MicrosoftOAuthCallbackStatus.CodeAccepted || !verifiedOwnerEpoch.CanBeCanceled
            || callback.TryTakeExchange(trustedBinding, verifiedOwnerEpoch) is not { } claim)
            return new(Status.NoCurrentAuthorization);
        var scoped = claim.Authority;
        using var timeout = new CancellationTokenSource(Timeout, scoped.Clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(caller, scoped.OwnerEpoch,
            scoped.InternetEpoch, scoped.OriginalCaller, timeout.Token);
        CancellationToken ct = stop.Token;
        try
        {
            if (!scoped.IsCurrent || ct.IsCancellationRequested) return new(Status.Cancelled);
            MicrosoftOAuthCallbackAuthorization item = claim.Authorization;
            if (item.Code is not { Length: > 0 and <= 8192 } || item.Code.Any(c => c < '!' || c > '~')
                || item.Exchange.CodeVerifier is not { Length: 43 } verifier
                || verifier.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
                return new(Status.NoCurrentAuthorization);
            Uri endpoint = new("https://login.microsoftonline.com/" + trustedBinding.TenantId.ToString("D") + "/oauth2/v2.0/token");
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["grant_type"] = "authorization_code",
                    ["client_id"] = trustedBinding.ClientId.ToString("D"),
                    ["code"] = item.Code,
                    ["code_verifier"] = verifier,
                    ["redirect_uri"] = trustedBinding.RedirectUri,
                    ["scope"] = trustedBinding.Scope
                })
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var client = new HttpClient(testTransport?.Invoke() ?? MicrosoftGraphInboxReader.CreateGlobalTransport())
            {
                Timeout = System.Threading.Timeout.InfiniteTimeSpan
            };
            ct.ThrowIfCancellationRequested();
            DateTimeOffset sent = scoped.Clock.GetUtcNow();
            Task<HttpResponseMessage> pending = scoped.Internet.UseEnabledEpoch(scoped.InternetEpoch, () =>
            {
                ct.ThrowIfCancellationRequested();
                return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            });
            using HttpResponseMessage response = await ReadResponseAsync(pending, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !scoped.IsCurrent) return new(Status.Cancelled);
            // Never read/log OAuth errors, provider diagnostics or redirects.
            if (response.StatusCode != HttpStatusCode.OK) return new(Status.Refused);
            if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase)
                || response.Content.Headers.ContentLength > MaximumResponseBytes
                || response.Content.Headers.ContentEncoding.Count != 0)
                return new(Status.InvalidResponse);

            byte[] payload = new byte[MaximumResponseBytes + 1];
            try
            {
                using Stream stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                int read = 0;
                while (read < payload.Length)
                {
                    int count = await stream.ReadAsync(payload.AsMemory(read), ct).ConfigureAwait(false);
                    if (count == 0) break;
                    read += count;
                }
                if (ct.IsCancellationRequested || !scoped.IsCurrent) return new(Status.Cancelled);
                if (read == 0 || read > MaximumResponseBytes || (response.Content.Headers.ContentLength is long size && size != read))
                    return new(Status.InvalidResponse);
                if (Parse(payload.AsMemory(0, read), sent, trustedBinding, scoped, caller) is not { } observation)
                    return new(Status.InvalidResponse);
                return !ct.IsCancellationRequested && scoped.IsCurrent
                    ? new(Status.AccessObserved, observation) : new(Status.Cancelled);
            }
            finally { CryptographicOperations.ZeroMemory(payload); }
        }
        catch (OperationCanceledException) { return new(Status.Cancelled); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException or ArgumentException)
        {
            return ct.IsCancellationRequested || !scoped.IsCurrent ? new(Status.Cancelled) : new(Status.Unavailable);
        }
    }

    private static async Task<HttpResponseMessage> ReadResponseAsync(Task<HttpResponseMessage> pending, CancellationToken ct)
    {
        try { return await pending.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Best-effort cancellation cannot force a non-cooperative transport to stop.
            // The late response is disposed here and must never reach the owner/reader.
            _ = pending.ContinueWith(task =>
            {
                if (task.IsCompletedSuccessfully) task.Result.Dispose();
                else _ = task.Exception;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private static AccessObservation? Parse(ReadOnlyMemory<byte> payload, DateTimeOffset sent,
        MicrosoftOAuthTransactions.Binding binding,
        MicrosoftOAuthDesktopLoopbackResult.ExchangeAuthority scope, CancellationToken caller)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(payload, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 3 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            string? bearer = null, type = null, scopes = null;
            int lifetime = 0;
            foreach (JsonProperty field in doc.RootElement.EnumerateObject())
            {
                switch (field.Name)
                {
                    case "access_token" when field.Value.ValueKind == JsonValueKind.String: bearer = field.Value.GetString(); break;
                    case "token_type" when field.Value.ValueKind == JsonValueKind.String: type = field.Value.GetString(); break;
                    case "scope" when field.Value.ValueKind == JsonValueKind.String: scopes = field.Value.GetString(); break;
                    case "expires_in" when field.Value.ValueKind == JsonValueKind.Number && field.Value.TryGetInt32(out lifetime): break;
                    case "ext_expires_in" when field.Value.ValueKind == JsonValueKind.Number
                        && field.Value.TryGetInt32(out int extended) && extended >= 0: break;
                    default: return null; // no broader scope, refresh, ID token or unknown field
                }
            }
            if (!string.Equals(type, "Bearer", StringComparison.OrdinalIgnoreCase)
                || scopes is not (MicrosoftGraphInboxGrant.BasicScope or MicrosoftOAuthTransactions.MailReadBasicScope)
                || lifetime is <= 0 or > 86_400 || !MicrosoftGraphInboxGrant.IsValidBearer(bearer)
                || sent > scope.Clock.GetUtcNow()) return null;
            DateTimeOffset expires = sent.AddSeconds(lifetime);
            return expires > scope.Clock.GetUtcNow() ? new(bearer!, expires, binding, scope, caller) : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { return null; }
    }
}
