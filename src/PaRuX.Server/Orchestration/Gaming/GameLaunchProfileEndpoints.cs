using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using PaRuX.Contracts;
using System.Security.Cryptography;
using System.Text.Json;

namespace PaRuX.Server.Orchestration.Gaming;

public static class GameLaunchProfileEndpoints
{
    internal const string ManualHdrRoute = "/api/v1/gaming/library/{id}/hdr-preference";
    private static readonly byte[] HdrRevisionKey = RandomNumberGenerator.GetBytes(32);

    public static void MapGameLaunchProfileEndpoints(this WebApplication app)
    {
        ReviewedGameControllerFeelEndpoints.Map(app);
        app.MapGet(ManualHdrRoute, (string id, ManualGameLibrary library, GameLaunchProfileStore store, HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            if (!ManualGameHdrPreferencePolicy.ValidManualGameKey(id)) return Results.BadRequest() as IResult;
            try
            {
                var matches = library.List().Where(game => string.Equals(game.Id, id, StringComparison.Ordinal)).Take(2).ToArray();
                if (matches.Length != 1 || !ManualGameHdrPreferencePolicy.CanEdit(matches[0])) return Results.NotFound();
                if (!store.TryReadHdrMode(id, out string mode)) return ManualHdrUnavailable();
                return Results.Ok(new ManualGameHdrPreferenceDto(id, ManualHdrRevision(matches[0]), mode));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                JsonException or System.Security.SecurityException) { return ManualHdrUnavailable(); }
        }).RequireDesktopOwner();

        app.MapPatch(ManualHdrRoute, (string id, SetManualGameHdrPreferenceRequest request,
            ManualGameLibrary library, GameLaunchProfileStore store, HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            if (request is null || !ManualGameHdrPreferencePolicy.ValidManualGameKey(id) ||
                !ManualGameHdrPreferencePolicy.ValidRevision(request.Revision) ||
                !ManualGameHdrPreferencePolicy.ValidMode(request.ExpectedMode) ||
                !ManualGameHdrPreferencePolicy.ValidMode(request.HdrMode)) return Results.BadRequest() as IResult;
            try
            {
                return library.WithNativeGameForHdrEdit<IResult>(id, game =>
                {
                    string revision = ManualHdrRevision(game);
                    if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(revision),
                        Convert.FromHexString(request.Revision)))
                        return Results.Conflict(new { error = "The selected game changed; reopen its HDR preference." });
                    return store.CompareAndSetHdrMode(id, request.ExpectedMode, request.HdrMode) switch
                    {
                        GameLaunchProfileStore.HdrEdit.Updated => Results.Ok(new ManualGameHdrPreferenceDto(id, revision, request.HdrMode)),
                        GameLaunchProfileStore.HdrEdit.Stale => Results.Conflict(new { error = "The saved HDR preference changed; reopen it." }),
                        _ => ManualHdrUnavailable()
                    };
                }) ?? Results.NotFound();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                JsonException or System.Security.SecurityException) { return ManualHdrUnavailable(); }
        }).RequireDesktopOwner().WithMetadata(new RequestSizeLimitAttribute(2048));

        app.MapGet("/api/v1/gaming/titles/{key}/launch-profile", (string key, GameLaunchProfileStore store) =>
        {
            if (!GameTitleEndpoints.ValidTitleKey(key)) return Results.BadRequest() as IResult;
            // No saved profile = defaults, so clients never special-case absence.
            return Results.Ok(store.Get(key) ?? new GameLaunchProfile());
        }).RequireDesktopOwner();

        app.MapPut("/api/v1/gaming/titles/{key}/launch-profile", (string key, GameLaunchProfile profile, GameLaunchProfileStore store) =>
        {
            if (profile is null) return Results.BadRequest() as IResult;
            string? problem = store.Save(key, profile);
            if (problem is null) return Results.Ok(store.Get(key));
            return store.LoadError is not null || problem.Contains("could not be", StringComparison.Ordinal)
                ? Results.Problem(problem) : Results.BadRequest(new { error = problem });
        }).RequireDesktopOwner();

        app.MapDelete("/api/v1/gaming/titles/{key}/launch-profile", (string key, GameLaunchProfileStore store) =>
        {
            if (!GameTitleEndpoints.ValidTitleKey(key)) return Results.BadRequest() as IResult;
            return store.Delete(key) ? Results.NoContent() : Results.NotFound();
        }).RequireDesktopOwner();
    }

    // The complete persisted entry is bound without exposing a game name or path
    // or creating a stable fingerprint across Core launches.
    private static string ManualHdrRevision(ManualGameDto game) =>
        Convert.ToHexString(HMACSHA256.HashData(HdrRevisionKey, JsonSerializer.SerializeToUtf8Bytes(game)));

    private static IResult ManualHdrUnavailable() =>
        Results.Problem("The saved HDR preference is unavailable. Nothing was changed.", statusCode: StatusCodes.Status503ServiceUnavailable);

}
