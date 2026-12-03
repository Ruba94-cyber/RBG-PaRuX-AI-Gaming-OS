using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace PaRuX.Server.Connectors;

/// <summary>Exact local owner selection. An eventual trusted boundary must derive this from owner intent, never a prompt/URL.</summary>
internal sealed record GoogleDriveFolderApproval(Guid OwnerSessionId, string AccountSubject, string OAuthClientId, string FolderId)
{
    internal bool IsValid => OwnerSessionId != Guid.Empty && Opaque(AccountSubject, 255) &&
        OAuthClientId is { Length: > 0 and <= 255 } && OAuthClientId.All(c => TokenCharacter(c) || c == '.') &&
        Opaque(FolderId, 128) && !string.Equals(FolderId, "root", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(FolderId, "appDataFolder", StringComparison.OrdinalIgnoreCase);

    private static bool Opaque(string? value, int maximum) =>
        value != null && value.Length > 0 && value.Length <= maximum && value.All(TokenCharacter);

    private static bool TokenCharacter(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '-';
    public override string ToString() => "Google Drive folder approval (redacted)";
}

/// <summary>
/// Future owner grant boundary. It must attest a real delegated Google grant, verified account, client,
/// canonical issuer, exact granted scope, expiry and revocation. No bearer import or OAuth implementation here.
/// </summary>
internal interface IGoogleDriveFolderGrantSource
{
    ValueTask<GoogleDriveFolderGrant?> AcquireAsync(GoogleDriveFolderApproval approval, CancellationToken cancellationToken);
}

internal sealed class GoogleDriveFolderGrant(GoogleDriveFolderApproval approval, bool ownerApproved, bool delegated,
    string issuer, string scope, DateTimeOffset expiresUtc, string bearer, CancellationToken revoked = default)
{
    internal const string CanonicalIssuer = "https://accounts.google.com";
    // Restricted and account-wide at the provider, but metadata-only and no writes. The adapter further restricts it
    // to the one chosen folder. drive.file would grant write authority; do not substitute it despite its per-file reach.
    internal const string RequiredScope = "https://www.googleapis.com/auth/drive.metadata.readonly";
    internal CancellationToken Revoked => revoked;

    internal bool IsUsable(GoogleDriveFolderApproval requested, DateTimeOffset now) =>
        ownerApproved && delegated && approval == requested && !revoked.IsCancellationRequested &&
        string.Equals(issuer, CanonicalIssuer, StringComparison.Ordinal) &&
        string.Equals(scope, RequiredScope, StringComparison.Ordinal) && expiresUtc > now &&
        bearer is { Length: > 0 and <= 8192 } && IsToken68(bearer);

    internal bool TryAuthorize(HttpRequestMessage request, GoogleDriveFolderApproval requested, DateTimeOffset now)
    {
        if (!requested.IsValid || !IsUsable(requested, now) || request.Method != HttpMethod.Get || request.Content is not null ||
            request.RequestUri is not { IsAbsoluteUri: true } uri ||
            !string.Equals(uri.AbsoluteUri, GoogleDriveFolderReader.FolderEndpoint(requested.FolderId).AbsoluteUri, StringComparison.Ordinal))
            return false;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return true;
    }

    internal bool ContainsCredential(string value) => value.Contains(bearer, StringComparison.Ordinal);

    private static bool IsToken68(string value)
    {
        bool seen = false, padding = false;
        foreach (char c in value)
        {
            if (c == '=') { padding = true; continue; }
            if (padding || !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '+' or '/')) return false;
            seen = true;
        }
        return seen;
    }

    public override string ToString() => "Google Drive delegated grant (redacted)";
}

internal enum GoogleDriveFolderReadStatus
{
    Success, GrantRequired, Offline, AccessRefused, NotAvailable, Throttled, Unavailable, TimedOut, InvalidResponse
}

internal sealed record GoogleDriveFolderMetadata(string Id, string Name)
{
    public override string ToString() => "Google Drive folder metadata (redacted)";
}

internal sealed record GoogleDriveFolderReadResult(GoogleDriveFolderReadStatus Status, GoogleDriveFolderMetadata? Folder = null);

/// <summary>
/// Internal first-party Drive v3 read of one exact approved folder; no writes, listing, child access, or media.
/// No provider registration, OAuth, or product surface. Google authorization policy and a real trusted owner grant
/// remain prerequisites for integration.
/// https://developers.google.com/workspace/drive/api/reference/rest/v3/files/get
/// https://developers.google.com/workspace/drive/api/guides/api-specific-auth
/// </summary>
internal sealed class GoogleDriveFolderReader : IDisposable
{
    internal const int MaximumResponseBytes = 16 * 1024;
    private const string FolderMimeType = "application/vnd.google-apps.folder";
    private const string Endpoint = "https://www.googleapis.com/drive/v3/files/";
    private const string Fields = "?fields=id%2Cname%2CmimeType%2Ctrashed";
    private static readonly TimeSpan MaximumTimeout = TimeSpan.FromSeconds(10);
    private readonly IGoogleDriveFolderGrantSource _grants;
    private readonly InternetSettingsService _internet;
    private readonly HttpClient _client;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _timeout;

    // Only call with an admitted, opaque folder ID. Keep query construction centralized for the grant gate.
    internal static Uri FolderEndpoint(string folderId) => new(Endpoint + folderId + Fields);

    internal static GoogleDriveFolderReader CreateGlobal(IGoogleDriveFolderGrantSource grants, InternetSettingsService internet) =>
        new(grants, internet, CreateGlobalTransport());

    // Preserve ordinary TLS/system proxy; no proxy/default credentials, redirects, cookies or unsupported fallback.
    internal static SocketsHttpHandler CreateGlobalTransport() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = true,
        DefaultProxyCredentials = null,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        MaxResponseHeadersLength = 16,
        MaxConnectionsPerServer = 2,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    internal GoogleDriveFolderReader(IGoogleDriveFolderGrantSource grants, InternetSettingsService internet,
        HttpMessageHandler handler, TimeProvider? clock = null, TimeSpan? timeout = null)
    {
        _grants = grants ?? throw new ArgumentNullException(nameof(grants));
        _internet = internet ?? throw new ArgumentNullException(nameof(internet));
        ArgumentNullException.ThrowIfNull(handler);
        _clock = clock ?? TimeProvider.System;
        _timeout = timeout ?? MaximumTimeout;
        if (_timeout <= TimeSpan.Zero || _timeout > MaximumTimeout) throw new ArgumentOutOfRangeException(nameof(timeout));
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal async Task<GoogleDriveFolderReadResult> ReadAsync(GoogleDriveFolderApproval approval, CancellationToken callerToken)
    {
        callerToken.ThrowIfCancellationRequested();
        if (!approval.IsValid) return Result(GoogleDriveFolderReadStatus.GrantRequired);
        CancellationToken internetEpoch = _internet.SwitchOffToken;
        if (internetEpoch.IsCancellationRequested || !_internet.GetEnabled()) return Result(GoogleDriveFolderReadStatus.Offline);
        using var timeout = new CancellationTokenSource(_timeout, _clock);
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(callerToken, internetEpoch, timeout.Token);
        GoogleDriveFolderGrant? grant = null;
        try
        {
            preparation.Token.ThrowIfCancellationRequested();
            grant = await AwaitAsync(_grants.AcquireAsync(approval, preparation.Token).AsTask(), preparation.Token).ConfigureAwait(false);
            preparation.Token.ThrowIfCancellationRequested();
            if (!_internet.GetEnabled()) return Result(GoogleDriveFolderReadStatus.Offline);
            if (grant is null || !grant.IsUsable(approval, _clock.GetUtcNow())) return Result(GoogleDriveFolderReadStatus.GrantRequired);
            using var execution = CancellationTokenSource.CreateLinkedTokenSource(preparation.Token, grant.Revoked);
            CancellationToken ct = execution.Token;
            ct.ThrowIfCancellationRequested();

            // Owner binding admits only an opaque ID; no caller-provided query or absolute URLs.
            Uri uri = FolderEndpoint(approval.FolderId);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!_internet.GetEnabled()) return Result(GoogleDriveFolderReadStatus.Offline);
            if (!grant.TryAuthorize(request, approval, _clock.GetUtcNow())) return Result(GoogleDriveFolderReadStatus.GrantRequired);
            ct.ThrowIfCancellationRequested();

            using HttpResponseMessage response = await AwaitAsync(
                _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct), ct, static value => value.Dispose())
                .ConfigureAwait(false);
            if (response.RequestMessage is not null &&
                (response.RequestMessage.Method != HttpMethod.Get ||
                 response.RequestMessage.RequestUri is not { IsAbsoluteUri: true } actual ||
                 !string.Equals(actual.AbsoluteUri, uri.AbsoluteUri, StringComparison.Ordinal)))
                return Result(GoogleDriveFolderReadStatus.InvalidResponse);
            if (response.StatusCode != HttpStatusCode.OK) return Result(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => GoogleDriveFolderReadStatus.AccessRefused,
                HttpStatusCode.NotFound or HttpStatusCode.Gone => GoogleDriveFolderReadStatus.NotAvailable,
                HttpStatusCode.TooManyRequests => GoogleDriveFolderReadStatus.Throttled,
                >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest => GoogleDriveFolderReadStatus.InvalidResponse,
                _ => GoogleDriveFolderReadStatus.Unavailable
            });
            if (response.Content.Headers.ContentLength is > MaximumResponseBytes ||
                response.Content.Headers.ContentEncoding.Count != 0 ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                return Result(GoogleDriveFolderReadStatus.InvalidResponse);

            Stream source = await AwaitAsync(response.Content.ReadAsStreamAsync(ct), ct, static value => value.Dispose())
                .ConfigureAwait(false);
            byte[] data = new byte[MaximumResponseBytes + 1];
            int length = 0;
            while (length < data.Length)
            {
                int read = await AwaitAsync(source.ReadAsync(data.AsMemory(length), ct).AsTask(), ct).ConfigureAwait(false);
                if (read == 0) break;
                length += read;
            }
            if (length > MaximumResponseBytes) return Result(GoogleDriveFolderReadStatus.InvalidResponse);

            using JsonDocument body = JsonDocument.Parse(data.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 8 });
            GoogleDriveFolderReadResult result = Parse(body.RootElement, approval.FolderId, grant);
            ct.ThrowIfCancellationRequested();
            if (!_internet.GetEnabled()) return Result(GoogleDriveFolderReadStatus.Offline);
            return grant.IsUsable(approval, _clock.GetUtcNow()) ? result : Result(GoogleDriveFolderReadStatus.GrantRequired);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        { throw new OperationCanceledException(callerToken); }
        catch (OperationCanceledException) when (internetEpoch.IsCancellationRequested)
        { return Result(GoogleDriveFolderReadStatus.Offline); }
        catch (OperationCanceledException) when (grant?.Revoked.IsCancellationRequested == true)
        { return Result(GoogleDriveFolderReadStatus.GrantRequired); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        { return Result(GoogleDriveFolderReadStatus.TimedOut); }
        catch (JsonException) { return Result(GoogleDriveFolderReadStatus.InvalidResponse); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return Result(GoogleDriveFolderReadStatus.Unavailable); }
    }

    private static GoogleDriveFolderReadResult Parse(JsonElement root, string expectedId, GoogleDriveFolderGrant grant)
    {
        if (root.ValueKind != JsonValueKind.Object) return Result(GoogleDriveFolderReadStatus.InvalidResponse);
        string? id = null, name = null, mime = null;
        bool? trashed = null;
        foreach (JsonProperty field in root.EnumerateObject())
        {
            switch (field.Name)
            {
                case "id":
                    if (id != null || field.Value.ValueKind != JsonValueKind.String) return Result(GoogleDriveFolderReadStatus.InvalidResponse);
                    id = field.Value.GetString();
                    break;
                case "name":
                    if (name != null || field.Value.ValueKind != JsonValueKind.String) return Result(GoogleDriveFolderReadStatus.InvalidResponse);
                    name = field.Value.GetString();
                    break;
                case "mimeType":
                    if (mime != null || field.Value.ValueKind != JsonValueKind.String) return Result(GoogleDriveFolderReadStatus.InvalidResponse);
                    mime = field.Value.GetString();
                    break;
                case "trashed":
                    if (trashed != null || field.Value.ValueKind is not (JsonValueKind.False or JsonValueKind.True))
                        return Result(GoogleDriveFolderReadStatus.InvalidResponse);
                    trashed = field.Value.GetBoolean();
                    break;
            }
        }
        if (!string.Equals(id, expectedId, StringComparison.Ordinal) || trashed is null ||
            name is not { Length: > 0 and <= 512 } || name.Any(char.IsControl) || grant.ContainsCredential(name) ||
            grant.ContainsCredential(expectedId) || mime is null)
            return Result(GoogleDriveFolderReadStatus.InvalidResponse);
        if (trashed == true || !string.Equals(mime, FolderMimeType, StringComparison.Ordinal))
            return Result(GoogleDriveFolderReadStatus.NotAvailable);
        return new(GoogleDriveFolderReadStatus.Success, new GoogleDriveFolderMetadata(expectedId, name));
    }

    private static GoogleDriveFolderReadResult Result(GoogleDriveFolderReadStatus status) => new(status);

    private static async Task<T> AwaitAsync<T>(Task<T> operation, CancellationToken ct, Action<T>? disposeLate = null)
    {
        try { return await operation.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _ = operation.ContinueWith(task =>
            {
                if (task.Status == TaskStatus.RanToCompletion)
                {
                    try { disposeLate?.Invoke(task.Result); } catch { }
                }
                else _ = task.Exception;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    public void Dispose() => _client.Dispose();
}
