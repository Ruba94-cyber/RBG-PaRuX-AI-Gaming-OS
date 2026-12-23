using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Routing;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Corporate-only, reviewed route audit. Captures API outcomes, not background-job completion.
/// Never serializes request/response data, route values, query strings, tokens or exception messages.</summary>
internal static class CorporateAuditMiddleware
{
    private const string ComputerUseApprovalAction = "computer_use.approval.approve_once.request";
    private const string LegacyTaskStatusTemplate = "/api/v1/orchestrator/tasks/{id}/status";

    private static readonly Dictionary<string, string> Actions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["GET /api/v1/backup/export"] = "backup.export",
        ["GET /api/v2/backup/export"] = "backup.export",
        ["POST /api/v1/backup/import"] = "backup.import",
        ["POST /api/v2/backup/import"] = "backup.import",
        ["POST " + ReviewedBackupRestoreRisk.Route] = "backup.import",
        ["DELETE /api/v1/backup/safety-snapshots"] = "backup.snapshots.delete",
        ["POST /api/v1/memory"] = "memory.add",
        ["PUT /api/v1/memory/{id}"] = "memory.update",
        ["POST /api/v1/memory/{id}/enabled"] = "memory.policy",
        ["DELETE /api/v1/memory/{id}"] = "memory.delete",
        ["DELETE /api/v1/memory"] = "memory.delete_all",
        ["POST /api/v1/memory/import"] = "memory.import",
        ["POST /api/v1/rag/sources"] = "rag.source.add",
        ["POST /api/v1/rag/sources/{id}/enabled"] = "rag.source.policy",
        ["POST /api/v1/rag/sources/{id}/reindex"] = "rag.reindex",
        ["DELETE /api/v1/rag/sources/{id}"] = "rag.source.delete",
        ["POST /api/v1/knowledge/sources/{id}/index"] = "knowledge.index",
        ["PUT /api/v1/knowledge/settings"] = "knowledge.settings",
        ["PUT /api/v1/knowledge/retrieval"] = "knowledge.retrieval.policy",
        ["POST /api/v1/knowledge/reembed"] = "knowledge.reembed",
        ["POST /api/v1/knowledge/ann/compare"] = "knowledge.ann.compare",
        ["DELETE /api/v1/knowledge/ann"] = "knowledge.ann.release",
        ["POST /api/v1/knowledge/reembed/cancel"] = "knowledge.reembed.cancel",
        ["POST /api/v1/knowledge/sources/{id}/pause"] = "knowledge.index.pause",
        ["POST /api/v1/knowledge/sources/{id}/resume"] = "knowledge.index.resume",
        ["POST /api/v1/knowledge/sources/{id}/cancel"] = "knowledge.index.cancel",
        ["POST /api/v1/knowledge/sources/{id}/cancel-run"] = "knowledge.index.cancel",
        ["POST /api/v1/knowledge/sources/{id}/pause-run"] = "knowledge.index.pause",
        ["POST /api/v1/knowledge/sources/{id}/resume-run"] = "knowledge.index.resume",
        // The Desktop's reviewed start and pause/resume/stop controls, which replaced the routes above.
        ["POST /api/v1/knowledge/sources/{id}/index-reviewed"] = "knowledge.index",
        ["POST /api/v1/knowledge/sources/{id}/control-reviewed"] = "knowledge.index.control",
        ["DELETE /api/v1/knowledge/sources/{id}"] = "knowledge.source.delete",
        ["POST /api/v1/knowledge/delete-everything"] = "knowledge.delete_all",
        ["POST /api/v1/knowledge/web-sources"] = "knowledge.web.add",
        ["POST /api/v1/knowledge/connectors"] = "knowledge.connector.add",
        ["POST /api/v1/knowledge/web-sources/{id}/resync"] = "knowledge.web.resync",
        ["DELETE /api/v1/knowledge/web-sources/{id}"] = "knowledge.web.delete",
        ["POST /api/v1/knowledge/sources/{id}/watch"] = "knowledge.watch.policy",
        // Owner-only Semantic Index V2 controls, not repository reads, search or indexing activity.
        ["PUT /api/v2/semantic-index/repositories"] = "semantic_index.repository.register.request",
        ["DELETE /api/v2/semantic-index/repositories/{alias}"] = "semantic_index.repository.unregister.request",
        ["POST /api/v2/semantic-index/sync"] = "semantic_index.sync.request",
        // Owner-only managed model controls. The audit never receives local filenames or aliases.
        ["POST /api/v1/models/library/import"] = "model.library.import.request",
        ["POST " + ExternalModelImportRoute.Path] = "model.library.import_external.request",
        ["DELETE /api/v1/models/library/{fileName}"] = "model.library.delete.request",
        ["POST /api/v1/models/library/{fileName}/alias"] = "model.library.alias.request",
        // Transfer controls record only the request outcome: no publisher, job, file or credential data.
        ["POST /api/v1/models/downloads"] = "model.transfer.start.request",
        ["POST /api/v1/models/downloads/verified-gguf"] = "model.transfer.start_verified.request",
        ["POST /api/v1/models/download-plan/start"] = "model.transfer.plan_start.request",
        ["POST /api/v1/models/download-plan/start-verified"] = "model.transfer.plan_start_verified.request",
        ["POST /api/v1/models/download-plan/start-publisher-pinned"] = "model.transfer.plan_start_publisher_pinned.request",
        ["POST /api/v1/models/download-plan/start-exact-reviewed"] = "model.transfer.plan_start_exact_reviewed.request",
        ["POST /api/v1/models/downloads/{id}/pause"] = "model.transfer.pause.request",
        ["POST /api/v1/models/downloads/{id}/cancel"] = "model.transfer.cancel.request",
        ["DELETE /api/v1/models/downloads/{id}"] = "model.transfer.remove.request",
        ["PUT /api/v1/models/download-credentials"] = "model.transfer.credential_set.request",
        ["DELETE /api/v1/models/download-credentials"] = "model.transfer.credential_clear.request",
        ["PUT /api/v1/models/download-settings"] = "model.transfer.settings.request",
        // A stored routing choice is not proof of a launch or an inference result.
        ["POST /api/v1/chat/model-routing"] = "model.routing.selection.request",
        ["POST /api/v1/chat/model-routing/reviewed-intent"] = "model.routing.reviewed_local.request",
        ["POST /api/v1/chat/model-routing/reviewed-local"] = "model.routing.reviewed_local.request",
        ["POST /api/v1/chat/model-routing/tuning"] = "model.routing.tuning.request",
        ["DELETE /api/v1/chat/model-routing/tuning"] = "model.routing.tuning.reset.request",
        // Owner model bindings only. Role/adapter names and model paths are not audit fields.
        ["POST /api/v1/models/roles/{role}"] = "model.role_binding.set.request",
        ["POST /api/v1/models/roles/{role}/reset"] = "model.role_binding.reset.request",
        ["POST /api/v1/models/corporate-chat-recovery"] = "model.role_binding.packaged_recovery.request",
        ["POST /api/v1/models/roles/{role}/adapter"] = "model.role_binding.adapter_set.request",
        ["DELETE /api/v1/models/roles/{role}/adapter"] = "model.role_binding.adapter_clear.request",
        // A utility-policy request changes comparison policy only; never audit its scope or measured data.
        ["PUT /api/v1/models/candidate-utility/policy/configure"] = "model.utility_policy.configure.request",
        ["DELETE /api/v1/models/candidate-utility/policy"] = "model.utility_policy.clear.request",
        // Recommendation controls record only the HTTP result, not a loaded model or comparison proof.
        ["POST /api/v1/models/candidate-recommendation/promote"] = "model.recommendation.promote.request",
        ["POST /api/v1/models/candidate-recommendation/rollback"] = "model.recommendation.rollback.request",
        ["POST /api/v1/models/candidate-recommendation/withdraw"] = "model.recommendation.withdraw.request",
        // Runtime lifecycle controls: a request outcome is not evidence that a
        // runtime started, a download finished, or a component was removed.
        ["POST /api/v1/runtime/actions"] = "runtime.action.request",
        ["POST /api/v1/runtime/components/{id}/locate"] = "runtime.component.locate.request",
        ["POST /api/v1/runtime/components/{id}/remove-location"] = "runtime.component.remove_location.request",
        ["POST /api/v1/runtime/components/{id}/skip"] = "runtime.component.skip.request",
        ["POST /api/v1/runtime/components/{id}/unskip"] = "runtime.component.unskip.request",
        ["POST /api/v1/runtime/components/{id}/remove-managed"] = "runtime.component.remove_managed.request",
        ["POST /api/v1/runtime/builds/install"] = "runtime.build.install.request",
        ["POST /api/v1/runtime/builds/install/{id}/cancel"] = "runtime.build.install.cancel.request",
        ["POST /api/v1/runtime/builds/install/{id}/resume"] = "runtime.build.install.resume.request",
        ["POST /api/v1/runtime/builds/rollback"] = "runtime.build.rollback.request",
        ["POST /api/v1/runtime/builds/reset"] = "runtime.build.reset.request",
        // External provider configuration is separate from connectivity and remote-egress opt-in.
        ["POST /api/v1/ai/backends/external"] = "provider.external.set.request",
        ["DELETE /api/v1/ai/backends/external"] = "provider.external.clear.request",
        ["POST /api/v1/ai/backends/remote-policy"] = "provider.remote.policy",
        ["POST /api/v1/ai/backends/cloud-fallback"] = "provider.cloud.set",
        ["DELETE /api/v1/ai/backends/cloud-fallback"] = "provider.cloud.delete",
        ["POST /api/v1/web/access"] = "browser.access.policy",
        ["DELETE /api/v1/web/access/sessions"] = "browser.sessions.revoke",
        ["POST /api/v1/web/access/sessions/revoke"] = "browser.session.revoke.request",
        ["POST /api/v1/web/access/sessions/restrict"] = "browser.session.restrict.request",
        // Owner decisions only: no code, approvals read, or evidence that code ran.
        ["POST /api/v1/chat/code/approvals/{id}/approve"] = "chat_code.approval.approve.request",
        ["POST /api/v1/chat/code/approvals/{id}/deny"] = "chat_code.approval.deny.request",
        ["POST /api/v1/orchestrator/tasks/{taskId}/computer-use/approve-once"] = ComputerUseApprovalAction,
        // A successful HTTP control request does not certify a background run.
        ["POST /api/v1/automations"] = "automation.create.request",
        ["POST /api/v1/automations/{id}/enabled"] = "automation.policy.request",
        ["DELETE /api/v1/automations/{id}"] = "automation.delete.request",
        ["POST /api/v1/automations/tick"] = "automation.tick.request",
        // Project orchestration mutations, never goals, repository roots or task contents.
        ["POST /api/v1/projects"] = "automation.project.create.request",
        ["POST /api/v1/projects/desktop"] = "automation.project.create_desktop.request",
        ["POST /api/v1/projects/{projectId}/tasks"] = "automation.project.attach_task.request",
        // User-owned media workflow registry changes, never graph contents or execution.
        ["POST /api/v1/media/workflows"] = "workflow.media.import.request",
        ["DELETE /api/v1/media/workflows/{id}"] = "workflow.media.delete.request",
        ["POST /api/v1/media/comfy-workflows"] = "workflow.comfy.save.request",
        ["DELETE /api/v1/media/comfy-workflows/{id}"] = "workflow.comfy.delete.request",
        ["POST /api/v1/workflows"] = "workflow.create.request",
        ["DELETE /api/v1/workflows/{id}"] = "workflow.delete.request",
        ["POST /api/v1/workflows/{id}/run"] = "workflow.run.request",
        // The recoverable control can enqueue work; its queue receipt lookup cannot.
        ["POST /api/v1/workflows/{id}/recoverable-run"] = "workflow.recoverable_run.request",
        ["POST /api/v1/system/stop-all"] = "automation.stop_all.request",
        ["POST /api/v1/system/resume-automations"] = "automation.resume_all.request",
        // These routes record an authorization/control request, not a research run or publication.
        ["POST /api/v1/workflows/goal-research/approvals"] = "goal.scope.approve.request",
        ["POST /api/v1/workflows/goal-research/draft-approvals"] = "goal.draft.approve.request",
        ["POST /api/v1/workflows/goal-research/draft-revisions"] = "goal.draft.revise.request",
        ["PUT /api/v1/workflows/goal-research/schedules/{revision}"] = "goal.schedule.policy.request",
        ["POST /api/v1/workflows/goal-research/schedules/{revision}/stop"] = "goal.run.stop.request",
        ["PUT /api/v1/workflows/goal-research/schedules/{revision}/phone"] = "goal.phone.access.request",
        ["POST /api/v1/workflows/goal-research/proposals/{proposalId}/review"] = "goal.proposal.review.request",
        ["PUT " + Workflow.GoalResearchEndpoints.MobileSchedules + "/{revision}"] = "goal.phone.schedule.request",
        ["POST " + Workflow.GoalResearchEndpoints.MobileSchedules + "/{revision}/stop"] = "goal.phone.stop.request",
        ["POST " + Workflow.GoalResearchEndpoints.MobileProposals] = "goal.phone.propose.request",
        ["POST /api/v1/remote/config"] = "remote.policy.request",
        ["POST /api/v1/remote/pair/start"] = "remote.pair.start.request",
        // Owner decisions about a pending request, not the phone's later token collection.
        ["POST /api/v1/remote/tunnel/pending/{id}/approve"] = "remote.tunnel.pairing.approve.request",
        ["POST /api/v1/remote/tunnel/pending/{id}/deny"] = "remote.tunnel.pairing.deny.request",
        ["POST /api/v2/remote/expired-pairings/remove"] = "remote.expired_pairing.remove.request",
        ["DELETE /api/v1/remote/devices/{id}"] = "remote.device.revoke.request",
        ["DELETE /api/v1/remote/devices"] = "remote.device.revoke_all.request",
        ["POST /api/v1/desktop/integrations/{id}/connect"] = "desktop.integration.connect.request",
        ["DELETE /api/v1/desktop/integrations/{id}"] = "desktop.integration.disconnect.request",
        ["POST " + LocalSourceRemovalRequest.Route] = "desktop.integration.disconnect.request",
        ["PUT /api/v1/desktop/integrations/{id}/read-policy"] = "desktop.integration.read_policy.request",
        // User/imported skill lifecycle and enablement are local registry control requests.
        ["POST /api/v1/skills"] = "skills.create_or_update.request",
        ["POST /api/v1/mobile/skills"] = "skills.mobile.create_or_update.request",
        ["POST /api/v1/skills/import"] = "skills.import.request",
        ["POST /api/v1/skills/{id}/enabled"] = "skills.enablement.request",
        ["DELETE /api/v1/skills/{id}"] = "skills.delete.request",
        ["POST /api/v1/skills/{id}/permissions"] = "skills.permissions.request",
        // Distinguish the fixed uninstall HTTP outcome from legacy plugin lifecycle events.
        ["DELETE /api/v2/plugins/{pluginId}/{version}"] = "plugin.uninstall.request",
        // The outcome records an owner request, not the publisher fingerprint or an uninstall.
        ["DELETE /api/v2/plugins/trusted-publishers/{fingerprint}"] = "plugin.publisher_trust.revoke.request",
        ["POST /api/v1/desktop/documents/output"] = "documents.output.policy",
        // The workspace save updates prompt/pin policy. Preserve the HTTP
        // outcome only: do not record template, sources, names or project ID.
        ["PUT /api/v1/projects/{projectId}/chat-settings"] = "documents.workspace_chat_settings.request",
        ["POST /api/v1/mcp/servers"] = "mcp.server.add",
        ["POST /api/v1/mcp/servers/{id}/allowed-tools"] = "mcp.tools.policy",
        ["DELETE /api/v1/mcp/servers/{id}"] = "mcp.server.delete",
        ["POST /api/v1/mcp/servers/{id}/enabled"] = "mcp.server.policy",
        ["POST /api/v1/mcp/servers/{id}/start"] = "mcp.server.start",
        ["POST /api/v1/mcp/servers/{id}/stop"] = "mcp.server.stop",
        ["POST /api/v1/mcp/servers/{id}/reload"] = "mcp.server.reload",
        ["POST /api/v1/mcp/servers/{id}/timeout"] = "mcp.server.timeout",
        ["POST /api/v1/group-chat"] = "group_chat.start",
        ["DELETE /api/v1/group-chat/{id}"] = "group_chat.delete",
        ["POST /api/v1/group-chat/{id}/regenerate/{index}"] = "group_chat.regenerate",
        ["POST /api/v1/group-chat/{id}/cancel"] = "group_chat.cancel",
        // Existing semantic events remain. These record the HTTP outcome even on refusal.
        ["POST /api/v2/roles/unpaired-grants/block"] = "role.unpaired_grant.block.request",
        ["PUT /api/v2/roles"] = "role.request",
        ["PUT " + SetReviewedCorporateDeviceRoleRequest.Route] = "role.reviewed_active_device.request",
        ["POST /api/v1/internet"] = "internet.request",
        ["POST /api/v1/apikeys"] = "apikey.create.request",
        ["DELETE /api/v1/apikeys/{id}"] = "apikey.revoke.request"
    };

    internal static IReadOnlyCollection<string> ReviewedRoutes => Actions.Keys;

    internal static string? ActionFor(string method, string? template) =>
        template != null && Actions.TryGetValue(method + " " + template, out string? action) ? action : null;

    internal static string Actor(string principal)
    {
        if (principal == "desktop") return "desktop";
        string kind = principal.StartsWith("device:", StringComparison.Ordinal) ? "device"
            : principal.StartsWith("web:", StringComparison.Ordinal) ? "web"
            : principal.StartsWith("apikey:", StringComparison.Ordinal) ? "apikey" : "unknown";
        if (kind == "unknown") return kind;
        // A role-policy web handle already holds the digest of the same
        // principal. Use that digest rather than creating a different actor.
        if (PrincipalRoleStore.IsWebPolicyHandle(principal))
            return "web:" + principal.Substring(PrincipalRoleStore.WebHandlePrefix.Length, 24);
        // Authentication has already established the principal. Store only a stable
        // pseudonymous fingerprint, not a credential or the raw session identifier.
        return kind + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(principal)))[..24].ToLowerInvariant();
    }

    internal static async Task InvokeAsync(HttpContext context, RequestDelegate next,
        Action<string, string, string> record)
    {
        if (context.Items["PaRuXOwner"] is not string principal)
        {
            await next(context);
            return;
        }

        string? template = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        string? action = ActionFor(context.Request.Method, template);
        // Only paired-device traffic is interpreted as Approve once by the
        // compatibility middleware; desktop task status updates are unrelated.
        if (action is null && string.Equals(template, LegacyTaskStatusTemplate, StringComparison.OrdinalIgnoreCase)
            && principal.StartsWith("device:", StringComparison.Ordinal) && principal.Length > "device:".Length
            && PairedDeviceEndpointPolicy.IsLegacyComputerUseApprovalPath(context.Request.Method, context.Request.Path))
            action = ComputerUseApprovalAction;
        if (action is null)
        {
            await next(context);
            return;
        }

        string outcome = "exception";
        try
        {
            await next(context);
            int status = context.Response.StatusCode;
            outcome = status is >= 200 and < 300
                ? (status == 202 ? "accepted" : "success")
                : status is 401 or 403 ? "denied" : "rejected";
            outcome += " http=" + status.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (OperationCanceledException)
        {
            outcome = "cancelled";
            throw;
        }
        finally
        {
            // Fixed vocabulary only. Do not mask an operation's original outcome
            // if its best-effort audit write fails.
            AuditLogService.RecordCompletedOperation(record, "http." + action, Actor(principal), outcome);
        }
    }
}
