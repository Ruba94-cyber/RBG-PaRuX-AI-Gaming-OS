using System.Net;

namespace PaRuX.Server.Connectors;

internal enum GoogleDriveDesktopCallbackStatus { Rejected, Cancelled, ProviderDenied, CodeAccepted }

internal sealed class GoogleDriveDesktopCallbackAuthorization(
    string code, GoogleDriveDesktopConsent.ExchangeInputs exchange)
{
    internal string Code { get; } = code;
    internal GoogleDriveDesktopConsent.ExchangeInputs Exchange { get; } = exchange;
    public override string ToString() => "Google Drive Desktop callback authorization (redacted)";
}

/// <summary>
/// Parse a bounded Google Desktop callback on an already owned loopback socket.
/// No listener, browser, token endpoint, or provider identity validation.
/// The caller supplies socket endpoints and the raw request target, not Host/Forwarded headers.
/// </summary>
internal static class GoogleDriveDesktopCallback
{
    private const int MaximumQueryLength = 12 * 1024;
    private const int MaximumFields = 12;

    internal static GoogleDriveDesktopCallbackStatus Handle(GoogleDriveDesktopConsent consent,
        GoogleDriveOwnerContext expected, IPEndPoint local, IPAddress remote, string method, string rawPath,
        string? rawQuery, out GoogleDriveDesktopCallbackAuthorization? authorization, CancellationToken ct = default)
    {
        authorization = null;
        if (ct.IsCancellationRequested) return GoogleDriveDesktopCallbackStatus.Cancelled;
        if (!IPAddress.Loopback.Equals(local.Address) || !IPAddress.Loopback.Equals(remote)
            || method != "GET" || rawPath != "/" || rawQuery is not { Length: > 1 and <= MaximumQueryLength }
            || rawQuery[0] != '?')
            return GoogleDriveDesktopCallbackStatus.Rejected;

        string? code = null, state = null, error = null;
        bool metadataAboutError = false;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int offset = 1;
        while (offset < rawQuery.Length)
        {
            ReadOnlySpan<char> remaining = rawQuery.AsSpan(offset);
            int del = remaining.IndexOf('&');
            ReadOnlySpan<char> field = del < 0 ? remaining : remaining[..del];
            int equals = field.IndexOf('=');
            if (equals is < 1 or > 32 || names.Count >= MaximumFields
                || !DesktopOAuthFormValue.TryDecode(field[(equals + 1)..], out string? value)
                || value is not { Length: > 0 } || !names.Add(field[..equals].ToString()))
                return GoogleDriveDesktopCallbackStatus.Rejected;
            // Exact wire names. Neither returned scope nor provider hints grant
            // anything: token and issuer validation remain separate requirements.
            switch (field[..equals])
            {
                case "code" when value.Length <= 8192 && value.All(ch => ch is >= '!' and <= '~'): code = value; break;
                case "state" when value.Length == 43: state = value; break;
                case "error" when value is "access_denied" or "server_error" or "temporarily_unavailable"
                    or "invalid_request" or "unauthorized_client" or "unsupported_response_type" or "invalid_scope":
                    error = value;
                    break;
                case "error_description" or "error_uri" when value.Length <= 2048: metadataAboutError = true; break;
                case "scope" when value.Length <= 2048 && ExpectedScopeMetadata(value): break;
                case "authuser" or "prompt" or "hd" when value.Length <= 2048: break;
                default: return GoogleDriveDesktopCallbackStatus.Rejected;
            }
            if (del < 0) break;
            offset += del + 1;
            if (offset >= rawQuery.Length) return GoogleDriveDesktopCallbackStatus.Rejected;
        }
        if (state is null || (code is null) == (error is null) || (code is not null && metadataAboutError))
            return GoogleDriveDesktopCallbackStatus.Rejected;
        if (ct.IsCancellationRequested) return GoogleDriveDesktopCallbackStatus.Cancelled;
        if (code is null)
        {
            bool denied = consent.Deny(expected, local, state, ct);
            return ct.IsCancellationRequested ? GoogleDriveDesktopCallbackStatus.Cancelled
                : denied ? GoogleDriveDesktopCallbackStatus.ProviderDenied : GoogleDriveDesktopCallbackStatus.Rejected;
        }

        var exchange = consent.Consume(expected, local, state, ct);
        if (ct.IsCancellationRequested) return GoogleDriveDesktopCallbackStatus.Cancelled;
        if (exchange is null) return GoogleDriveDesktopCallbackStatus.Rejected;
        authorization = new GoogleDriveDesktopCallbackAuthorization(code, exchange);
        return GoogleDriveDesktopCallbackStatus.CodeAccepted;
    }

    private static bool ExpectedScopeMetadata(string value)
    {
        string[] scopes = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return scopes.Length == 2 && scopes.Contains("openid", StringComparer.Ordinal)
            && scopes.Contains(GoogleDriveFolderGrant.RequiredScope, StringComparer.Ordinal);
    }
}
