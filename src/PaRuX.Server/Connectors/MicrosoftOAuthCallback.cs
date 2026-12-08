using System.Net;
using System.Text;

namespace PaRuX.Server.Connectors;

internal enum MicrosoftOAuthCallbackStatus { Rejected, Cancelled, ProviderDenied, CodeAccepted }

/// <summary>Internal PKCE exchange inputs. Never serialize or place these values in diagnostics or browser output.</summary>
internal sealed class MicrosoftOAuthCallbackAuthorization(
    string code, MicrosoftOAuthTransactions.ExchangeContext exchange)
{
    internal string Code { get; } = code;
    internal MicrosoftOAuthTransactions.ExchangeContext Exchange { get; } = exchange;
    public override string ToString() => "Microsoft OAuth callback authorization (redacted)";
}

/// <summary>
/// Validates the Microsoft authorization-code query response, not an HTTP listener or token exchange.
/// The future dedicated host must supply actual socket endpoints, the configured exact redirect and the raw,
/// unnormalized path and query; never derive these from Host, Forwarded headers, or a request URL.
/// https://learn.microsoft.com/en-us/entra/identity-platform/v2-oauth2-auth-code-flow
/// </summary>
internal static class MicrosoftOAuthCallback
{
    private const int MaximumQueryLength = 12 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static MicrosoftOAuthCallbackStatus Handle(
        MicrosoftOAuthTransactions transactions, MicrosoftOAuthTransactions.Binding expected,
        string registeredRedirect, IPEndPoint local, IPAddress remote, string method,
        string rawPath, string? rawQuery, out MicrosoftOAuthCallbackAuthorization? authorization,
        CancellationToken ct = default)
    {
        authorization = null;
        if (ct.IsCancellationRequested) return MicrosoftOAuthCallbackStatus.Cancelled;
        if (!IPAddress.Loopback.Equals(local.Address) || !IPAddress.Loopback.Equals(remote) ||
            !string.Equals(method, "GET", StringComparison.Ordinal) ||
            !string.Equals(rawPath, MicrosoftOAuthTransactions.CallbackPath, StringComparison.Ordinal) ||
            !string.Equals(expected.RedirectUri, registeredRedirect, StringComparison.Ordinal) ||
            !Uri.TryCreate(registeredRedirect, UriKind.Absolute, out Uri? redirect) || redirect.Port != local.Port ||
            rawQuery is not { Length: > 1 and <= MaximumQueryLength } || rawQuery[0] != '?')
            return MicrosoftOAuthCallbackStatus.Rejected;

        string? code = null, state = null, error = null, description = null, sessionState = null;
        int offset = 1;
        while (offset < rawQuery.Length)
        {
            ReadOnlySpan<char> remaining = rawQuery.AsSpan(offset);
            int separator = remaining.IndexOf('&');
            ReadOnlySpan<char> field = separator < 0 ? remaining : remaining[..separator];
            int equals = field.IndexOf('=');
            if (equals <= 0 ||
                !TryDecode(field[(equals + 1)..], out string? value) || value is not { Length: > 0 })
                return MicrosoftOAuthCallbackStatus.Rejected;
            switch (field[..equals])
            {
                case "code" when code is null && value.Length <= 8192 && value.All(IsVisibleAscii): code = value; break;
                case "state" when state is null && value.Length == 43: state = value; break;
                case "error" when error is null && IsProviderError(value): error = value; break;
                case "error_description" when description is null && value.Length <= 2048: description = value; break;
                case "session_state" when sessionState is null && Guid.TryParseExact(value, "D", out _): sessionState = value; break;
                default: return MicrosoftOAuthCallbackStatus.Rejected;
            }
            if (separator < 0) break;
            offset += separator + 1;
            if (offset >= rawQuery.Length) return MicrosoftOAuthCallbackStatus.Rejected;
        }
        if (state is null || (code is null) == (error is null) ||
            code is not null && description is not null || error is not null && sessionState is not null)
            return MicrosoftOAuthCallbackStatus.Rejected;
        if (ct.IsCancellationRequested) return MicrosoftOAuthCallbackStatus.Cancelled;

        if (code is null)
        {
            bool denied = transactions.TryDeny(expected, registeredRedirect, state, ct);
            if (ct.IsCancellationRequested) return MicrosoftOAuthCallbackStatus.Cancelled;
            return denied ? MicrosoftOAuthCallbackStatus.ProviderDenied : MicrosoftOAuthCallbackStatus.Rejected;
        }

        bool consumed = transactions.TryConsume(expected, registeredRedirect, state, out var exchange, ct);
        if (ct.IsCancellationRequested) return MicrosoftOAuthCallbackStatus.Cancelled;
        if (!consumed || exchange is null) return MicrosoftOAuthCallbackStatus.Rejected;
        authorization = new(code, exchange);
        return MicrosoftOAuthCallbackStatus.CodeAccepted;
    }

    private static bool IsProviderError(string value) => value is "invalid_request" or "unauthorized_client"
        or "access_denied" or "unsupported_response_type" or "server_error" or "temporarily_unavailable"
        or "invalid_resource" or "login_required" or "interaction_required" or "consent_required";

    private static bool IsVisibleAscii(char ch) => ch is >= '!' and <= '~';

    private static bool TryDecode(ReadOnlySpan<char> field, out string? value)
    {
        value = null;
        byte[] bytes = new byte[field.Length];
        int length = 0;
        try
        {
            for (int i = 0; i < field.Length; i++)
            {
                char ch = field[i];
                if (ch == '%')
                {
                    if (field.Length - i < 3 || Hex(field[i + 1]) is not int hi || Hex(field[i + 2]) is not int lo)
                        return false;
                    bytes[length++] = (byte)((hi << 4) + lo);
                    i += 2;
                }
                else
                {
                    if (!IsVisibleAscii(ch) || ch == '#') return false;
                    bytes[length++] = ch == '+' ? (byte)' ' : (byte)ch;
                }
            }
            string decoded = StrictUtf8.GetString(bytes, 0, length);
            if (decoded.Any(char.IsControl)) return false;
            value = decoded;
            return true;
        }
        catch (DecoderFallbackException) { return false; }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
    }

    private static int? Hex(char ch) => ch switch
    {
        >= '0' and <= '9' => ch - '0',
        >= 'a' and <= 'f' => ch - 'a' + 10,
        >= 'A' and <= 'F' => ch - 'A' + 10,
        _ => null
    };
}
