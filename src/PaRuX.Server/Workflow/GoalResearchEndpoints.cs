using System.Globalization;
using System.Text.Json;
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
        app.MapPost("/api/v1/workflows/goal-research/draft-approvals", (ApproveGoalResearchDraftRequest request,
            GoalResearchApprovalStore approvals, HttpContext context) => SaveDraft(request, approvals, context,
                acquireFreshScheduleLease: null)).RequireDesktopOwner();
        // Keep revision creation distinct so that older Core versions cannot silently ignore
        // the create-only requirement and reuse an existing schedule or phone grant.
        app.MapPost("/api/v1/workflows/goal-research/draft-revisions", (ApproveGoalResearchDraftRequest request,
            GoalResearchApprovalStore approvals, GoalResearchScheduleStore schedules, HttpContext context) =>
                SaveDraft(request, approvals, context, schedules.AcquireFreshRevisionLease)).RequireDesktopOwner();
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
            return ScheduleResponse(() =>
            {
                if (GoalResearchScheduleView.ReadForOwnerReview(approvals, schedules, revision) is not { } reviewed)
                    return Results.NotFound();
                context.Response.Headers[ReviewedGoalResearchScheduleChange.RevisionHeader] =
                    reviewed.PolicyRevision.ToString(CultureInfo.InvariantCulture);
                return Results.Ok(reviewed.Details);
            });
        }).RequireDesktopOwner();
        app.MapPut("/api/v1/workflows/goal-research/schedules/{revision}",
            (string revision, SetGoalResearchScheduleRequest request, GoalResearchApprovalStore approvals,
                GoalResearchScheduleStore schedules, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return ScheduleResponse(() => GoalResearchScheduleView.SetEnabled(approvals, schedules, revision, request) is { } details
                ? Results.Ok(details) : Results.NotFound());
        }).RequireDesktopOwner();
        app.MapReviewedGoalResearchSchedulePolicy();
        app.MapPost("/api/v1/workflows/goal-research/schedules/{revision}/stop",
            (string revision, StopGoalResearchRunRequest request, GoalResearchApprovalStore approvals,
                GoalResearchScheduleStore schedules, HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return ScheduleResponse(() => RequestStop(approvals, schedules, revision, request.RunId, null, ctx.RequestAborted));
        }).RequireDesktopOwner();
    }

    internal static void MapReviewedGoalResearchSchedulePolicy(this WebApplication app)
    {
        app.MapPut("/api/v1/workflows/goal-research/schedules/{revision}" + ReviewedGoalResearchScheduleChange.RouteSuffix,
            (string revision, GoalResearchScheduleStore schedules, HttpContext context) =>
                ChangeReviewedSchedulePolicyAsync(revision, schedules, context)).RequireDesktopOwner()
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(ReviewedGoalResearchScheduleChange.MaximumRequestBytes));
    }

    private static readonly JsonSerializerOptions SchedulePolicyWire = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        MaxDepth = 2
    };

    private static async Task<IResult> ChangeReviewedSchedulePolicyAsync(string revision,
        GoalResearchScheduleStore schedules, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        HttpRequest input = context.Request;
        CancellationToken ct = context.RequestAborted;
        const int cap = ReviewedGoalResearchScheduleChange.MaximumRequestBytes;
        if (!input.HasJsonContentType() || input.ContentLength is <= 0 or > cap) return Results.BadRequest();

        var body = new byte[cap + 1];
        int length = 0;
        ReviewedGoalResearchScheduleChange? change;
        try
        {
            while (length < body.Length)
            {
                int read = await input.Body.ReadAsync(body.AsMemory(length), ct);
                if (read == 0) break;
                length += read;
            }
            if (length is 0 or > cap || input.ContentLength is long declared && declared != length)
                return Results.BadRequest();
            change = JsonSerializer.Deserialize<ReviewedGoalResearchScheduleChange>(body.AsSpan(0, length), SchedulePolicyWire);
        }
        catch (Exception ex) when (ex is JsonException or IOException) { return Results.BadRequest(); }
        if (change?.IsValid() != true) return Results.BadRequest();
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        ct.ThrowIfCancellationRequested();
        return ScheduleResponse(() => Results.Ok(schedules.SetEnabledReviewed(revision, change, ct)));
    }

    internal const string MobileSchedules = "/api/v2/mobile/research-schedules";
    internal static void MapGoalResearchPhones(this WebApplication app)
    {
        const string grantPath = "/api/v1/workflows/goal-research/schedules/{revision}/phone";
        app.MapGet(grantPath, (string revision, GoalResearchApprovalStore approvals, GoalResearchScheduleStore schedules,
            HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return ScheduleResponse(() =>
            {
                if (approvals.Read(revision) is null) return Results.NotFound();
                var state = schedules.Read(revision);
                return Results.Ok(new GoalResearchPhoneGrant(state?.PairedDeviceId, state?.ShareDraftWithPhone == true));
            });
        }).RequireDesktopOwner();
        app.MapPut(grantPath, (string revision, SetGoalResearchPhoneRequest request, GoalResearchApprovalStore approvals,
            GoalResearchScheduleStore schedules, RemoteAccessService remote, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return ScheduleResponse(() =>
            {
                if (!request.ConfirmChange || request.DeviceId is { } id &&
                    (CorporateMode.IsActive || !GoalResearchScheduleStore.IsDeviceId(id) || !remote.IsDevicePaired(id)))
                    return Results.BadRequest(new { error = "Choose an active paired phone and confirm access, or explicitly remove access." });
                if (approvals.Read(revision) is null) return Results.NotFound();
                var state = schedules.SetPhoneGrant(revision, request.DeviceId, context.RequestAborted, request.ShareDraft);
                return Results.Ok(new GoalResearchPhoneGrant(state.PairedDeviceId, state.ShareDraftWithPhone));
            });
        }).RequireDesktopOwner();

        app.MapGet(MobileSchedules, (GoalResearchApprovalStore approvals, GoalResearchScheduleStore schedules,
            PrincipalRoleStore roles, RemoteAccessService remote, HttpContext ctx) =>
            HandlePhone(ctx, roles, remote, false, (id, canChange) =>
                Results.Ok(GoalResearchScheduleView.ListForPhone(approvals, schedules, id, canChange))));
        app.MapGet(MobileSchedules + "/{revision}", (string revision, GoalResearchApprovalStore approvals,
            GoalResearchScheduleStore schedules, PrincipalRoleStore roles, RemoteAccessService remote, HttpContext ctx) =>
            HandlePhone(ctx, roles, remote, false, (id, canChange) =>
                GoalResearchScheduleView.ReadForPhone(approvals, schedules, revision, id, canChange) is { } details
                    ? Results.Ok(details) : Results.NotFound()));
        app.MapPut(MobileSchedules + "/{revision}", (string revision, JsonElement request,
            GoalResearchApprovalStore approvals, GoalResearchScheduleStore schedules, PrincipalRoleStore roles,
            RemoteAccessService remote, HttpContext ctx) =>
            HandlePhone(ctx, roles, remote, true, (id, _) =>
                ChangePhoneSchedulePolicy(revision, id, request, approvals, schedules, ctx)));
        app.MapPost(MobileSchedules + "/{revision}/stop",
            (string revision, StopGoalResearchRunRequest request, GoalResearchApprovalStore approvals,
                GoalResearchScheduleStore schedules, PrincipalRoleStore roles, RemoteAccessService remote, HttpContext ctx) =>
            HandlePhone(ctx, roles, remote, true, (id, _) =>
                RequestStop(approvals, schedules, revision, request.RunId, id, ctx.RequestAborted)));
    }

    private static readonly JsonSerializerOptions PhoneReviewedScheduleWire = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict,
        MaxDepth = 3
    };

    private static IResult ChangePhoneSchedulePolicy(string revision, string deviceId, JsonElement request,
        GoalResearchApprovalStore approvals, GoalResearchScheduleStore schedules, HttpContext context)
    {
        if (request.ValueKind != JsonValueKind.Object) return Results.BadRequest();
        try
        {
            // Reserve the reviewed member case-insensitively for lane
            // selection. Only exact canonical spelling is admitted below;
            // this prevents malformed/mixed requests falling back to legacy.
            if (request.EnumerateObject().Any(property =>
                string.Equals(property.Name, "reviewedPolicy", StringComparison.OrdinalIgnoreCase)))
            {
                if (context.Request.ContentLength is > ReviewedMobileGoalResearchScheduleChange.MaximumRequestBytes
                    || System.Text.Encoding.UTF8.GetByteCount(request.GetRawText()) > ReviewedMobileGoalResearchScheduleChange.MaximumRequestBytes)
                    return Results.BadRequest();
                var reviewed = request.Deserialize<ReviewedMobileGoalResearchScheduleChange>(PhoneReviewedScheduleWire)?.ReviewedPolicy;
                if (reviewed?.IsValid() != true) return Results.BadRequest();
                if (approvals.Read(revision) is null) return Results.NotFound();
                return schedules.SetEnabledFromPhoneReviewed(revision, deviceId, reviewed, context.RequestAborted) is { } receipt
                    ? Results.Ok(receipt) : Results.NotFound();
            }

            // Preserve the former typed binding settings for old phones.
            var wire = context.RequestServices.GetRequiredService<
                Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>>().Value.SerializerOptions;
            var legacy = request.Deserialize<SetGoalResearchScheduleRequest>(wire);
            return GoalResearchScheduleView.SetEnabledFromPhone(approvals, schedules, revision, deviceId, legacy,
                context.RequestAborted) is { } details ? Results.Ok(details) : Results.NotFound();
        }
        catch (JsonException) { return Results.BadRequest(); }
    }

    internal const string MobileProposals = "/api/v2/mobile/research-proposals";
    internal const string DesktopProposals = "/api/v1/workflows/goal-research/proposals";

    internal static void MapGoalResearchProposals(this WebApplication app)
    {
        app.MapPost(MobileProposals, (SubmitGoalResearchProposalRequest request, GoalResearchProposalStore proposals,
            PrincipalRoleStore roles, RemoteAccessService remote, HttpContext ctx) =>
            HandlePhone(ctx, roles, remote, true, (id, _) =>
                Results.Json(proposals.Submit(id, request, ctx.RequestAborted), statusCode: StatusCodes.Status202Accepted)));

        app.MapGet(DesktopProposals, (GoalResearchProposalStore proposals, HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return ScheduleResponse(() => Results.Ok(proposals.ListForOwner()));
        }).RequireDesktopOwner();
        app.MapPost(DesktopProposals + "/{proposalId}/review", (string proposalId, ReviewGoalResearchProposalRequest request,
            GoalResearchProposalStore proposals, GoalResearchApprovalStore approvals, PrincipalRoleStore roles,
            RemoteAccessService remote, HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "no-store";
            return ScheduleResponse(() => proposals.Review(proposalId, request,
                id => !CorporateMode.IsActive && remote.IsDevicePaired(id)
                    && roles.RoleOf("device:" + id) == PrincipalRoles.Operator,
                approvals, ctx.RequestAborted) is { } result ? Results.Ok(result) : Results.NotFound());
        }).RequireDesktopOwner();
    }

    private static IResult RequestStop(GoalResearchApprovalStore approvals, GoalResearchScheduleStore schedules,
        string revision, Guid runId, string? phone, CancellationToken ct) =>
        approvals.Read(revision) is not null && schedules.RequestRunStop(revision, runId, phone, ct)
            ? Results.Json(new StopGoalResearchRunReceipt(runId, "requested"), statusCode: StatusCodes.Status202Accepted)
            : Results.NotFound(new { error = "That research run is no longer available. Refresh its status." });

    private static IResult HandlePhone(HttpContext context, PrincipalRoleStore roles, RemoteAccessService remote,
        bool mutation, Func<string, bool, IResult> handle)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (CorporateMode.IsActive || context.Items["PaRuXOwner"] is not string owner
            || !owner.StartsWith("device:", StringComparison.Ordinal) || context.RequestAborted.IsCancellationRequested)
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        string id = owner["device:".Length..];
        if (!GoalResearchScheduleStore.IsDeviceId(id) || !remote.IsDevicePaired(id))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        var role = roles.RoleOf(owner);
        bool canChange = role == PrincipalRoles.Operator;
        if (!canChange && (mutation || role != PrincipalRoles.Viewer))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        return ScheduleResponse(() => handle(id, canChange));
    }

    private static IResult SaveDraft(ApproveGoalResearchDraftRequest request, GoalResearchApprovalStore approvals,
        HttpContext context, Func<string, IDisposable>? acquireFreshScheduleLease)
    {
        context.Response.Headers.CacheControl = "no-store";
        return ScheduleResponse(() => Results.Ok(approvals.ApproveDraft(
            new(request.Scope, request.IntervalMinutes, request.ConfirmStandingScope),
            new(GoalResearchDraftRecipe.CurrentVersion, request.PrivateGoal, request.MaximumIdeas, request.OutputFormat),
            request.ConfirmLocalDraft, acquireFreshScheduleLease)));
    }

    private static IResult ScheduleResponse(Func<IResult> action)
    {
        try { return action(); }
        catch (InvalidGoalResearchRequestException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        { return Results.Conflict(new { error = "The research schedule could not be verified. Reload its status before trying again." }); }
    }
}
