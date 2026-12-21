namespace PaRuX.Server.Knowledge;

public sealed class WebSourceRequest
{
    public string Url { get; set; } = string.Empty;
    /// <summary>"page" (just this address) or "crawl" (pages of the same site below this address).</summary>
    public string Mode { get; set; } = "page";
    public int? MaxPages { get; set; }
    public int? MaxDepth { get; set; }
}

/// <summary>An "Add source" request for GitHub / YouTube / Confluence. The token is accepted here only and is stored encrypted; it is never returned.</summary>
public sealed class ConnectorSourceRequest
{
    public string Kind { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public string? Ref { get; set; }
    public string? Path { get; set; }
    public string? Language { get; set; }
    public string? Email { get; set; }
    public string? Token { get; set; }
    public bool IncludeChildren { get; set; }
}

public sealed class WatchFolderRequest
{
    public bool Enabled { get; set; }
    /// <summary>True only after the person confirmed a broad or risky folder (whole drive, profile, application data).</summary>
    public bool ConsentBroad { get; set; }
}

/// <summary>Desktop-owner routes for websites and watched folders as Local Knowledge sources.</summary>
public static class KnowledgeWebWatchEndpoints
{
    public static void MapKnowledgeWebWatchEndpoints(this WebApplication app)
    {
        app.MapGet("/api/v1/knowledge/web-sources", (WebKnowledgeSources web) => Results.Ok(web.List())).RequireDesktopOwner();

        app.MapPost("/api/v1/knowledge/web-sources", (WebSourceRequest request, WebKnowledgeSources web) =>
        {
            if (request is null) return Results.BadRequest(new { error = "A request body is required." });
            try { return Results.Accepted(value: web.Begin(request.Url, request.Mode, request.MaxPages, request.MaxDepth)); }
            catch (OfflineBlockedException ex) { return Results.Json(new { error = ex.Message, code = "offline_blocked" }, statusCode: StatusCodes.Status403Forbidden); }
            catch (UnavailableDuringGamingException ex) { return GamingHardOff.Conflict(ex); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message, code = "invalid_address" }); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { return Results.Problem("The web page folder could not be prepared."); }
        }).RequireDesktopOwner();

        app.MapPost("/api/v1/knowledge/connectors", (ConnectorSourceRequest request, WebKnowledgeSources web) =>
        {
            if (request is null) return Results.BadRequest(new { error = "A request body is required." });
            try { return Results.Accepted(value: web.BeginConnector(request.Kind, request.Target, request.Ref, request.Path, request.Language, request.Email, request.Token, request.IncludeChildren)); }
            catch (InternetDisabledException ex) { return Results.Json(new { error = ex.Message, code = "internet_off" }, statusCode: StatusCodes.Status403Forbidden); }
            catch (OfflineBlockedException ex) { return Results.Json(new { error = ex.Message, code = "offline_blocked" }, statusCode: StatusCodes.Status403Forbidden); }
            catch (UnavailableDuringGamingException ex) { return GamingHardOff.Conflict(ex); }
            catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message, code = "invalid_target" }); }
            catch (InvalidOperationException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { return Results.Problem("The source folder could not be prepared."); }
        }).RequireDesktopOwner();

        app.MapPost("/api/v1/knowledge/web-sources/{id}/resync", (string id, WebKnowledgeSources web) =>
        {
            try { return web.Resync(id) is { } info ? Results.Accepted(value: info) : Results.NotFound(new { error = "Web source not found." }); }
            catch (KnowledgeIndexBusyException)
            { return Results.Conflict(new { error = KnowledgeIndexBusyException.UserMessage, code = "knowledge_index_busy" }); }
            catch (InternetDisabledException ex) { return Results.Json(new { error = ex.Message, code = "internet_off" }, statusCode: StatusCodes.Status403Forbidden); }
            catch (OfflineBlockedException ex) { return Results.Json(new { error = ex.Message, code = "offline_blocked" }, statusCode: StatusCodes.Status403Forbidden); }
            catch (UnavailableDuringGamingException ex) { return GamingHardOff.Conflict(ex); }
        }).RequireDesktopOwner();

        app.MapDelete("/api/v1/knowledge/web-sources/{id}", (string id, WebKnowledgeSources web, KnowledgeFolderWatcher watcher, WatchedFolderStore watched) =>
        {
            return KnowledgeSourceRemovalResponses.Run(() =>
            {
                if (!web.Remove(id)) return Results.NotFound(new { error = "Web source not found." });
                watcher.Unwatch(id);
                watched.ForgetRemovedSource(id);
                return Results.NoContent();
            });
        }).RequireDesktopOwner();

        app.MapGet("/api/v1/knowledge/watched", (WatchedFolderStore watched) => ReadWatchSettings(() =>
            Results.Ok(watched.Get().OrderBy(i => i, StringComparer.Ordinal)))).RequireDesktopOwner();

        // Preserve the saved-preferences endpoint for older desktop clients.
        app.MapGet("/api/v1/knowledge/watched/status", (WatchedFolderStore watched, KnowledgeFolderWatcher watcher) =>
            ReadWatchSettings(() => Results.Ok(watcher.SnapshotConfiguredStatus(watched.Get())))).RequireDesktopOwner();

        app.MapPost("/api/v1/knowledge/sources/{id}/watch", (string id, WatchFolderRequest request, RagStore rag,
            KnowledgeFolderWatcher watcher, WatchedFolderStore watched) => ReadWatchSettings(() =>
        {
            if (request is null) return Results.BadRequest();
            PaRuX.Contracts.RagSourceDto? source = rag.ListSources().FirstOrDefault(s => s.Id == id);
            if (source == null) return Results.NotFound(new { error = "RAG source not found" });
            SensitiveVerdict refusal = SensitiveVerdict.Allowed;
            if (!watched.Apply(id, request.Enabled, () => watcher.IsWatching(id),
                () => watcher.WatchRegistered(rag, source, request.ConsentBroad, out refusal), () => watcher.Unwatch(id)))
            {
                if (refusal == SensitiveVerdict.NeedsConsent)
                    return Results.Json(new { error = "This folder is broad or holds application data. Confirm to keep it up to date.", code = "consent_required" },
                        statusCode: StatusCodes.Status409Conflict);
                return Results.Json(new { error = "This folder cannot be watched (missing, private application data or credentials).", code = "watch_refused" },
                    statusCode: StatusCodes.Status403Forbidden);
            }
            return Results.Ok(new { watching = watcher.IsWatching(id) });
        })).RequireDesktopOwner();
    }

    private static IResult ReadWatchSettings(Func<IResult> action)
    {
        try { return action(); }
        catch (WatchedFolderSettingsUnavailableException ex)
        {
            return Results.Json(new { error = ex.Message, code = "watch_settings_unavailable" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>Re-creates the watchers the person turned on, once at start.</summary>
    public static (int restored, int unavailable, bool settingsUnavailable) RestoreWatchers(RagStore rag, KnowledgeFolderWatcher watcher, WatchedFolderStore watched)
    {
        IReadOnlySet<string> ids;
        try { ids = watched.Get(); }
        catch (WatchedFolderSettingsUnavailableException) { return (0, 0, true); }
        if (ids.Count == 0) return (0, 0, false);
        var (restored, unavailable) = watcher.RestoreConfigured(rag.ListSources(), ids, rag);
        return (restored, unavailable, false);
    }
}
