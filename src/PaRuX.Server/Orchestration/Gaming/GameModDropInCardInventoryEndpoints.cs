using System.Security;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming;

internal static class GameModDropInCardInventoryEndpoints
{
    internal const string Route = "/api/v1/gaming/library/{gameId}/mods/drop-in";

    internal static void MapGameModDropInCardInventory(this WebApplication app)
    {
        app.MapGet(Route, (string gameId, ManualGameLibrary library, GameModDropInService service,
            HttpResponse response, CancellationToken ct) =>
        {
            response.Headers.CacheControl = "no-store";
            if (!GameModDropInService.ValidCardGameId(gameId))
                return Results.BadRequest(new { error = "Choose a valid saved library game." }) as IResult;
            try
            {
                var observed = service.ObserveGameCard(gameId, library, ct);
                return observed == null ? Results.NotFound() : Results.Ok(observed);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
                ArgumentException or InvalidDataException or JsonException or NotSupportedException or SecurityException)
            {
                return Results.Ok(new GameModDropInCardInventoryDto("unknown", []));
            }
        }).RequireDesktopOwner();
    }
}
