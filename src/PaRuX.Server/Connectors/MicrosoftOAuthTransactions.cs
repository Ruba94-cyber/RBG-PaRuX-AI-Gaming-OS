using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PaRuX.Server.Connectors;

/// <summary>
/// Internal groundwork for a tenant-specific Microsoft delegated read-only flow. No listener, network, credentials,
/// grants, or persistence. Only an authenticated desktop owner may eventually initiate or cancel a transaction.
/// Microsoft recommends a supported authentication library for actual token acquisition:
/// https://learn.microsoft.com/en-us/entra/identity-platform/v2-oauth2-auth-code-flow.
/// The trusted configuration must use an actual approved client and tenant, and a registered IPv4 loopback redirect
/// (including the port; do not assume the special localhost port rule applies to IP literals):
/// https://learn.microsoft.com/en-us/entra/identity-platform/reply-url.
/// </summary>
internal sealed class MicrosoftOAuthTransactions(TimeProvider? timeProvider = null) : IDisposable
{
    internal const string MailReadBasicScope = "https://graph.microsoft.com/Mail.ReadBasic";
    internal const string CallbackPath = "/oauth/microsoft/callback";
    internal const int MaximumPending = 8;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    // The owner session is a trusted Core identity, not an OAuth request or callback query parameter.
    internal sealed record Binding(Guid OwnerSessionId, Guid ClientId, Guid TenantId, string RedirectUri, string Scope);

    // No record-generated ToString containing state or a verifier. No verifier leaves the store before consumption.
    internal sealed class AuthorizationRequest(Guid transactionId, string state, string codeChallenge)
    {
        internal Guid TransactionId { get; } = transactionId;
        internal string State { get; } = state;
        internal string CodeChallenge { get; } = codeChallenge;
        internal string CodeChallengeMethod => "S256";
    }

    internal sealed class ExchangeContext(Binding binding, string codeVerifier)
    {
        internal Binding Binding { get; } = binding;
        internal string CodeVerifier { get; } = codeVerifier;
    }

    private sealed record Entry(Guid Id, Binding Binding, byte[] StateDigest, byte[] Verifier, long Started);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly List<Entry> _pending = [];
    private bool _disposed;

    internal bool TryBegin(Binding binding, out AuthorizationRequest? request)
    {
        request = null;
        if (!ValidBinding(binding)) return false;

        lock (_gate)
        {
            if (_disposed) return false;
            long now = _time.GetTimestamp();
            DiscardExpired(now);
            if (_pending.Count >= MaximumPending) return false;

            string state = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
            byte[] stateDigest = SHA256.HashData(Encoding.ASCII.GetBytes(state));
            byte[] verifierEntropy = RandomNumberGenerator.GetBytes(32);
            Span<byte> encodedVerifier = stackalloc byte[43];
            Base64Url.EncodeToUtf8(verifierEntropy, encodedVerifier, out _, out _, isFinalBlock: true);
            string challenge = Base64Url.EncodeToString(SHA256.HashData(encodedVerifier));
            CryptographicOperations.ZeroMemory(encodedVerifier);

            Guid id = Guid.NewGuid();
            _pending.Add(new Entry(id, binding, stateDigest, verifierEntropy, now));
            request = new AuthorizationRequest(id, state, challenge);
            return true;
        }
    }

    /// <summary>
    /// A future callback handler must parse a single provider result, reject duplicate/malformed parameters, and
    /// derive the exact redirect from the bound local listener (not Host/Forwarded headers). The expected binding
    /// comes from trusted Core state, never from browser input. Only a match yields the stored exchange inputs.
    /// </summary>
    internal bool TryConsume(Binding expected, string observedRedirect, string? state, out ExchangeContext? exchange,
        CancellationToken ct = default) =>
        TryFinish(expected, observedRedirect, state, includeVerifier: true, out exchange, ct);

    /// <summary>Consume a matching provider error (including consent refusal) without returning exchange data.</summary>
    internal bool TryDeny(Binding expected, string observedRedirect, string? state, CancellationToken ct = default) =>
        TryFinish(expected, observedRedirect, state, includeVerifier: false, out _, ct);

    internal bool TryCancel(Guid ownerSessionId, Guid transactionId)
    {
        lock (_gate)
        {
            if (_disposed) return false;
            DiscardExpired(_time.GetTimestamp());
            int index = _pending.FindIndex(e => e.Id == transactionId && e.Binding.OwnerSessionId == ownerSessionId);
            if (index < 0) return false;
            DiscardAt(index);
            return true;
        }
    }

    private bool TryFinish(Binding expected, string observedRedirect, string? state, bool includeVerifier,
        out ExchangeContext? exchange, CancellationToken ct)
    {
        exchange = null;
        if (ct.IsCancellationRequested || !string.Equals(expected.RedirectUri, observedRedirect, StringComparison.Ordinal) || !ValidState(state))
            return false;

        Span<byte> ascii = stackalloc byte[43];
        Encoding.ASCII.GetBytes(state!, ascii);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(ascii, digest);

        lock (_gate)
        {
            if (_disposed || ct.IsCancellationRequested) return false;
            DiscardExpired(_time.GetTimestamp());
            for (int i = 0; i < _pending.Count; i++)
            {
                Entry entry = _pending[i];
                if (!CryptographicOperations.FixedTimeEquals(entry.StateDigest, digest) || entry.Binding != expected)
                    continue;
                if (includeVerifier)
                    exchange = new ExchangeContext(entry.Binding, Base64Url.EncodeToString(entry.Verifier));
                DiscardAt(i);
                return true;
            }
            return false;
        }
    }

    internal static bool ValidBinding(Binding binding)
    {
        if (binding.OwnerSessionId == Guid.Empty || binding.ClientId == Guid.Empty || binding.TenantId == Guid.Empty ||
            !string.Equals(binding.Scope, MailReadBasicScope, StringComparison.Ordinal))
            return false;

        // Only the exact numeric IPv4 loopback form, with an explicit nonprivileged port and this callback path.
        // Comparing the raw value, not a normalized Uri, rejects userinfo, queries, fragments, escapes and aliases.
        return Uri.TryCreate(binding.RedirectUri, UriKind.Absolute, out Uri? uri) && uri.Port >= 1024 &&
            string.Equals(binding.RedirectUri, string.Create(CultureInfo.InvariantCulture,
                $"http://127.0.0.1:{uri.Port}{CallbackPath}"), StringComparison.Ordinal);
    }

    private static bool ValidState(string? state)
    {
        if (state is not { Length: 43 }) return false;
        foreach (char ch in state)
        {
            if (ch is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_'))
                return false;
        }
        return true;
    }

    // Expired transactions are never accepted, are purged on the next operation, and are all zeroed on disposal.
    private void DiscardExpired(long now)
    {
        for (int i = _pending.Count - 1; i >= 0; i--)
        {
            if (_time.GetElapsedTime(_pending[i].Started, now) >= Lifetime)
                DiscardAt(i);
        }
    }

    private void DiscardAt(int index)
    {
        CryptographicOperations.ZeroMemory(_pending[index].Verifier);
        _pending.RemoveAt(index);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            while (_pending.Count > 0) DiscardAt(_pending.Count - 1);
        }
    }
}
