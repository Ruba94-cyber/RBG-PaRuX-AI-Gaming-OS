using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace PaRuX.Server.Connectors;

/// <summary>A tenant/account selected by a trusted local owner boundary, never by untrusted mail data.</summary>
internal readonly record struct GraphInboxOwnerApproval(Guid TenantId, Guid AccountObjectId);

internal interface IMicrosoftGraphInboxGrantSource
{
    // A future owner-controlled grant store validates issuer, signature, audience, delegated scope,
    // tenant/account, and revocation before attesting these facts. This adapter does not validate JWTs.
    ValueTask<MicrosoftGraphInboxGrant?> AcquireAsync(GraphInboxOwnerApproval approval, CancellationToken cancellationToken);
}

internal sealed class MicrosoftGraphInboxGrant(
    Guid tenantId, Guid accountObjectId, bool ownerAuthorized, bool delegated,
    string audience, string scope, DateTimeOffset expiresUtc, string? bearer)
{
    internal const string GlobalAudience = "https://graph.microsoft.com/";
    internal const string BasicScope = "Mail.ReadBasic";

    internal bool TryApply(HttpRequestMessage request, GraphInboxOwnerApproval approval, DateTimeOffset now)
    {
        if (!ownerAuthorized || !delegated || tenantId != approval.TenantId || accountObjectId != approval.AccountObjectId ||
            !string.Equals(audience, GlobalAudience, StringComparison.Ordinal) ||
            !string.Equals(scope, BasicScope, StringComparison.Ordinal) || expiresUtc <= now ||
            !IsValidBearer(bearer) || !MicrosoftGraphInboxReader.IsExactInboxRequest(request)
            || request.Content != null || request.Headers.Host != null || request.Headers.Authorization != null)
            return false;

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return true;
    }

    internal static bool IsValidBearer(string? value)
    {
        if (value is not { Length: > 0 and <= 8192 }) return false;
        bool dataSeen = false, paddingSeen = false;
        foreach (char c in value)
        {
            if (c == '=') { paddingSeen = true; continue; }
            if (paddingSeen || !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '+' or '/'))
                return false;
            dataSeen = true;
        }
        return dataSeen;
    }

    internal bool ContainsCredential(string? value) =>
        bearer is not null && value?.Contains(bearer, StringComparison.Ordinal) == true;

    public override string ToString() => "Microsoft Graph inbox grant (redacted)";
}

internal enum GraphInboxReadStatus
{
    Success, GrantRequired, AccessRefused, Throttled, Unavailable, TimedOut, InvalidResponse
}

internal sealed record GraphInboxMessage(string Id, string? Subject, DateTimeOffset ReceivedUtc)
{
    public override string ToString() => "Microsoft Graph inbox message metadata (redacted)";
}
internal sealed record GraphInboxProvenance(string Provider, string Folder);
internal sealed record GraphInboxReadResult(GraphInboxReadStatus Status, IReadOnlyList<GraphInboxMessage> Messages,
    GraphInboxProvenance Provenance, bool HasMore);

/// <summary>One read-only Global Graph inbox page. Subjects are untrusted display data, never directives.</summary>
internal sealed class MicrosoftGraphInboxReader : IDisposable
{
    internal const int MaximumMessages = 25;
    internal const int MaximumResponseBytes = 128 * 1024;
    private const string InboxUrl =
        "https://graph.microsoft.com/v1.0/me/mailFolders/inbox/messages?$top=25&$select=id,subject,receivedDateTime";
    private static readonly Uri Inbox = new(InboxUrl);

    internal static bool IsExactInboxRequest(HttpRequestMessage request)
        => string.Equals(request.Method.Method, "GET", StringComparison.Ordinal)
            && request.RequestUri is { IsAbsoluteUri: true } target
            && string.Equals(target.OriginalString, InboxUrl, StringComparison.Ordinal);
    private static readonly GraphInboxProvenance Provenance = new("microsoft-graph-global-v1", "inbox");
    private static readonly TimeSpan MaximumTimeout = TimeSpan.FromSeconds(10);
    private readonly IMicrosoftGraphInboxGrantSource _grants;
    private readonly HttpClient _client;
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _clock;

    // Integration must first enforce the local Internet policy and obtain a
    // real owner-controlled grant source. This type has no route or registration.
    internal static MicrosoftGraphInboxReader CreateGlobal(IMicrosoftGraphInboxGrantSource grants)
    {
        ArgumentNullException.ThrowIfNull(grants);
        return new(grants, CreateGlobalTransport());
    }

    // Ordinary TLS and system proxy configuration are preserved. No default
    // credentials, custom TLS callbacks, cookies or proxy-bypass fallback.
    internal static SocketsHttpHandler CreateGlobalTransport() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = true,
        DefaultProxyCredentials = null,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        MaxResponseHeadersLength = 16, // KiB
        MaxConnectionsPerServer = 2,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    // Test harnesses may inject handlers; the reader owns their lifetime. Product code uses CreateGlobal.
    internal MicrosoftGraphInboxReader(IMicrosoftGraphInboxGrantSource grants, HttpMessageHandler handler,
        TimeProvider? clock = null, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(grants);
        ArgumentNullException.ThrowIfNull(handler);
        _grants = grants;
        _clock = clock ?? TimeProvider.System;
        _timeout = timeout ?? MaximumTimeout;
        if (_timeout <= TimeSpan.Zero || _timeout > MaximumTimeout)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public async Task<GraphInboxReadResult> ReadAsync(GraphInboxOwnerApproval approval, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (approval.TenantId == Guid.Empty || approval.AccountObjectId == Guid.Empty)
            return Result(GraphInboxReadStatus.GrantRequired);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(_timeout);
        CancellationToken ct = budget.Token;
        try
        {
            MicrosoftGraphInboxGrant? grant;
            try
            {
                grant = await AwaitWithinBudget(_grants.AcquireAsync(approval, ct).AsTask(), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException)
            { return Result(GraphInboxReadStatus.GrantRequired); }

            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Get, Inbox);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (grant is null || !grant.TryApply(request, approval, _clock.GetUtcNow()))
                return Result(GraphInboxReadStatus.GrantRequired);

            using HttpResponseMessage response = await AwaitWithinBudget(
                _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct), ct, static late => late.Dispose())
                .ConfigureAwait(false);
            if (response.RequestMessage is { } observed && !IsExactInboxRequest(observed))
                return Result(GraphInboxReadStatus.InvalidResponse);
            if (response.StatusCode != HttpStatusCode.OK)
                return Result(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => GraphInboxReadStatus.AccessRefused,
                    HttpStatusCode.TooManyRequests => GraphInboxReadStatus.Throttled,
                    >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest => GraphInboxReadStatus.InvalidResponse,
                    _ => GraphInboxReadStatus.Unavailable
                });

            if (response.Content.Headers.ContentLength is > MaximumResponseBytes ||
                response.Content.Headers.ContentEncoding.Count != 0 ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                return Result(GraphInboxReadStatus.InvalidResponse);
            Stream source = await AwaitWithinBudget(response.Content.ReadAsStreamAsync(ct), ct, static late => late.Dispose())
                .ConfigureAwait(false);
            byte[] data = new byte[MaximumResponseBytes + 1];
            int length = 0;
            while (length < data.Length)
            {
                int read = await AwaitWithinBudget(source.ReadAsync(data.AsMemory(length), ct).AsTask(), ct).ConfigureAwait(false);
                if (read == 0) break;
                length += read;
            }
            if (length > MaximumResponseBytes)
                return Result(GraphInboxReadStatus.InvalidResponse);
            using JsonDocument document = JsonDocument.Parse(data.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 16 });
            ct.ThrowIfCancellationRequested();
            return Parse(document.RootElement, grant);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        { throw new OperationCanceledException(cancellationToken); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { return Result(GraphInboxReadStatus.TimedOut); }
        catch (JsonException)
        { return Result(GraphInboxReadStatus.InvalidResponse); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { return Result(GraphInboxReadStatus.Unavailable); }
    }

    private static async Task<T> AwaitWithinBudget<T>(Task<T> pending, CancellationToken ct, Action<T>? disposeLate = null)
    {
        try { return await pending.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A pending operation cannot extend the caller's wait budget.
            // Observe late faults without logging, and release late responses/streams.
            _ = pending.ContinueWith(task =>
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

    private static GraphInboxReadResult Parse(JsonElement root, MicrosoftGraphInboxGrant grant)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return Result(GraphInboxReadStatus.InvalidResponse);
        bool hasValue = false, hasMore = false;
        JsonElement list = default;
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (property.NameEquals("value"))
            {
                if (hasValue || property.Value.ValueKind != JsonValueKind.Array)
                    return Result(GraphInboxReadStatus.InvalidResponse);
                list = property.Value;
                hasValue = true;
            }
            else if (property.NameEquals("@odata.nextLink"))
            {
                // Never retain, return or follow the actual URL.
                if (hasMore || property.Value.ValueKind != JsonValueKind.String)
                    return Result(GraphInboxReadStatus.InvalidResponse);
                hasMore = true;
            }
        }

        if (!hasValue || list.GetArrayLength() > MaximumMessages)
            return Result(GraphInboxReadStatus.InvalidResponse);
        var entries = new List<GraphInboxMessage>(list.GetArrayLength());
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement row in list.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object)
                return Result(GraphInboxReadStatus.InvalidResponse);
            string? id = null, subject = null;
            DateTimeOffset? received = null;
            bool subjectSeen = false;
            foreach (JsonProperty property in row.EnumerateObject())
            {
                if (property.NameEquals("id"))
                {
                    if (id is not null || property.Value.ValueKind != JsonValueKind.String ||
                        property.Value.GetString() is not { Length: > 0 and <= 1024 } safeId ||
                        safeId.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
                        return Result(GraphInboxReadStatus.InvalidResponse);
                    id = safeId;
                }
                else if (property.NameEquals("subject"))
                {
                    if (subjectSeen || property.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                        return Result(GraphInboxReadStatus.InvalidResponse);
                    subjectSeen = true;
                    if (property.Value.ValueKind == JsonValueKind.String)
                        subject = SafeSubject(property.Value.GetString()!);
                }
                else if (property.NameEquals("receivedDateTime"))
                {
                    if (received is not null || property.Value.ValueKind != JsonValueKind.String ||
                        !HasExplicitOffset(property.Value.GetString()!) ||
                        !property.Value.TryGetDateTimeOffset(out DateTimeOffset timestamp))
                        return Result(GraphInboxReadStatus.InvalidResponse);
                    received = timestamp.ToUniversalTime();
                }
            }

            if (id is null || received is null || !ids.Add(id) ||
                grant.ContainsCredential(id) || grant.ContainsCredential(subject))
                return Result(GraphInboxReadStatus.InvalidResponse);
            entries.Add(new GraphInboxMessage(id, subject, received.Value));
        }
        return new(GraphInboxReadStatus.Success, entries.AsReadOnly(), Provenance, hasMore);
    }

    private static bool HasExplicitOffset(string text) => text.EndsWith('Z') ||
        (text.Length >= 6 && (text[^6] is '+' or '-') && text[^3] == ':');

    private static string SafeSubject(string source)
    {
        const int maxScalars = 256;
        var subject = new StringBuilder(Math.Min(maxScalars, source.Length));
        int count = 0;
        foreach (Rune rune in source.EnumerateRunes())
        {
            if (Rune.IsControl(rune) || Rune.GetUnicodeCategory(rune) == System.Globalization.UnicodeCategory.Format)
                continue;
            subject.Append(rune);
            if (++count == maxScalars) break;
        }
        return subject.ToString();
    }

    private static GraphInboxReadResult Result(GraphInboxReadStatus status) => new(status, [], Provenance, false);
    public void Dispose() => _client.Dispose();
}
