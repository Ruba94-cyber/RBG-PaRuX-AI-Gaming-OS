using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming;

/// <summary>Local desktop-owner boundary for cross-game AI asset mod workspaces.</summary>
public static class GameAssetModEndpoints
{
    public static void MapGameAssetModEndpoints(this WebApplication app)
    {
        app.MapGameModDropInCardInventory();
        app.MapGet("/api/v1/gaming/mods/drop-in", (GameModDropInService service) =>
        {
            try { return Results.Ok(service.List()) as IResult; }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            { return Results.Problem("PaRuX mod installation receipts cannot be read safely."); }
        }).RequireDesktopOwner();

        app.MapPost("/api/v1/gaming/mods/drop-in/preview", (
            GameModDropInPreviewRequest request, GameModDropInService service) =>
        {
            try { return Results.Ok(service.Preview(request)) as IResult; }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or
                UnauthorizedAccessException or InvalidDataException or JsonException or System.Security.SecurityException)
            { return MapPreviewFailure(ex); }
        }).RequireDesktopOwner().WithMetadata(new RequestSizeLimitAttribute(16_384));

        app.MapPost("/api/v1/gaming/mods/drop-in/install", (
            GameModDropInInstallRequest request, GameModDropInService service) =>
        {
            try { return Results.Ok(service.Install(request)) as IResult; }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or
                UnauthorizedAccessException or InvalidDataException or JsonException or System.Security.SecurityException)
            { return MapInstallFailure(ex); }
        }).RequireDesktopOwner().WithMetadata(new RequestSizeLimitAttribute(16_384));

        app.MapPost("/api/v1/gaming/mods/drop-in/stage-backup", (
            GameModDropInArchiveRequest request, GameModDropInService service) =>
        {
            // This action stages a verified backup only. It never detaches
            // the installed ZIP from the game or restores archived bytes.
            try { return Results.Ok(service.StageDisable(request)) as IResult; }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or
                UnauthorizedAccessException or InvalidDataException or JsonException or KeyNotFoundException or
                FormatException or NotSupportedException or System.Security.SecurityException)
            { return MapArchiveFailure(ex); }
        }).RequireDesktopOwner().WithMetadata(new RequestSizeLimitAttribute(8_192));

        app.MapPost("/api/v1/gaming/mods/drop-in/preview-detach", (
            GameModDropInDetachPreviewRequest request, GameModDropInService service, HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            try { return Results.Ok(service.PreviewDetach(request)) as IResult; }
            catch (ArgumentException) { return Results.BadRequest(new { error = "Choose a valid mod receipt and reviewed installed ZIP digest." }); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or
                InvalidDataException or JsonException or FormatException or NotSupportedException or System.Security.SecurityException)
            { return Results.Conflict(new { error = "The installed ZIP and separate backup could not both be verified for detach review. No files were changed." }); }
        }).RequireDesktopOwner().WithMetadata(new RequestSizeLimitAttribute(8_192));

        app.MapPost("/api/v1/gaming/mods/drop-in/restore-backup", (
            GameModDropInRestoreRequest request, GameModDropInService service) =>
        {
            try { return Results.Ok(service.RestoreBackup(request)) as IResult; }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or
                UnauthorizedAccessException or InvalidDataException or JsonException or KeyNotFoundException or
                FormatException or NotSupportedException or System.Security.SecurityException)
            { return MapArchiveFailure(ex, restore: true); }
        }).RequireDesktopOwner().WithMetadata(new RequestSizeLimitAttribute(8_192));

        app.MapPost("/api/v1/gaming/mods/drop-in/remove", (
            GameModDropInRemoveRequest request, GameModDropInService service) =>
        {
            try { return service.Remove(request) ? Results.NoContent() : Results.NotFound() as IResult; }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or
                UnauthorizedAccessException or InvalidDataException)
            { return MapRemoveFailure(ex); }
        }).RequireDesktopOwner().WithMetadata(new RequestSizeLimitAttribute(8_192));

        app.MapGet("/api/v1/gaming/mods/adapters",
            () => Results.Ok(GameAssetModService.Adapters()) as IResult)
            .RequireDesktopOwner();

        app.MapGet("/api/v1/gaming/mods/assets/drafts",
            (GameAssetModService service) => Results.Ok(service.ListDrafts()) as IResult)
            .RequireDesktopOwner();

        app.MapPost("/api/v1/gaming/mods/assets/generate", async (
            GameAssetModDraftRequest request, GameAssetModService service,
            LocalRuntimeService runtime, CancellationToken ct) =>
        {
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                    ct, runtime.GamingCancellationToken);
                return Results.Ok(await service.GenerateDraftAsync(request, linked.Token)) as IResult;
            }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (OperationCanceledException) { return Results.Conflict(new { error = "AI texture generation was interrupted by Gaming Mode or cancellation." }); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or
                UnauthorizedAccessException or TimeoutException or PlatformNotSupportedException)
            { return Results.Problem("Could not generate a safe local game texture draft. No game files were changed."); }
        }).RequireDesktopOwner().WithMetadata(new RequestSizeLimitAttribute(3_000_000));

        app.MapPost("/api/v1/gaming/mods/assets/export", (
            GameAssetModExportRequest request, GameAssetModService service) =>
        {
            try { return Results.Ok(service.Export(request)) as IResult; }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                InvalidDataException or System.Security.SecurityException)
            { return Results.Problem("Could not safely create the asset ZIP; no user-managed game files were changed."); }
        }).RequireDesktopOwner().WithMetadata(new RequestSizeLimitAttribute(16384));
    }

    /// <summary>
    /// A package PaRuX refuses to place (corrupt, tampered, traversal, oversized, wrong digest) is a client
    /// error, not a server fault: it answers 400 with the honest reason. Only genuine I/O faults stay 500.
    /// </summary>
    internal static IResult MapInstallFailure(Exception ex) => ex switch
    {
        ArgumentException => Results.BadRequest(new { error = ex.Message }),
        InvalidOperationException => Results.Conflict(new { error = ex.Message }),
        InvalidDataException or JsonException => Results.BadRequest(new { error = ex.Message }),
        _ => Results.Problem("Could not safely place the mod ZIP. An interrupted receipt may require cleanup.")
    };

    internal static IResult MapPreviewFailure(Exception ex) => ex switch
    {
        ArgumentException => Results.BadRequest(new { error = ex.Message }),
        InvalidOperationException => Results.Conflict(new { error = ex.Message }),
        InvalidDataException or JsonException => Results.BadRequest(new { error = ex.Message }),
        _ => Results.Problem("PaRuX could not safely read the reviewed mod export.")
    };

    internal static IResult MapArchiveFailure(Exception ex, bool restore = false) => ex switch
    {
        ArgumentException => Results.BadRequest(new { error = ex.Message }),
        InvalidOperationException => Results.Conflict(new { error = ex.Message }),
        InvalidDataException or JsonException or KeyNotFoundException or FormatException or NotSupportedException
            => Results.BadRequest(new { error = restore
                ? "PaRuX could not verify the archived ZIP package for restore."
                : "PaRuX could not verify the installed ZIP package for backup." }),
        _ => Results.Problem(restore
            ? "PaRuX could not safely restore the backup. Review the installed mod receipt and recovery files."
            : "PaRuX could not safely stage the backup. Check the installed mod receipt for recovery.")
    };

    /// <summary>A ZIP held open by another program is a retryable conflict, never a 500; the file stays.</summary>
    internal static IResult MapRemoveFailure(Exception ex) => ex switch
    {
        ArgumentException => Results.BadRequest(new { error = ex.Message }),
        InvalidOperationException => Results.Conflict(new { error = ex.Message }),
        InvalidDataException => Results.Problem("PaRuX refused to remove the mod; an unsafe or modified file was retained."),
        IOException or UnauthorizedAccessException => Results.Conflict(new
        {
            error = "The mod ZIP is in use or not accessible. Close the program using it and try again; nothing was deleted."
        }),
        _ => Results.Problem("PaRuX refused to remove the mod; an unsafe or modified file was retained.")
    };
}
