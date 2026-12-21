using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal static class CorporateNamedHumanSignInEndpoints
{
    internal static void MapCorporateNamedHumanSignIn(this WebApplication app, Func<bool> corporate,
        Func<CorporateHumanInstallationBootstrap?> bootstrap, Func<HttpContext, string, CorporateHumanReviewStamp?> selection,
        Func<HttpContext, string, CorporateHumanReviewStamp, Func<string?>, string?> whileReviewed,
        TimeProvider? clock = null, Func<string, CancellationToken, string>? observeEmbedding = null,
        Func<string, CancellationToken, string>? observeChatStarter = null)
    {
        // Instantiate inert memory only; no storage observation starts until explicit review and sign-in.
        var authority = new CorporateHumanSessionAuthority(corporate, bootstrap, clock);
        MarkPrivate(app.MapGet(CorporateNamedHumanSignIn.Route, (Func<HttpContext, IResult>)(context =>
            authority.ObserveOwnerTransportScope(context) ? Reply(CorporateNamedHumanSignIn.Ready)
                : Results.StatusCode(StatusCodes.Status403Forbidden))));
        MarkPrivate(app.MapPost(CorporateNamedHumanSignIn.Route,
            (Func<HttpContext, Task<IResult>>)(context => RunAsync(context, authority, selection, whileReviewed))));
        MarkPrivate(app.MapPost(CorporateNamedHumanOwnAccess.Route,
            (Func<HttpContext, Task<IResult>>)(context => ReadOwnAccessAsync(context, authority))));

        MarkPrivate(app.MapPost(CorporateNamedHumanSecurityHistory.Route,
            (Func<HttpContext, Task<IResult>>)(context => ReadOwnSecurityHistoryAsync(context, authority))));

        var embedding = new CorporateNamedOperatorEmbeddingActions(authority, clock ?? TimeProvider.System,
            CorporateNamedOperatorAction.CheckMiniLm, observeEmbedding ?? LocalDepthPackStorage.ObserveCorporateMiniLmFile);
        MarkPrivate(app.MapPost(CorporateNamedEmbeddingAssetCheck.Route,
            (Func<HttpContext, Task<IResult>>)(context => CheckEmbeddingAssetAsync(context, authority, embedding))));
        // The separate fixed operation gets a separate one-use review slot.
        var starter = new CorporateNamedOperatorEmbeddingActions(authority, clock ?? TimeProvider.System,
            CorporateNamedOperatorAction.CheckChatStarter, observeChatStarter ?? LocalDepthPackStorage.ObserveCorporateOfflineChatStarter);
        MarkPrivate(app.MapPost(CorporateNamedEmbeddingAssetCheck.ChatStarterRoute,
            (Func<HttpContext, Task<IResult>>)(context => CheckEmbeddingAssetAsync(context, authority, starter)))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(CorporateNamedEmbeddingAssetCheck.MaximumBytes)));

        static void MarkPrivate(RouteHandlerBuilder route) => route.AddEndpointFilter((invocation, next) =>
        {
            invocation.HttpContext.Response.Headers.CacheControl = "no-store";
            return next(invocation);
        }).RequireDesktopOwner();
    }

    // Runs before generic authentication/diagnostics so even an outer denial cannot be cacheable.
    internal static void ProtectCorporateNamedHumanSignInResponses(this WebApplication app) =>
        app.Use(async (context, next) =>
        {
            if (CorporateNamedHumanSignIn.IsPrivateRoute(context.Request.Path.Value))
            {
                context.Response.Headers.CacheControl = "no-store";
                context.Response.OnStarting(() =>
                {
                    context.Response.Headers.CacheControl = "no-store";
                    return Task.CompletedTask;
                });
            }
            await next();
        });

    private static async Task<IResult> RunAsync(HttpContext context, CorporateHumanSessionAuthority authority,
        Func<HttpContext, string, CorporateHumanReviewStamp?> selection,
        Func<HttpContext, string, CorporateHumanReviewStamp, Func<string?>, string?> whileReviewed)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!Allowed()) return Results.StatusCode(StatusCodes.Status403Forbidden);
        object? request = await ReadExactAsync(context.Request, context.RequestAborted);
        if (!Allowed()) return Results.StatusCode(StatusCodes.Status403Forbidden);

        switch (request)
        {
            case CorporateNamedHumanSignInRequest begin:
                var shown = selection(context, begin.Selection);
                string? capability = shown is null ? null : authority.BeginDesktopTransport(context, begin.DisplayName,
                    begin.Password, shown, () => selection(context, begin.Selection) == shown,
                    issue => whileReviewed(context, begin.Selection, shown, issue));
                if (!Allowed()) return Results.StatusCode(StatusCodes.Status403Forbidden);
                return capability is not null ? Reply(CorporateNamedHumanSignIn.SignedIn, capability)
                    : Reply(CorporateNamedHumanSignIn.Unavailable);
            case CorporateNamedHumanSessionRequest command when command.Action == CorporateNamedHumanSignIn.Status:
                bool active = authority.IsDesktopTransportActive(context, command.Capability);
                if (!Allowed()) return Results.StatusCode(StatusCodes.Status403Forbidden);
                return Reply(active ? CorporateNamedHumanSignIn.Active : CorporateNamedHumanSignIn.Unavailable);
            case CorporateNamedHumanSessionRequest command when command.Action == CorporateNamedHumanSignIn.End:
                authority.EndDesktopTransport(context, command.Capability);
                return Allowed() ? Reply(CorporateNamedHumanSignIn.SignedOut)
                    : Results.StatusCode(StatusCodes.Status403Forbidden);
            default:
                return Results.BadRequest();
        }

        bool Allowed() => authority.ObserveOwnerTransportScope(context);
    }

    private static async Task<IResult> ReadOwnAccessAsync(HttpContext context, CorporateHumanSessionAuthority authority)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!authority.ObserveOwnerTransportScope(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        object? request = await ReadExactAsync(context.Request, context.RequestAborted, ownAccess: true);
        if (!authority.ObserveOwnerTransportScope(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (request is not CorporateNamedHumanOwnAccessRequest own) return Results.BadRequest();

        var current = authority.ReadDesktopOwnAccess(context, own.Capability);
        if (!authority.ObserveOwnerTransportScope(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        return Results.Ok(current ?? new(CorporateNamedHumanOwnAccess.Unavailable, null, null));
    }

    private static async Task<IResult> ReadOwnSecurityHistoryAsync(HttpContext context, CorporateHumanSessionAuthority authority)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!authority.ObserveOwnerTransportScope(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        object? request = await ReadExactAsync(context.Request, context.RequestAborted, ownAccess: true);
        if (!authority.ObserveOwnerTransportScope(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (request is not CorporateNamedHumanOwnAccessRequest own) return Results.BadRequest();

        bool includeOfflineChecks = false;
        if (context.Request.Headers.TryGetValue(CorporateNamedHumanSecurityHistory.IncludeOfflineChecksHeader, out var include))
        {
            if (include.Count != 1 || include[0] != "1") return Results.BadRequest();
            includeOfflineChecks = true;
        }
        var current = authority.ReadDesktopOwnSecurityHistory(context, own.Capability, includeOfflineChecks);
        if (!authority.ObserveOwnerTransportScope(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        return Results.Ok(current ?? new(CorporateNamedHumanSecurityHistory.Unavailable, []));
    }

    private static async Task<IResult> CheckEmbeddingAssetAsync(HttpContext context, CorporateHumanSessionAuthority authority,
        CorporateNamedOperatorEmbeddingActions embedding)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!authority.ObserveOwnerTransportScope(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        object? request = await ReadExactAsync(context.Request, context.RequestAborted, embeddingCheck: true);
        if (!authority.ObserveOwnerTransportScope(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (request is not CorporateNamedEmbeddingAssetRequest check) return Results.BadRequest();

        var outcome = embedding.Run(context, check);
        return authority.ObserveOwnerTransportScope(context)
            ? Results.Ok(outcome) : Results.StatusCode(StatusCodes.Status403Forbidden);
    }

    private static IResult Reply(string state, string? capability = null) =>
        Results.Ok(new CorporateNamedHumanSignIn(state, capability));

    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true
    };

    private static async Task<object?> ReadExactAsync(HttpRequest request, CancellationToken ct, bool ownAccess = false, bool embeddingCheck = false)
    {
        int limit = embeddingCheck ? CorporateNamedEmbeddingAssetCheck.MaximumBytes
            : ownAccess ? CorporateNamedHumanOwnAccess.MaximumRequestBytes : CorporateNamedHumanSignIn.MaximumRequestBytes;
        if (!request.HasJsonContentType() || request.ContentLength > limit) return null;
        byte[] buffer = new byte[limit + 1];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            int length = 0;
            while (length < buffer.Length)
            {
                int read = await request.Body.ReadAsync(buffer.AsMemory(length), timeout.Token);
                if (read == 0) break;
                length += read;
            }
            if (length == buffer.Length) return null;
            using var json = JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { MaxDepth = 2 });
            if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
            if (embeddingCheck)
            {
                var check = json.RootElement.Deserialize<CorporateNamedEmbeddingAssetRequest>(Wire);
                return check is not null && CorporateNamedHumanSignIn.IsCapability(check.Capability)
                    && (check.Review is null || CorporateNamedAccountSetup.IsReview(check.Review)) ? check : null;
            }
            if (ownAccess)
            {
                var requestForSelf = json.RootElement.Deserialize<CorporateNamedHumanOwnAccessRequest>(Wire);
                return CorporateNamedHumanSignIn.IsCapability(requestForSelf?.Capability) ? requestForSelf : null;
            }
            if (json.RootElement.TryGetProperty("action", out _))
            {
                var command = json.RootElement.Deserialize<CorporateNamedHumanSessionRequest>(Wire);
                return command?.Action is CorporateNamedHumanSignIn.Status or CorporateNamedHumanSignIn.End
                    && CorporateNamedHumanSignIn.IsCapability(command.Capability) ? command : null;
            }
            var begin = json.RootElement.Deserialize<CorporateNamedHumanSignInRequest>(Wire);
            return begin is not null && CorporateNamedAccountSetup.IsReview(begin.Selection)
                && CorporateNamedAccountReview.IsDisplayNameSafe(begin.DisplayName)
                && begin.Password is { Length: >= 15 and <= 128 } ? begin : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }
}
