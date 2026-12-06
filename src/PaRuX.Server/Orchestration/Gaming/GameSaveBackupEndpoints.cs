using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming;

public sealed record SetEmulatorSaveFolderRequest(string Folder, bool Confirm = false);
public sealed record BackupEmulatorSaveFolderRequest(string Folder, bool Confirm = false);

/// <summary>Authenticated local-only, explicitly requested save backup operations.</summary>
public static class GameSaveBackupEndpoints
{
    public static void MapGameSaveBackupEndpoints(this WebApplication app)
    {
        MapEmulatorSaveFolders(app);

        app.MapGet("/api/v1/gaming/save-backups", (GameSaveBackupService backup) =>
        {
            try { return Results.Ok(backup.List()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            { return Results.Problem("Save backup inventory is unavailable."); }
        }).RequireDesktopOwner();

        // Read-only: existing folders that probably hold this game's saves. The person still picks the folder.
        app.MapPost("/api/v1/gaming/save-hints", (GameSaveHintRequest request, GameSaveBackupService backup) =>
        {
            if (request is null) return Results.BadRequest();
            try { return Results.Ok(backup.Hints(request)); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { return Results.Problem("Save folder hints are unavailable."); }
        }).RequireDesktopOwner();

        app.MapPost("/api/v1/gaming/save-backups", async (
            GameSaveBackupRequest request, GameSaveBackupService backup, Playnite.PlayniteSessionService playnite, CancellationToken ct) =>
        {
            try { return Results.Ok(await backup.CreateWithSessionGuardAsync(request, () => playnite.GameRunning, ct)); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { return Results.Conflict(new { error = "Gaming or an observed game session interrupted the save backup." }); }
            catch (OperationCanceledException)
            { return Results.StatusCode(499); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            { return Results.BadRequest(new { error = ex.Message }); }
            catch (InvalidOperationException ex)
            { return Results.Conflict(new { error = ex.Message }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { return Results.Problem("The backup could not be written."); }
        }).RequireDesktopOwner();

        app.MapGet("/api/v1/gaming/save-backups/sync", (GameSaveBackupService backup) => Results.Ok(backup.SyncStatus())).RequireDesktopOwner();

        app.MapPut("/api/v1/gaming/save-backups/sync", (GameSaveSyncFolderRequest request, GameSaveBackupService backup) =>
        {
            if (request is null) return Results.BadRequest();
            try { return Results.Ok(backup.SetSyncFolder(request.Folder)); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException) { return Results.BadRequest(new { error = ex.Message }); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Results.Problem("The sync folder could not be saved."); }
        }).RequireDesktopOwner();

        // Side-by-side metadata of games whose backups diverged between this PC and the mirror, plus the choices already made.
        app.MapGet("/api/v1/gaming/save-backups/sync/conflicts", (GameSaveBackupService backup) =>
        {
            try { return Results.Ok(backup.SyncConflicts()); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Results.Problem("The conflicts could not be read."); }
        }).RequireDesktopOwner();

        app.MapPost("/api/v1/gaming/save-backups/sync/resolve", (GameSaveConflictChoiceRequest request, GameSaveBackupService backup) =>
        {
            if (request is null) return Results.BadRequest();
            try { return Results.Ok(backup.ResolveConflict(request.Label, request.Choice, request.ReviewRevision)); }
            catch (GameSaveBackupService.StaleSaveConflictException ex)
            { return Results.Conflict(new { code = "save_conflict_review_required", error = ex.Message }); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Results.Problem("The choice could not be saved."); }
        }).RequireDesktopOwner();

        app.MapPost("/api/v1/gaming/save-backups/sync", async (
            GameSaveBackupService backup, Playnite.PlayniteSessionService playnite, CancellationToken ct) =>
        {
            try { return Results.Ok(await backup.SyncWithSessionGuardAsync(ct, () => playnite.GameRunning)); }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException) { return Results.BadRequest(new { error = ex.Message }); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Results.Problem("The sync could not be completed."); }
        }).RequireDesktopOwner();

        app.MapPost("/api/v1/gaming/save-backups/{id}/verify", async (
            string id, GameSaveBackupService backup, CancellationToken ct) =>
        {
            try { return Results.Ok(await backup.VerifyAsync(id, ct)); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            { return Results.StatusCode(499); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            { return Results.Problem("The backup verification could not be completed."); }
        }).RequireDesktopOwner();

        // Dry run: verifies the backup and lists what a restore would create/overwrite. Writes nothing.
        app.MapPost("/api/v1/gaming/save-backups/{id}/restore-plan", async (
            string id, GameSaveRestoreRequest request, GameSaveBackupService backup, CancellationToken ct) =>
        {
            if (request is null) return Results.BadRequest();
            try { return Results.Ok(await backup.PlanRestoreAsync(id, request.TargetFolder, ct)); }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            { return Results.Problem("The restore preview could not be completed."); }
        }).RequireDesktopOwner();

        // Confirmed restore: automatic pre-restore backup, SHA-256 verified staging, post-restore verification.
        app.MapPost("/api/v1/gaming/save-backups/{id}/restore", async (
            string id, GameSaveRestoreRequest request, GameSaveBackupService backup,
            PaRuX.Server.Orchestration.Gaming.Playnite.PlayniteSessionService playnite, CancellationToken ct) =>
        {
            if (request is null) return Results.BadRequest();
            if (GameFileMutationPolicy.Refusal(false, playnite.GameRunning) is { } refused)
                return Results.Conflict(new GameSaveRestoreResultDto(id, false, refused + " Nothing was changed.", 0, null));
            try { return Results.Ok(await backup.ApplyReviewedRestoreAsync(id, request, ct, () => playnite.GameRunning)); }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            { return Results.Problem("The restore could not be completed."); }
        }).RequireDesktopOwner();
    }
    internal static void MapEmulatorSaveFolders(WebApplication app)
    {
        const string route = "/api/v1/gaming/emulators/library/{id}/save-folder";
        app.MapGet(route, (string id, ManualGameLibrary library) =>
        {
            try
            {
                var current = library.GetEmulatorSaveFolder(id);
                return current.Found ? Results.Ok(new { folder = current.Folder }) : Results.NotFound() as IResult;
            }
            catch (Exception ex) when (IsSaveFolderError(ex)) { return SaveFolderError(ex); }
        }).RequireDesktopOwner();
        app.MapPut(route, (string id, SetEmulatorSaveFolderRequest request, ManualGameLibrary library,
            GameSaveBackupService backup) =>
        {
            if (!request.Confirm || string.IsNullOrWhiteSpace(request.Folder))
                return Results.BadRequest(new { error = "Explicitly confirm the selected emulator save folder." }) as IResult;
            try
            {
                return library.SetEmulatorSaveFolder(id, request.Folder, backup)
                    ? Results.NoContent() : Results.NotFound() as IResult;
            }
            catch (Exception ex) when (IsSaveFolderError(ex)) { return SaveFolderError(ex); }
        }).RequireDesktopOwner().WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(8_192));
        app.MapDelete(route, (string id, ManualGameLibrary library, GameSaveBackupService backup) =>
        {
            // Clear metadata only; never remove a folder, save, or backup.
            try
            {
                return library.SetEmulatorSaveFolder(id, null, backup)
                    ? Results.NoContent() : Results.NotFound() as IResult;
            }
            catch (Exception ex) when (IsSaveFolderError(ex)) { return SaveFolderError(ex); }
        }).RequireDesktopOwner();
        app.MapPost(route + "/backup", async (string id, BackupEmulatorSaveFolderRequest request,
            ManualGameLibrary library, GameSaveBackupService backup, Playnite.PlayniteSessionService playnite,
            CancellationToken ct) =>
        {
            if (!request.Confirm || string.IsNullOrWhiteSpace(request.Folder) || request.Folder.Length > 1024 ||
                request.Folder.Any(char.IsControl))
                return Results.BadRequest(new { error = "Explicitly confirm the reviewed emulator save folder." }) as IResult;
            try
            {
                ct.ThrowIfCancellationRequested();
                var admission = library.AdmitEmulatorSaveBackup(id, request.Folder);
                if (admission is not { } reviewed) return Results.NotFound();
                return Results.Ok(await backup.CreateReviewedEmulatorBackupAsync(id, reviewed.Folder,
                    reviewed.Label, () => playnite.GameRunning, ct));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { return Results.Conflict(new { error = "Gaming interrupted the save backup." }); }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
            catch (Exception ex) when (IsSaveFolderError(ex))
            {
                return ex switch
                {
                    InvalidDataException or ArgumentException => Results.BadRequest(new { error = "The selected save folder or its contents are not eligible for local backup." }),
                    InvalidOperationException => Results.Conflict(new { error = ex.Message }),
                    _ => Results.Problem("PaRuX could not create the local save backup.")
                };
            }
        }).RequireDesktopOwner().WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(8_192));
        app.MapGet(route + "/backups", async (string id, string? after, ManualGameLibrary library,
            GameSaveBackupService backup, Playnite.PlayniteSessionService playnite, CancellationToken ct) =>
        {
            try
            {
                if (!library.GetEmulatorSaveFolder(id).Found) return Results.NotFound() as IResult;
                return Results.Ok(await backup.ListVerifiedEmulatorBackupsAsync(id, after, () => playnite.GameRunning, ct));
            }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
            catch (Exception ex) when (IsSaveFolderError(ex))
            {
                return ex switch
                {
                    InvalidDataException or ArgumentException => Results.BadRequest(new { error = "Invalid emulator game or backup cursor." }),
                    InvalidOperationException => Results.Conflict(new { error = ex.Message }),
                    _ => Results.Problem("PaRuX could not verify the local emulator save backups.")
                };
            }
        }).RequireDesktopOwner();
        app.MapPost(route + "/backups/{backupId}/restore-plan", async (string id, string backupId,
            PreviewEmulatorSaveRestoreDto request, ManualGameLibrary library, GameSaveBackupService backup,
            Playnite.PlayniteSessionService playnite, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Folder) || request.Folder.Length > 1024 || request.Folder.Any(char.IsControl))
                return Results.BadRequest(new { error = "Use the currently selected emulator save folder." }) as IResult;
            try
            {
                var admitted = library.AdmitEmulatorSaveBackup(id, request.Folder);
                if (admitted is null) return Results.NotFound();
                var plan = await backup.PlanScopedEmulatorRestoreAsync(id, backupId, request.ArchiveSha256,
                    admitted.Value.Folder, () => playnite.GameRunning, ct);
                if (plan is null) return Results.NotFound();
                // Refuse a result for a folder that changed during verification.
                if (library.AdmitEmulatorSaveBackup(id, admitted.Value.Folder) is null) return Results.NotFound();
                return plan.Ok ? Results.Ok(plan) : Results.Conflict(plan);
            }
            catch (OperationCanceledException) { return Results.StatusCode(499); }
            catch (Exception ex) when (IsSaveFolderError(ex))
            {
                return ex switch
                {
                    InvalidDataException or ArgumentException => Results.BadRequest(new { error = "Invalid archive, checksum, or selected destination." }),
                    InvalidOperationException => Results.Conflict(new { error = ex.Message }),
                    _ => Results.Problem("PaRuX could not preview this local emulator save restore.")
                };
            }
        }).RequireDesktopOwner().WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(8_192));
    }

    private static bool IsSaveFolderError(Exception ex) =>
        ex is ArgumentException or InvalidOperationException or InvalidDataException or IOException
            or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.SecurityException;

    private static IResult SaveFolderError(Exception ex) => ex switch
    {
        InvalidDataException or ArgumentException => Results.BadRequest(new { error = ex.Message }),
        InvalidOperationException => Results.Conflict(new { error = ex.Message }),
        _ => Results.Problem("PaRuX could not read or update the selected emulator save folder.")
    };
}
