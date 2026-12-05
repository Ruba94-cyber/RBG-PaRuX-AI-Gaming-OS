using PaRuX.Contracts;

namespace PaRuX.Server.Workflow;

internal static class GoalResearchEndpoints
{
    internal static void MapGoalResearchDiscovery(this WebApplication app)
    {
        app.MapPost("/api/v1/workflows/goal-research/discover", async (GoalResearchDiscoveryRequest request,
            WebSearchService web, InternetSettingsService internet, LocalRuntimeService runtime,
            HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!internet.GetEnabled())
                return Results.Conflict(new { error = "PaRuX Internet access is off." });
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, runtime.GamingCancellationToken);
                var result = await GoalResearchDiscovery.SearchAsync(request, web.SearchAsync, linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                return internet.GetEnabled()
                    ? Results.Ok(result)
                    : Results.Conflict(new { error = "Internet was switched off during the search." });
            }
            catch (InternetAccessDisabledException)
            { return Results.Conflict(new { error = "Internet was switched off during the search." }); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { return Results.Conflict(new { error = "Gaming interrupted the search." }); }
            catch (InvalidGoalResearchRequestException ex)
            { return Results.BadRequest(new { error = ex.Message }); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
            { return Results.Json(new { error = "The configured public search service is unavailable." }, statusCode: 503); }
        }).RequireDesktopOwner();

        app.MapPost("/api/v1/workflows/goal-research/read", async (GoalResearchPageRequest request,
            WebSearchService web, InternetSettingsService internet, LocalRuntimeService runtime,
            HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!internet.GetEnabled())
                return Results.Conflict(new { error = "PaRuX Internet access is off." });
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, runtime.GamingCancellationToken);
                var page = await web.ReadApprovedGoalPageAsync(request, linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                return internet.GetEnabled()
                    ? Results.Ok(page)
                    : Results.Conflict(new { error = "Internet was switched off during the read." });
            }
            catch (InternetAccessDisabledException)
            { return Results.Conflict(new { error = "Internet was switched off during the read." }); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { return Results.Conflict(new { error = "The source read was stopped or timed out." }); }
            catch (InvalidGoalResearchRequestException ex)
            { return Results.BadRequest(new { error = ex.Message }); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or InvalidDataException)
            { return Results.Json(new { error = "The approved page could not be read as text without following redirects." }, statusCode: 503); }
        }).RequireDesktopOwner();

        app.MapPost("/api/v1/workflows/goal-research/collect", async (GoalResearchBatchRequest request,
            WebSearchService web, InternetSettingsService internet, LocalRuntimeService runtime,
            HttpContext context, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!internet.GetEnabled())
                return Results.Conflict(new { error = "PaRuX Internet access is off." });
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, runtime.GamingCancellationToken, internet.SwitchOffToken);
                linked.CancelAfter(TimeSpan.FromSeconds(90));
                var result = await GoalResearchBatch.RunAsync(request, web.SearchAsync, web.ReadApprovedGoalPageAsync, linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                return Results.Ok(result);
            }
            catch (InvalidGoalResearchRequestException ex)
            { return Results.BadRequest(new { error = ex.Message }); }
            catch (InternetAccessDisabledException)
            { return Results.Conflict(new { error = "Internet was switched off during collection." }); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { return Results.Conflict(new { error = "Collection stopped due to its time limit, Gaming or Internet settings." }); }
        }).RequireDesktopOwner();

        app.MapPost("/api/v1/workflows/goal-research/approvals", (ApproveGoalResearchScopeRequest request,
            GoalResearchApprovalStore approvals, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            try { return Results.Ok(approvals.Approve(request)); }
            catch (InvalidGoalResearchRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            { return Results.Conflict(new { error = "The research approval could not be saved safely." }); }
        }).RequireDesktopOwner();
        app.MapGet("/api/v1/workflows/goal-research/approvals/{revision}", (string revision,
            GoalResearchApprovalStore approvals, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                return approvals.Read(revision) is { } record ? Results.Ok(record) : Results.NotFound();
            }
            catch (InvalidGoalResearchRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            { return Results.Conflict(new { error = "The saved research approval could not be verified." }); }
        }).RequireDesktopOwner();
        app.MapGet("/api/v1/workflows/goal-research/schedules",
            (GoalResearchApprovalStore approvals, GoalResearchScheduleStore schedules, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return ScheduleResponse(() => Results.Ok(GoalResearchScheduleView.List(approvals, schedules)));
        }).RequireDesktopOwner();
        app.MapGet("/api/v1/workflows/goal-research/schedules/{revision}",
            (string revision, GoalResearchApprovalStore approvals, GoalResearchScheduleStore schedules, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return ScheduleResponse(() => GoalResearchScheduleView.Read(approvals, schedules, revision) is { } details
                ? Results.Ok(details) : Results.NotFound());
        }).RequireDesktopOwner();
        app.MapPut("/api/v1/workflows/goal-research/schedules/{revision}",
            (string revision, SetGoalResearchScheduleRequest request, GoalResearchApprovalStore approvals,
                GoalResearchScheduleStore schedules, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return ScheduleResponse(() => GoalResearchScheduleView.SetEnabled(approvals, schedules, revision, request) is { } details
                ? Results.Ok(details) : Results.NotFound());
        }).RequireDesktopOwner();
    }

    private static IResult ScheduleResponse(Func<IResult> action)
    {
        try { return action(); }
        catch (InvalidGoalResearchRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { return Results.Conflict(new { error = "The research schedule could not be verified. Reload its status before trying again." }); }
    }
}
