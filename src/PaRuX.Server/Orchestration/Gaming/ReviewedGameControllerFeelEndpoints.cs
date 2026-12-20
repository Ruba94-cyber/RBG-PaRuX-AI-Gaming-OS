using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using PaRuX.Contracts;
using System.Text.Json;

namespace PaRuX.Server.Orchestration.Gaming;

internal sealed class ReviewedGameControllerFeelEndpoints(TimeProvider clock)
{
    internal const string Route = "/api/v1/gaming/library/{id}/controller-feel";
    private const int MaximumEditBytes = 1024;
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 3
    };
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private readonly object _gate = new();
    private Review? _current;

    private sealed class Review(string nonce, long issued, ManualGameDto game, string titleKey, long generation)
    {
        internal string Nonce { get; } = nonce;
        internal long Issued { get; } = issued;
        internal ManualGameDto Game { get; } = game;
        internal string TitleKey { get; } = titleKey;
        internal long Generation { get; } = generation;
    }

    internal static void Map(WebApplication app)
    {
        var session = new ReviewedGameControllerFeelEndpoints(TimeProvider.System);
        app.MapGet(Route, (HttpContext context, string id, ManualGameLibrary library, GameControllerProfileStore store) =>
            session.Read(context, id, library, store)).RequireDesktopOwner();
        app.MapPatch(Route, (HttpContext context, string id, ManualGameLibrary library, GameControllerProfileStore store) =>
            session.ReadAndApplyAsync(context, id, library, store))
            .RequireDesktopOwner().WithMetadata(new RequestSizeLimitAttribute(MaximumEditBytes));
    }

    internal IResult Read(HttpContext context, string id, ManualGameLibrary library, GameControllerProfileStore store)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!IsOwner(context)) return Denied();
        if (!ManualGameHdrPreferencePolicy.ValidManualGameKey(id)) return Results.BadRequest();
        try
        {
            lock (_gate)
            {
                _current = null;
                return library.WithUniqueControllerFeelGame<IResult>(id, editing: false, (game, key) =>
                {
                    if (!ReviewedGameControllerFeel.ValidGameName(game.Name)) return Results.NotFound();
                    if (!store.TryReadReviewed(key, out long generation, out var own)) return Unavailable();
                    if (!IsOwner(context)) return Denied();
                    string nonce = Guid.NewGuid().ToString("N");
                    _current = new(nonce, clock.GetTimestamp(), game, key, generation);
                    return Results.Ok(new ReviewedGameControllerFeel(id, game.Name, nonce, own));
                }) ?? Results.NotFound();
            }
        }
        catch (Exception ex) when (StorageUnconfirmed(ex)) { return Unavailable(); }
    }

    private async Task<IResult> ReadAndApplyAsync(HttpContext context, string id,
        ManualGameLibrary library, GameControllerProfileStore store)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!IsOwner(context)) return Denied();
        if (!context.Request.HasJsonContentType() || context.Request.ContentLength is > MaximumEditBytes or 0)
            return Results.BadRequest();

        var bytes = new byte[MaximumEditBytes + 1];
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        ReviewedGameControllerFeelEdit? edit;
        try
        {
            int length = 0;
            while (length < bytes.Length)
            {
                int read = await context.Request.Body.ReadAsync(bytes.AsMemory(length), budget.Token);
                if (read == 0) break;
                length += read;
            }
            if (length == bytes.Length || !IsOwner(context)) return !IsOwner(context) ? Denied() : Results.BadRequest();
            edit = JsonSerializer.Deserialize<ReviewedGameControllerFeelEdit>(bytes.AsSpan(0, length), Wire);
        }
        catch (Exception ex) when (ex is IOException or JsonException or OperationCanceledException or InvalidOperationException)
        { return !IsOwner(context) ? Denied() : Results.BadRequest(); }
        return Apply(context, id, edit, library, store);
    }

    internal IResult Apply(HttpContext context, string id, ReviewedGameControllerFeelEdit? edit,
        ManualGameLibrary library, GameControllerProfileStore store)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!IsOwner(context)) return Denied();
        if (!ManualGameHdrPreferencePolicy.ValidManualGameKey(id) || edit?.IsValid() != true) return Results.BadRequest();
        try
        {
            lock (_gate)
            {
                if (!IsOwner(context)) return Denied();
                if (_current is not { } current || current.Nonce != edit.Review || current.Game.Id != id)
                    return Results.Conflict();

                // Consume before any I/O and never let failed or conflicting writes reuse consent.
                _current = null;
                if (!Fresh(current)) return Results.Conflict();
                bool StillCurrent() => IsOwner(context) && Fresh(current) && library.IsOrdinaryControllerLibrary();
                return library.WithUniqueControllerFeelGame<IResult>(id, editing: true, (game, key) =>
                {
                    if (game != current.Game || key != current.TitleKey || !StillCurrent()) return Results.Conflict();
                    return store.ApplyReviewed(key, current.Generation, edit, StillCurrent, out var applied) switch
                    {
                        GameControllerProfileStore.ReviewedEdit.Applied => Results.Ok(new ReviewedGameControllerFeel(id, game.Name, edit.Review, applied)),
                        GameControllerProfileStore.ReviewedEdit.Changed => Results.Conflict(),
                        GameControllerProfileStore.ReviewedEdit.Invalid => Results.BadRequest(),
                        _ => Unavailable()
                    };
                }) ?? Results.Conflict();
            }
        }
        catch (Exception ex) when (StorageUnconfirmed(ex)) { return Unavailable(); }
    }

    private bool Fresh(Review review)
    {
        long now = clock.GetTimestamp();
        return now >= review.Issued && clock.GetElapsedTime(review.Issued, now) < Lifetime;
    }

    private static bool IsOwner(HttpContext context) => DesktopOwnerRouteExtensions.IsDesktopOwner(context)
        && !context.RequestAborted.IsCancellationRequested;
    private static IResult Denied() => Results.StatusCode(StatusCodes.Status403Forbidden);
    private static IResult Unavailable() => Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    private static bool StorageUnconfirmed(Exception ex) => ex is IOException or UnauthorizedAccessException
        or InvalidDataException or System.Text.Json.JsonException or System.Security.SecurityException;
}
