using System.Net;
using PaRuX.Contracts;
using PaRuX.Server.Automation;
using PaRuX.Server.ContextGraph;
using PaRuX.Server.Orchestration;

namespace PaRuX.Server;

/// <summary>
/// Product-level V2 surfaces that intentionally reuse the existing authoritative Core services.
/// These endpoints do not create alternate inference/agent/training runtimes; they expose durable
/// policy/specification/index state shared by desktop, CLI, integrations and paired clients.
/// </summary>
public static class ProductV2Endpoints
{
    internal static IResult ReadPrincipalRolePolicy(PrincipalRoleStore roles, RemoteAccessService remote, HttpContext context)
    {
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(roles.PolicyStatusForPairedDevices(remote));
    }

    internal static IResult SetPrincipalRole(SetPrincipalRoleRequest request, PrincipalRoleStore roles, HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!DesktopOwnerRouteExtensions.IsDesktopOwner(context))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        string? error = roles.SetAsDesktopOwner(request.PrincipalId, request.Role, request.ExpectedCurrentRole);
        if (error == PrincipalRoleStore.StaleRole)
            return Results.Conflict(new { error, code = "role_changed" });
        return error is null ? Results.Ok(roles.List()) : Results.BadRequest(new { error });
    }

    public static void MapProductV2Endpoints(this WebApplication app)
    {
        app.MapManagedMediaV2Endpoints();
        app.MapMobileProductV2Endpoints();
        app.MapMobileRuntimeDocumentEndpoints();

        // Backup v2 is intentionally desktop-owner only even though the global auth layer already
        // authenticates paired devices and browser sessions. Backup/restore is desktop authority, not LAN
        // or browser authority. The import path is also covered by BackupImportGuardMiddleware's real
        // decompression budget before this handler sees the body.
        app.MapGet("/api/v2/backup/export", async (BackupService backups, HttpContext context, CancellationToken ct) =>
        {
            if (!IsDesktopOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            try
            {
                FileStream archive = await new ExecutionProfileBackupService(backups, ExecutionProfileStore.Current)
                    .PrepareExportAsync(ct).ConfigureAwait(false);
                context.Response.RegisterForDispose(archive);
                return Results.File(archive, "application/zip",
                    "PaRuX-backup-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".zip", enableRangeProcessing: false);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        app.MapPost("/api/v2/backup/import", async (BackupService backups, HttpContext context, CancellationToken ct) =>
        {
            if (!IsDesktopOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            try
            {
                if (BackupImportGuardMiddleware.GetAdmittedBody(context) is not { } archive)
                    return Results.BadRequest(new { error = "A verified backup ZIP is required." });
                BackupImportResult result = await new ExecutionProfileBackupService(backups, ExecutionProfileStore.Current)
                    .ImportAdmittedAsync(archive, ct, AllowIncompleteRollbackSnapshot(context)).ConfigureAwait(false);
                return Results.Ok(result);
            }
            catch (BackupService.IncompleteRollbackSnapshotException ex) { return RefusalResult(ex); }
            catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (IOException ex) { return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status500InternalServerError); }
        });

        app.MapPost(ReviewedBackupRestoreRisk.Route, async (BackupService backups, HttpContext context, CancellationToken ct) =>
        {
            if (!IsDesktopOwner(context)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            try
            {
                if (BackupImportGuardMiddleware.GetAdmittedBody(context) is not { } archive
                    || BackupImportGuardMiddleware.GetReviewedRisk(context) is not { } risk)
                    return Results.BadRequest(new { error = "A verified ZIP and exact reviewed backup risk are required." });
                BackupImportResult result = await new ExecutionProfileBackupService(backups, ExecutionProfileStore.Current)
                    .ImportAdmittedAsync(archive, ct, reviewedRisk: risk).ConfigureAwait(false);
                return Results.Ok(result);
            }
            catch (BackupService.ReviewedRestoreRiskChangedException)
            {
                return Results.StatusCode(StatusCodes.Status412PreconditionFailed);
            }
            catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
            catch (IOException ex) { return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status500InternalServerError); }
        }).RequireDesktopOwner();

        app.MapGet("/api/v2/execution-profiles", (string? modelKey) =>
            Results.Ok(ExecutionProfileStore.Current.Get(modelKey)));

        app.MapPut("/api/v2/execution-profiles/quality", (SetExecutionQualityProfileRequest request) =>
        {
            try { return Results.Ok(ExecutionProfileStore.Current.SetQuality(request.QualityProfile, request.ModelKey)); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            { return Results.BadRequest(new { error = ex.Message }); }
        }).RequireDesktopOwner();

        app.MapPut("/api/v2/execution-profiles/models/{modelKey}", (string modelKey, ModelExecutionProfile request) =>
        {
            try
            {
                request.ModelKey = modelKey;
                return Results.Ok(ExecutionProfileStore.Current.SetModelOverride(request));
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            { return Results.BadRequest(new { error = ex.Message }); }
        }).RequireDesktopOwner();

        app.MapDelete("/api/v2/execution-profiles/models/{modelKey}", (string modelKey) =>
        {
            try { return ExecutionProfileStore.Current.DeleteModelOverride(modelKey) ? Results.NoContent() : Results.NotFound(); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            { return Results.BadRequest(new { error = ex.Message }); }
        }).RequireDesktopOwner();

        app.MapPost("/api/v2/plugins/inspect", (
            PluginBundleInspectRequest request, SkillRegistryService skills, AutomationStore automations) =>
        {
            var service = new PluginBundleService(skills, automations);
            PluginBundleInspection inspection = service.Inspect(request.BundlePath);
            return inspection.Valid ? Results.Ok(inspection) : Results.BadRequest(inspection);
        }).RequireDesktopOwner();

        app.MapPost("/api/v2/plugins/install", (
            PluginInstallRequest request, SkillRegistryService skills, AutomationStore automations) =>
        {
            try { return Results.Ok(new PluginBundleService(skills, automations).Install(request)); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            { return Results.BadRequest(new { error = ex.Message }); }
        }).RequireDesktopOwner();

        var sharedInternet = app.Services.GetRequiredService<InternetSettingsService>();
        WebhookRuntime.Configure(() => sharedInternet.GetEnabled());
        _ = WebhookRuntime.Service;   // subscribe to the audit log at startup so every entry can reach a hook
        app.MapGet("/api/v2/sampling-presets", () => Results.Ok(SamplingPresetStore.Default.List())).RequireDesktopOwner();

        app.MapPut("/api/v2/sampling-presets", (SamplingPreset preset) =>
        {
            var (saved, error) = SamplingPresetStore.Default.Save(preset);
            return saved is not null ? Results.Ok(saved) : Results.BadRequest(new { error });
        }).RequireDesktopOwner();

        app.MapDelete("/api/v2/sampling-presets/{id}", (string id) =>
            SamplingPresetStore.Default.Delete(id) ? Results.NoContent() : Results.NotFound()).RequireDesktopOwner();

        // Corporate Lite is offline by construction: anything that calls out is refused, never acknowledged.
        app.Use(async (context, next) =>
        {
            string path = context.Request.Path.Value ?? string.Empty;
            if (PaRuX.Contracts.CorporateMode.IsActive
                && path.StartsWith("/api/v2/webhooks", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { error = "This feature is disabled in PaRuX Corporate Lite." });
                return;
            }
            await next();
        });

        app.MapGet("/api/v2/webhooks", () => Results.Ok(WebhookRuntime.Service.List())).RequireDesktopOwner();

        app.MapPost("/api/v2/webhooks", (CreateWebhookRequest request) =>
        {
            try { return Results.Ok(WebhookRuntime.Service.Create(request)); }
            catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
        }).RequireDesktopOwner();

        app.MapDelete("/api/v2/webhooks/{id}", (string id) =>
            WebhookRuntime.Service.Delete(id) ? Results.NoContent() : Results.NotFound()).RequireDesktopOwner();

        app.MapPost("/api/v2/webhooks/{id}/test", async (string id, CancellationToken ct) =>
        {
            WebhookTestResult? result = await WebhookRuntime.Service.TestAsync(id, ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }).RequireDesktopOwner();

        app.MapCorporateNamedAccountReview(mapHumanSignIn: true);

        app.MapGet("/api/v2/roles", (PrincipalRoleStore roles, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(roles.List());
        }).RequireDesktopOwner();
        app.MapGet("/api/v2/roles/policy", (PrincipalRoleStore roles, RemoteAccessService remote, HttpContext context) =>
            ReadPrincipalRolePolicy(roles, remote, context)).RequireDesktopOwner();

        app.MapPost("/api/v2/roles/review-device", (
            CorporateDeviceAccessReview review, PrincipalRoleStore roles, RemoteAccessService remote, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!CorporateMode.IsActive) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!review.IsValid()) return Results.BadRequest();
            var explanation = roles.ReviewCorporateDeviceAccess(remote, review);
            return explanation is null ? Results.Conflict() : Results.Ok(explanation);
        }).RequireDesktopOwner();

        app.MapGet("/api/v2/roles/unpaired-rule-review", (
            PrincipalRoleStore roles, RemoteAccessService remote, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!CorporateMode.IsActive) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var report = roles.ReviewUnpairedDeviceRules(remote);
            return report is null ? Results.Conflict() : Results.Ok(report);
        }).RequireDesktopOwner();

        app.MapGet("/api/v2/roles/unpaired-grants", (
            PrincipalRoleStore roles, RemoteAccessService remote, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!CorporateMode.IsActive) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var offers = roles.CaptureUnpairedGrantOffers(remote);
            return offers is null ? Results.Conflict() : Results.Ok(offers);
        }).RequireDesktopOwner();

        app.MapPost("/api/v2/roles/unpaired-grants/block", (
            CorporateUnpairedGrantBlockRequest review, PrincipalRoleStore roles, RemoteAccessService remote, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!CorporateMode.IsActive) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!review.IsValid()) return Results.BadRequest();
            return roles.BlockReviewedUnpairedGrant(remote, review) switch
            {
                PrincipalRoleStore.UnpairedGrantBlockOutcome.Blocked => Results.Ok(
                    new CorporateUnpairedGrantBlockReceipt(review.RegistryRevision, review.RuleRevision, PrincipalRoles.Blocked)),
                PrincipalRoleStore.UnpairedGrantBlockOutcome.Stale => Results.Conflict(),
                _ => Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
            };
        }).RequireDesktopOwner();

        app.MapPut("/api/v2/roles", (SetPrincipalRoleRequest request, PrincipalRoleStore roles, HttpContext context) =>
            SetPrincipalRole(request, roles, context)).RequireDesktopOwner();

        app.MapPut(SetReviewedCorporateDeviceRoleRequest.Route, (
            SetReviewedCorporateDeviceRoleRequest request, PrincipalRoleStore roles, RemoteAccessService remote, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!CorporateMode.IsActive || !DesktopOwnerRouteExtensions.IsDesktopOwner(context))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            string? error = roles.SetReviewedCorporateDeviceRole(remote, request);
            if (error == PrincipalRoleStore.StaleRole)
                return Results.Conflict(new { error, code = "review_changed" });
            return error is null ? Results.Ok(roles.List()) : Results.BadRequest(new { error });
        }).RequireDesktopOwner();

        app.MapGet("/api/v2/audit", (int? limit, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new AuditLogService().Recent(limit ?? 50));
        }).RequireDesktopOwner();
        app.MapGet("/api/v2/audit/verify", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new AuditLogService().Verify());
        }).RequireDesktopOwner();
        app.MapGet("/api/v2/audit/snapshot", (int? limit, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new AuditLogService().ReviewRecent(limit ?? 50));
        }).RequireDesktopOwner();

        app.MapPost("/api/v2/audit/snapshot/earlier", (AuditHistoryCursor cursor, HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!CorporateMode.IsActive) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!cursor.IsValid()) return Results.BadRequest();
            var page = new AuditLogService().ReviewEarlier(cursor);
            return page is null ? Results.Conflict() : Results.Ok(page);
        }).RequireDesktopOwner();

        app.MapGet("/api/v2/plugins", (SkillRegistryService skills, AutomationStore automations) =>
            Results.Ok(new PluginBundleService(skills, automations).ListInstalled())).RequireDesktopOwner();

        app.MapDelete("/api/v2/plugins/{pluginId}/{version}", (
            string pluginId, string version, SkillRegistryService skills, AutomationStore automations) =>
        {
            try
            {
                PluginUninstallResult result = new PluginBundleService(skills, automations).Uninstall(pluginId, version);
                return result.Removed ? Results.Ok(result) : Results.NotFound(result);
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            { return Results.BadRequest(new { error = ex.Message }); }
        }).RequireDesktopOwner();

        app.MapGet("/api/v2/plugins/trusted-publishers", (SkillRegistryService skills, AutomationStore automations) =>
            Results.Ok(new PluginBundleService(skills, automations).ListTrustedPublishers()));

        app.MapDelete("/api/v2/plugins/trusted-publishers/{fingerprint}", (
            string fingerprint, SkillRegistryService skills, AutomationStore automations) =>
        {
            try
            {
                return new PluginBundleService(skills, automations).RevokePublisher(fingerprint)
                    ? Results.NoContent() : Results.NotFound();
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            { return Results.BadRequest(new { error = ex.Message }); }
        }).RequireDesktopOwner();

        app.MapPost("/api/v2/goals", (CreateGoalSpecificationRequest request) =>
        {
            try { return Results.Ok(GoalModeV2Store.Current.Create(request)); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            { return Results.BadRequest(new { error = ex.Message }); }
        }).RequireDesktopOwner();

        app.MapPost("/api/v2/goals/{goalId}/versions", (string goalId, CreateGoalSpecificationVersionRequest request) =>
        {
            try { return Results.Ok(GoalModeV2Store.Current.CreateNext(goalId, request)); }
            catch (KeyNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or OverflowException)
            { return Results.BadRequest(new { error = ex.Message }); }
        }).RequireDesktopOwner();

        app.MapGet("/api/v2/goals/{goalId}", (string goalId, int? version) =>
        {
            try
            {
                GoalSpecificationVersionDto? value = GoalModeV2Store.Current.Get(goalId, version ?? 0);
                return value == null ? Results.NotFound() : Results.Ok(value);
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapGet("/api/v2/goals/{goalId}/versions", (string goalId) =>
        {
            try { return Results.Ok(GoalModeV2Store.Current.ListVersions(goalId)); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapPost("/api/v2/goals/tasks", (
            CreateGoalModeTaskRequest request, TaskStore tasks, AgentOrchestrator orchestrator) =>
        {
            try
            {
                GoalSpecificationVersionDto specification = GoalModeV2Store.Current.Get(request.GoalId, request.GoalVersion)
                    ?? throw new KeyNotFoundException("Goal specification/version not found.");
                string acceptance = GoalModeV2Store.BuildAcceptanceContext(specification);
                var (task, binding) = GoalModeTaskAdmission.Create(tasks, GoalModeV2Store.Current, specification, new CreateAgentTaskRequest
                {
                    Goal = specification.Goal,
                    Role = string.IsNullOrWhiteSpace(request.Role) ? null : request.Role.Trim(),
                    MaxRepairAttempts = Math.Clamp(request.MaxRepairAttempts, 0, 3),
                    GrantedCapabilities = request.GrantedCapabilities,
                    FinishCondition = request.FinishCondition,
                    DelegatedContext = acceptance,
                    DelegatedContextRefs = new List<string>
                    {
                        "goal-mode-v2:" + specification.GoalId + ":v" + specification.Version
                    }
                }, mobile: false);
                _ = orchestrator.RunSchedulingPass();
                return Results.Ok(new GoalModeTaskResponse { Specification = specification, Binding = binding, Task = task });
            }
            catch (KeyNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            { return Results.BadRequest(new { error = ex.Message }); }
        }).RequireDesktopOwner();

        app.MapGet("/api/v2/goals/tasks/{taskId}", (string taskId) =>
        {
            try
            {
                GoalTaskBindingDto? binding = GoalModeV2Store.Current.GetBinding(taskId);
                if (binding == null) return Results.NotFound();
                GoalSpecificationVersionDto specification = GoalModeV2Store.Current.GetBoundSpecification(taskId)!;
                return Results.Ok(new { binding, specification });
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapGet("/api/v2/goals/tasks/{taskId}/verification-records", (string taskId) =>
        {
            try
            {
                GoalTaskBindingDto? binding = GoalModeV2Store.Current.GetBinding(taskId);
                if (binding == null) return Results.NotFound();
                return Results.Ok(GoalModeV2Store.Current.ListVerificationRecords(taskId));
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapPost("/api/v2/virtual-context/ledger", (AppendVirtualContextLedgerRequest request) =>
        {
            try { return Results.Ok(VirtualContextLedgerStore.Current.Append(request)); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            { return Results.BadRequest(new { error = ex.Message }); }
        }).RequireDesktopOwner();

        app.MapGet("/api/v2/virtual-context/ledger/{scope}/{scopeId}", (string scope, string scopeId, int? maxEntries) =>
        {
            try { return Results.Ok(VirtualContextLedgerStore.Current.GetState(scope, scopeId, maxEntries ?? 1000)); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapGet("/api/v2/semantic-index/repositories", (RepoIndexService index, EmbeddingService embeddings) =>
            Results.Ok(new SemanticIndexV2Service(index, embeddings).ListRepositories()));

        app.MapPut("/api/v2/semantic-index/repositories", (
            RegisterSemanticRepositoryRequest request, RepoIndexService index, EmbeddingService embeddings) =>
        {
            try { return Results.Ok(new SemanticIndexV2Service(index, embeddings).Register(request)); }
            catch (Exception ex) when (RepositoryIndexConflict(ex) is { } conflict) { return conflict; }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or DirectoryNotFoundException)
            { return Results.BadRequest(new { error = ex.Message }); }
        }).RequireDesktopOwner();

        app.MapDelete("/api/v2/semantic-index/repositories/{alias}", (
            string alias, bool? removeIndex, RepoIndexService index, EmbeddingService embeddings) =>
        {
            try
            {
                bool removed = new SemanticIndexV2Service(index, embeddings).Unregister(alias, removeIndex ?? true);
                return removed ? Results.NoContent() : Results.NotFound();
            }
            catch (Exception ex) when (RepositoryIndexConflict(ex) is { } conflict) { return conflict; }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException)
            { return Results.BadRequest(new { error = ex.Message }); }
        }).RequireDesktopOwner();

        app.MapPost("/api/v2/semantic-index/sync", (
            SemanticIndexSyncRequest request, HttpContext context, RepoIndexService index, EmbeddingService embeddings,
            LocalRuntimeService runtime) =>
            SyncSemanticIndex(request, runtime, () => new SemanticIndexV2Service(index, embeddings), context.RequestAborted))
            .RequireDesktopOwner();

        app.MapPost("/api/v2/semantic-index/search", (
            SemanticIndexSearchRequest request, RepoIndexService index, EmbeddingService embeddings,
            LocalRuntimeService runtime, CancellationToken requestAborted) =>
        {
            requestAborted.ThrowIfCancellationRequested();
            CancellationToken gamingEpoch = runtime.GamingCancellationToken;
            if (runtime.GamingMode || gamingEpoch.IsCancellationRequested)
                return GamingHardOff.Conflict(new UnavailableDuringGamingException(
                    "Repository search is unavailable during Gaming Mode. Retry after leaving Gaming."));
            try { return Results.Ok(new SemanticIndexV2Service(index, embeddings).Search(request)); }
            catch (KeyNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentException or DirectoryNotFoundException)
            { return Results.BadRequest(new { error = ex.Message }); }
        }).RequireDesktopOwner();
    }

    internal static IResult SyncSemanticIndex(
        SemanticIndexSyncRequest request, LocalRuntimeService runtime,
        Func<SemanticIndexV2Service> createService, CancellationToken requestAborted)
    {
        // Capture the epoch before inspecting the marker. An enter/exit never makes
        // an already admitted operation eligible again; a caller must retry explicitly.
        CancellationToken gamingEpoch = runtime.GamingCancellationToken;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, gamingEpoch);
        try
        {
            requestAborted.ThrowIfCancellationRequested();
            if (runtime.GamingMode) return SemanticIndexGamingConflict();
            linked.Token.ThrowIfCancellationRequested();
            return Results.Ok(createService().Sync(request, linked.Token));
        }
        catch (OperationCanceledException) when (gamingEpoch.IsCancellationRequested && !requestAborted.IsCancellationRequested)
        { return SemanticIndexGamingConflict(); }
        catch (KeyNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
        catch (SemanticIndexV2Service.SyncSupersededException ex)
        { return Results.Conflict(new { error = "semantic_index_sync_superseded", message = ex.Message }); }
        catch (Exception ex) when (RepositoryIndexConflict(ex) is { } conflict) { return conflict; }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or DirectoryNotFoundException or IOException)
        { return Results.BadRequest(new { error = ex.Message }); }
    }

    // Fixed copy only: the protection response must never echo exception data,
    // a repository root, registration alias, or request/token content.
    internal static IResult? RepositoryIndexConflict(Exception exception) => exception switch
    {
        RepoIndexService.ProtectedRepoProjectionException => Results.Conflict(new
        {
            code = "repository_index_projection_protected",
            error = "This index is protected. Keep the existing index and retry only after repository recovery is complete."
        }),
        RepoIndexService.IncompleteLegacyRepoInventoryException => Results.Conflict(new
        {
            code = "repository_scan_incomplete",
            error = "Repository scan was incomplete. Its previous index was kept."
        }),
        SemanticIndexV2Service.FreshIntentOwnsLegacySyncException => PendingRepositoryPublicationConflict(
            SemanticIndexV2Service.FreshIntentOwnsLegacySyncException.ErrorCode),
        SemanticIndexV2Service.FreshIntentOwnsRegistrationException => PendingRepositoryPublicationConflict(
            SemanticIndexV2Service.FreshIntentOwnsRegistrationException.ErrorCode),
        _ => null
    };

    private static IResult PendingRepositoryPublicationConflict(string code) => Results.Conflict(new
    {
        code,
        error = "A reserved publication protects this repository. Keep its registration and retry only after recovery is complete."
    });

    private static IResult SemanticIndexGamingConflict() => GamingHardOff.Conflict(
        new UnavailableDuringGamingException(
            "Repository indexing was deferred or interrupted by Gaming Mode. Retry after leaving Gaming Mode."));

    /// <summary>Explicit restore opt-in: <c>?allowIncompleteRollbackSnapshot=true</c>.</summary>
    internal static bool AllowIncompleteRollbackSnapshot(HttpContext context) =>
        string.Equals(context.Request.Query["allowIncompleteRollbackSnapshot"], "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>409 body that lists the stores the caller must explicitly accept losing rollback cover for.</summary>
    internal static IResult RefusalResult(BackupService.IncompleteRollbackSnapshotException ex) =>
        Results.Json(new BackupImportRefusal { Error = ex.Message, UnsnapshottableStores = ex.UnsnapshottableStores.ToList() },
            statusCode: StatusCodes.Status409Conflict);

    private static bool IsLoopback(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } remote && IPAddress.IsLoopback(remote);

    // Loopback alone is not desktop authority: a browser session through a same-machine reverse proxy also arrives from
    // 127.0.0.1, so the owner the auth middleware stamped must be the desktop itself.
    private static bool IsDesktopOwner(HttpContext context) =>
        IsLoopback(context) && context.Items["PaRuXOwner"] as string == "desktop";
}
