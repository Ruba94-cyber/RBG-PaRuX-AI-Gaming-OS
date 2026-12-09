using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace PaRuX.Server.Connectors;

/// <summary>
/// One in-memory consent attempt for a trusted Desktop owner. This does not open
/// the browser, parse callbacks, acquire tokens, or authorize Drive access.
/// A future host must independently validate actual listener and provider identity.
/// https://developers.google.com/identity/protocols/oauth2/native-app
/// </summary>
internal sealed class GoogleDriveDesktopConsent : IDisposable
{
    internal const string AuthorizationEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    internal const string ConsentScope = "openid " + GoogleDriveFolderGrant.RequiredScope;
    private const string ClientSuffix = ".apps.googleusercontent.com";
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private readonly object _gate = new();
    private readonly GoogleDriveOwnerContext _owner;
    private readonly CancellationToken _internetEpoch;
    private readonly TimeProvider _clock;
    private readonly long _started;
    private readonly int _port;
    private readonly string _clientId;
    private readonly byte[] _stateDigest;
    private readonly byte[] _verifier;
    private readonly Uri _authorizationUri;
    private readonly string _redirect;
    private bool _finished;

    internal sealed class ExchangeInputs(string clientId, string redirect, string verifier)
    {
        internal string ClientId { get; } = clientId;
        internal string RedirectUri { get; } = redirect;
        internal string CodeVerifier { get; } = verifier;
        public override string ToString() => "Google Drive exchange inputs (redacted)";
    }

    private GoogleDriveDesktopConsent(GoogleDriveOwnerContext owner, CancellationToken internetEpoch,
        string clientId, int port, TimeProvider clock)
    {
        _owner = owner;
        _internetEpoch = internetEpoch;
        _clock = clock;
        _started = clock.GetTimestamp();
        _port = port;
        _clientId = clientId;
        _redirect = FormattableString.Invariant($"http://127.0.0.1:{port}");
        string state = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        _stateDigest = SHA256.HashData(Encoding.ASCII.GetBytes(state));
        _verifier = RandomNumberGenerator.GetBytes(32);
        Span<byte> encoded = stackalloc byte[43];
        Base64Url.EncodeToUtf8(_verifier, encoded, out _, out _, isFinalBlock: true);
        string challenge = Base64Url.EncodeToString(SHA256.HashData(encoded));
        CryptographicOperations.ZeroMemory(encoded);

        var parameters = new (string Name, string Value)[]
        {
            ("client_id", clientId), ("redirect_uri", _redirect),
            ("response_type", "code"), ("scope", ConsentScope),
            ("state", state), ("code_challenge", challenge), ("code_challenge_method", "S256"),
            ("access_type", "online"), ("include_granted_scopes", "false"), ("prompt", "select_account")
        };
        _authorizationUri = new Uri(AuthorizationEndpoint + "?" + string.Join("&",
            parameters.Select(pair => pair.Name + "=" + Uri.EscapeDataString(pair.Value))));
    }

    internal static GoogleDriveDesktopConsent? Begin(GoogleDriveOwnerContext owner, Guid profileId,
        string clientId, IPEndPoint listener, bool reviewed, InternetSettingsService internet, TimeProvider? clock = null)
    {
        if (!reviewed || owner.ProfileId != profileId || !owner.IsCurrent || !ValidClient(clientId)
            || !IPAddress.Loopback.Equals(listener.Address) || listener.Port is < 1024 or > 65535)
            return null;
        CancellationToken epoch = internet.SwitchOffToken;
        if (epoch.IsCancellationRequested || !internet.GetEnabled()) return null;
        return new GoogleDriveDesktopConsent(owner, epoch, clientId, listener.Port, clock ?? TimeProvider.System);
    }

    internal Uri? ReviewAuthorizationUri(GoogleDriveOwnerContext owner)
    {
        lock (_gate)
            return IsLive() && owner == _owner ? _authorizationUri : null;
    }

    internal ExchangeInputs? Consume(GoogleDriveOwnerContext owner, IPEndPoint boundListener, string? returnedState,
        CancellationToken ct = default) =>
        TryFinish(owner, boundListener, returnedState, includeVerifier: true, out var exchange, ct) ? exchange : null;

    internal bool Deny(GoogleDriveOwnerContext owner, IPEndPoint boundListener, string? returnedState,
        CancellationToken ct = default) =>
        TryFinish(owner, boundListener, returnedState, includeVerifier: false, out _, ct);

    private bool TryFinish(GoogleDriveOwnerContext owner, IPEndPoint boundListener, string? returnedState,
        bool includeVerifier, out ExchangeInputs? exchange, CancellationToken ct)
    {
        exchange = null;
        if (ct.IsCancellationRequested || !IPAddress.Loopback.Equals(boundListener.Address) || boundListener.Port != _port
            || returnedState is not { Length: 43 }
            || returnedState.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')))
            return false;
        Span<byte> encoded = stackalloc byte[43];
        Span<byte> digest = stackalloc byte[32];
        Encoding.ASCII.GetBytes(returnedState, encoded);
        SHA256.HashData(encoded, digest);
        lock (_gate)
        {
            if (!IsLive() || owner != _owner || ct.IsCancellationRequested
                || !CryptographicOperations.FixedTimeEquals(digest, _stateDigest))
                return false;
            if (includeVerifier)
                exchange = new ExchangeInputs(_clientId, _redirect, Base64Url.EncodeToString(_verifier));
            Finish();
            return true;
        }
    }

    private bool IsLive()
    {
        if (_finished) return false;
        TimeSpan elapsed = _clock.GetElapsedTime(_started);
        if (!_owner.IsCurrent || _internetEpoch.IsCancellationRequested || elapsed < TimeSpan.Zero || elapsed >= Lifetime)
        {
            Finish();
            return false;
        }
        return true;
    }

    private void Finish()
    {
        _finished = true;
        CryptographicOperations.ZeroMemory(_verifier);
        CryptographicOperations.ZeroMemory(_stateDigest);
    }

    internal static bool ValidClient(string? value) => value is { Length: <= 128 }
        && value.Length > ClientSuffix.Length && value.EndsWith(ClientSuffix, StringComparison.Ordinal)
        && value[..^ClientSuffix.Length].All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    public void Dispose()
    {
        lock (_gate)
            Finish();
    }

    public override string ToString() => "Google Drive desktop consent attempt (redacted)";
}
