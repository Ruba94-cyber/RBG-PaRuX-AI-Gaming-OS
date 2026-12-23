using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateAuditMiddlewareTests
{
    private static DefaultHttpContext Context(string method, string route, string principal = "desktop")
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Path = "/private-file-name";
        ctx.Request.QueryString = new QueryString("?token=secret");
        ctx.Request.Headers.Authorization = "Bearer secret-token";
        ctx.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("private prompt"));
        ctx.Response.Body = new MemoryStream();
        ctx.Items["PaRuXOwner"] = principal;
        ctx.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(route),
            0, EndpointMetadataCollection.Empty, route));
        return ctx;
    }

    [Theory]
    [InlineData(202, "accepted http=202")]
    [InlineData(204, "success http=204")]
    [InlineData(403, "denied http=403")]
    [InlineData(503, "rejected http=503")]
    public async Task Records_only_reviewed_action_pseudonymous_actor_and_outcome(int status, string outcome)
    {
        var ctx = Context("DELETE", "/api/v1/knowledge/sources/{id}", "device:private-id");
        var entries = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return Task.CompletedTask;
        }, (a, s, d) => entries.Add((a, s, d)));
        var entry = Assert.Single(entries);
        Assert.Equal("http.knowledge.source.delete", entry.Action);
        Assert.Equal(CorporateAuditMiddleware.Actor("device:private-id"), entry.Actor);
        Assert.StartsWith("device:", entry.Actor);
        Assert.DoesNotContain("private", entry.Actor);
        Assert.Equal(outcome, entry.Detail);
        Assert.Equal(0, ctx.Request.Body.Position);
    }

    [Theory]
    [InlineData("POST", "/api/v1/remote/config", "remote.policy.request", 403)]
    [InlineData("POST", "/api/v1/remote/pair/start", "remote.pair.start.request", 409)]
    [InlineData("DELETE", "/api/v1/remote/devices/{id}", "remote.device.revoke.request", 204)]
    [InlineData("DELETE", "/api/v1/remote/devices", "remote.device.revoke_all.request", 200)]
    [InlineData("POST", "/api/v1/web/access/sessions/revoke", "browser.session.revoke.request", 204)]
    [InlineData("POST", "/api/v1/web/access/sessions/revoke", "browser.session.revoke.request", 404)]
    [InlineData("POST", "/api/v1/web/access/sessions/restrict", "browser.session.restrict.request", 204)]
    [InlineData("POST", "/api/v1/web/access/sessions/restrict", "browser.session.restrict.request", 409)]
    [InlineData("POST", "/api/v1/desktop/integrations/{id}/connect", "desktop.integration.connect.request", 403)]
    [InlineData("DELETE", "/api/v1/desktop/integrations/{id}", "desktop.integration.disconnect.request", 204)]
    [InlineData("POST", "/api/v1/skills/{id}/permissions", "skills.permissions.request", 400)]
    public async Task Access_changes_log_only_the_reviewed_route_and_outcome(
        string method, string route, string action, int status)
    {
        var ctx = Context(method, route, "device:private-id");
        ctx.Request.RouteValues["id"] = "private-resource";
        var entries = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return Task.CompletedTask;
        }, (a, s, d) => entries.Add((a, s, d)));

        var entry = Assert.Single(entries);
        Assert.Equal("http." + action, entry.Action);
        Assert.Equal(CorporateAuditMiddleware.Actor("device:private-id"), entry.Actor);
        Assert.Equal((status < 300 ? "success" : status == 403 ? "denied" : "rejected") + " http=" + status,
            entry.Detail);
        Assert.DoesNotContain("private", entry.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", entry.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, ctx.Request.Body.Position);
    }

    [Theory]
    [InlineData("POST", "/api/v1/skills", "skills.create_or_update.request", 200)]
    [InlineData("POST", "/api/v1/skills/import", "skills.import.request", 409)]
    [InlineData("POST", "/api/v1/skills/{id}/enabled", "skills.enablement.request", 204)]
    [InlineData("DELETE", "/api/v1/skills/{id}", "skills.delete.request", 404)]
    public async Task Skill_lifecycle_requests_are_audited_without_manifest_or_identifier(
        string method, string route, string action, int status)
    {
        var ctx = Context(method, route);
        ctx.Request.RouteValues["id"] = "private-skill-name";
        var entries = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return Task.CompletedTask;
        }, (a, s, d) => entries.Add((a, s, d)));

        Assert.Equal(("http." + action, "desktop",
            (status < 300 ? "success" : "rejected") + " http=" + status), Assert.Single(entries));
        Assert.Equal(0, ctx.Request.Body.Position);
    }

    [Theory]
    [InlineData(200, "success http=200")]
    [InlineData(403, "denied http=403")]
    public async Task Mobile_skill_mutation_audits_only_session_fingerprint_and_http_outcome(
        int status, string outcome)
    {
        const string principal = "device:private-phone-id";
        var ctx = Context("POST", "/api/v1/mobile/skills", principal);
        var entries = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return Task.CompletedTask;
        }, (a, s, d) => entries.Add((a, s, d)));

        Assert.Equal(("http.skills.mobile.create_or_update.request", CorporateAuditMiddleware.Actor(principal),
            outcome), Assert.Single(entries));
        Assert.DoesNotContain("private", Assert.Single(entries).ToString(), StringComparison.Ordinal);
        Assert.Equal(0, ctx.Request.Body.Position);
    }

    [Theory]
    [InlineData("POST", "/api/v1/workflows/goal-research/approvals", "goal.scope.approve.request", 200)]
    [InlineData("POST", "/api/v1/workflows/goal-research/draft-approvals", "goal.draft.approve.request", 403)]
    [InlineData("POST", "/api/v1/workflows/goal-research/draft-revisions", "goal.draft.revise.request", 200)]
    [InlineData("PUT", "/api/v1/workflows/goal-research/schedules/{revision}", "goal.schedule.policy.request", 200)]
    [InlineData("POST", "/api/v1/workflows/goal-research/schedules/{revision}/stop", "goal.run.stop.request", 202)]
    [InlineData("PUT", "/api/v1/workflows/goal-research/schedules/{revision}/phone", "goal.phone.access.request", 400)]
    [InlineData("POST", "/api/v1/workflows/goal-research/proposals/{proposalId}/review", "goal.proposal.review.request", 404)]
    [InlineData("PUT", PaRuX.Server.Workflow.GoalResearchEndpoints.MobileSchedules + "/{revision}", "goal.phone.schedule.request", 403)]
    [InlineData("POST", PaRuX.Server.Workflow.GoalResearchEndpoints.MobileSchedules + "/{revision}/stop", "goal.phone.stop.request", 403)]
    [InlineData("POST", PaRuX.Server.Workflow.GoalResearchEndpoints.MobileProposals, "goal.phone.propose.request", 403)]
    public async Task Goal_controls_do_not_persist_workflow_inputs_or_assert_completion(
        string method, string route, string action, int status)
    {
        var ctx = Context(method, route, route.StartsWith("/api/v2/", StringComparison.Ordinal) ? "device:private-phone" : "desktop");
        ctx.Request.RouteValues["revision"] = "private-revision";
        ctx.Request.RouteValues["proposalId"] = "private-proposal";
        var entries = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return c.Response.WriteAsync("private result");
        }, (a, s, d) => entries.Add((a, s, d)));
        var entry = Assert.Single(entries);
        Assert.Equal("http." + action, entry.Action);
        Assert.Equal(status switch
        {
            200 => "success http=200", 202 => "accepted http=202",
            403 => "denied http=403", _ => "rejected http=" + status,
        }, entry.Detail);
        Assert.DoesNotContain("private", entry.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", entry.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, ctx.Request.Body.Position);
    }

    [Theory]
    [InlineData("POST", "/api/v1/automations", "automation.create.request", 200)]
    [InlineData("POST", "/api/v1/automations/{id}/enabled", "automation.policy.request", 403)]
    [InlineData("DELETE", "/api/v1/automations/{id}", "automation.delete.request", 204)]
    [InlineData("POST", "/api/v1/automations/tick", "automation.tick.request", 204)]
    [InlineData("POST", "/api/v1/workflows", "workflow.create.request", 400)]
    [InlineData("DELETE", "/api/v1/workflows/{id}", "workflow.delete.request", 404)]
    [InlineData("POST", "/api/v1/workflows/{id}/run", "workflow.run.request", 202)]
    [InlineData("POST", "/api/v1/workflows/{id}/recoverable-run", "workflow.recoverable_run.request", 200)]
    [InlineData("POST", "/api/v1/workflows/{id}/recoverable-run", "workflow.recoverable_run.request", 403)]
    [InlineData("POST", "/api/v1/workflows/{id}/recoverable-run", "workflow.recoverable_run.request", 409)]
    [InlineData("POST", "/api/v1/system/stop-all", "automation.stop_all.request", 200)]
    [InlineData("POST", "/api/v1/system/resume-automations", "automation.resume_all.request", 403)]
    public async Task Generic_workflow_controls_log_only_http_outcomes(
        string method, string route, string action, int status)
    {
        var ctx = Context(method, route, "device:private-id");
        ctx.Request.RouteValues["id"] = "private-workflow";
        var entries = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return status == 204 ? Task.CompletedTask : c.Response.WriteAsync("private result");
        }, (a, s, d) => entries.Add((a, s, d)));

        var entry = Assert.Single(entries);
        Assert.Equal("http." + action, entry.Action);
        Assert.Equal(CorporateAuditMiddleware.Actor("device:private-id"), entry.Actor);
        Assert.Equal(status switch
        {
            202 => "accepted http=202", 403 => "denied http=403",
            _ => (status < 300 ? "success" : "rejected") + " http=" + status,
        }, entry.Detail);
        Assert.DoesNotContain("private", entry.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", entry.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, ctx.Request.Body.Position);
    }

    [Fact]
    public async Task Read_only_workflow_views_and_goal_discovery_are_not_in_the_control_audit()
    {
        foreach (var (method, route) in new[]
        {
            ("GET", "/api/v1/automations"),
            ("GET", "/api/v1/automations/{id}"),
            ("GET", "/api/v1/workflows"),
            ("GET", "/api/v1/workflows/{id}"),
            ("POST", "/api/v1/workflows/{id}/queue-receipt"),
            ("POST", "/api/v1/workflows/goal-research/discover"),
            ("POST", "/api/v1/workflows/goal-research/read"),
            ("GET", "/api/v1/workflows/goal-research/schedules/{revision}"),
            ("GET", PaRuX.Server.Workflow.GoalResearchEndpoints.MobileSchedules + "/{revision}"),
        })
        {
            var ctx = Context(method, route);
            await CorporateAuditMiddleware.InvokeAsync(ctx, _ => Task.CompletedTask,
                (_, _, _) => throw new InvalidOperationException("A read was not part of the reviewed control set."));
        }
    }

    [Theory]
    [InlineData("PUT", "/api/v2/semantic-index/repositories", "repository.register", 200, "success http=200")]
    [InlineData("DELETE", "/api/v2/semantic-index/repositories/{alias}", "repository.unregister", 204, "success http=204")]
    [InlineData("DELETE", "/api/v2/semantic-index/repositories/{alias}", "repository.unregister", 403, "denied http=403")]
    [InlineData("POST", "/api/v2/semantic-index/sync", "sync", 409, "rejected http=409")]
    public async Task Semantic_index_audit_records_only_the_fixed_control_outcome(
        string method, string route, string action, int status, string outcome)
    {
        const string principal = "device:private-fixture";
        var ctx = Context(method, route, principal);
        ctx.Request.RouteValues["alias"] = "private-alias";
        var entries = new List<(string Action, string Actor, string Detail)>();

        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return status == 204 ? Task.CompletedTask : c.Response.WriteAsync("private repository root");
        }, (a, s, d) => entries.Add((a, s, d)));

        Assert.Equal(("http.semantic_index." + action + ".request", CorporateAuditMiddleware.Actor(principal), outcome),
            Assert.Single(entries));
        Assert.Equal(0, ctx.Request.Body.Position);
    }

    [Theory]
    [InlineData("GET", "/api/v2/semantic-index/repositories")]
    [InlineData("POST", "/api/v2/semantic-index/search")]
    [InlineData("DELETE", "/api/v2/semantic-index/repositories/{alias}/index")]
    [InlineData("POST", "/api/v2/semantic-index/sync/{alias}")]
    public void Semantic_index_reads_and_unreviewed_routes_are_not_audited(string method, string route)
    {
        Assert.Null(CorporateAuditMiddleware.ActionFor(method, route));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_corporate_http_pipeline_audits_semantic_index_controls(bool corporate)
    {
        string? originalMode = Environment.GetEnvironmentVariable(CorporateMode.EnvironmentVariable);
        string root = Directory.CreateTempSubdirectory("parux-audit-semantic-").FullName;
        string alias = "audit-fixture-" + Guid.NewGuid().ToString("N");
        try
        {
            // The server test assembly serializes collections and isolates every production data root.
            Environment.SetEnvironmentVariable(CorporateMode.EnvironmentVariable, corporate ? "1" : null);
            using var factory = new ApiSecurityTests.PaRuXFactory();
            using HttpClient client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(PaRuXHeaders.Token, factory.Services.GetRequiredService<ServerState>().Token);
            var audit = new AuditLogService();
            int previousCount = audit.ReviewRecent().Verification.Entries;
            const string repositories = "/api/v2/semantic-index/repositories";

            using var registered = await client.PutAsJsonAsync(repositories,
                new RegisterSemanticRepositoryRequest { Alias = alias, RepositoryRoot = root });
            Assert.Equal(HttpStatusCode.OK, registered.StatusCode);
            try
            {
                using var listed = await client.GetAsync(repositories);
                Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
            }
            finally
            {
                using var deleted = await client.DeleteAsync(repositories + "/" + alias + "?removeIndex=false");
                Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            }

            // A non-existent alias returns 404 before it can index any repository.
            using var refused = await client.PostAsJsonAsync("/api/v2/semantic-index/sync",
                new SemanticIndexSyncRequest { Aliases = [alias] });
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
            using var anonymous = factory.CreateClient();
            using var unauthenticated = await anonymous.DeleteAsync(repositories + "/" + alias);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

            AuditReviewedSnapshot snapshot = audit.ReviewRecent();
            Assert.True(snapshot.Verification.Intact);
            var entries = snapshot.Recent
                .Where(entry => entry.Sequence > previousCount &&
                    entry.Action.StartsWith("http.semantic_index.", StringComparison.Ordinal))
                .OrderBy(entry => entry.Sequence)
                .Select(entry => (entry.Action, entry.Subject, entry.Detail))
                .ToArray();

            if (corporate)
            {
                Assert.Equal(new[]
                {
                    ("http.semantic_index.repository.register.request", "desktop", "success http=200"),
                    ("http.semantic_index.repository.unregister.request", "desktop", "success http=204"),
                    ("http.semantic_index.sync.request", "desktop", "rejected http=404"),
                }, entries);
            }
            else
            {
                Assert.Empty(entries);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(CorporateMode.EnvironmentVariable, originalMode);
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("POST", "/api/v1/models/library/import", "import", 200, "success http=200")]
    [InlineData("DELETE", "/api/v1/models/library/{fileName}", "delete", 403, "denied http=403")]
    [InlineData("POST", "/api/v1/models/library/{fileName}/alias", "alias", 404, "rejected http=404")]
    public async Task Model_library_audit_never_records_identifying_request_data(
        string method, string route, string action, int status, string outcome)
    {
        const string principal = "device:private-fixture";
        var ctx = Context(method, route, principal);
        ctx.Request.RouteValues["fileName"] = "private-model.gguf";
        var entries = new List<(string Action, string Actor, string Detail)>();

        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return c.Response.WriteAsync("private local alias and source path");
        }, (a, s, d) => entries.Add((a, s, d)));

        Assert.Equal(("http.model.library." + action + ".request", CorporateAuditMiddleware.Actor(principal), outcome),
            Assert.Single(entries));
        Assert.Equal(0, ctx.Request.Body.Position);
    }

    [Theory]
    [InlineData("GET", "/api/v1/models/library")]
    [InlineData("GET", "/api/v1/models/library/split-sets")]
    [InlineData("GET", "/api/v1/models/downloads")]
    [InlineData("POST", "/api/v1/models/library/{fileName}/alias/preview")]
    public void Model_library_reads_and_unreviewed_routes_are_not_audited(string method, string route)
    {
        Assert.Null(CorporateAuditMiddleware.ActionFor(method, route));
    }

    // f52055ff8 made transfer starts audited; the reviewed folder routes replaced audited Desktop controls.
    [Theory]
    [InlineData("/api/v1/models/downloads", "model.transfer.start.request")]
    [InlineData("/api/v1/knowledge/sources/{id}/index-reviewed", "knowledge.index")]
    [InlineData("/api/v1/knowledge/sources/{id}/control-reviewed", "knowledge.index.control")]
    public void Owner_control_posts_stay_audited(string route, string action) =>
        Assert.Equal(action, CorporateAuditMiddleware.ActionFor("POST", route));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_corporate_http_pipeline_audits_model_library_controls(bool corporate)
    {
        string? originalMode = Environment.GetEnvironmentVariable(CorporateMode.EnvironmentVariable);
        string root = Directory.CreateTempSubdirectory("parux-audit-model-").FullName;
        const string library = "/api/v1/models/library";
        const string managedName = "synthetic-managed.gguf";
        try
        {
            Environment.SetEnvironmentVariable(CorporateMode.EnvironmentVariable, corporate ? "1" : null);
            string models = Path.Combine(root, "library");
            string source = Path.Combine(root, "synthetic-source.gguf");
            byte[] bytes = new byte[64 * 1024];
            "GGUF"u8.CopyTo(bytes);
            await File.WriteAllBytesAsync(source, bytes);
            using var modelScope = ModelDownloadService.UseModelsDirectoryForTests(models);
            using var factory = new ApiSecurityTests.PaRuXFactory();
            // The production model-root test seam is AsyncLocal: carry it into the in-process request.
            factory.Server.PreserveExecutionContext = true;
            using HttpClient client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(PaRuXHeaders.Token, factory.Services.GetRequiredService<ServerState>().Token);
            var audit = new AuditLogService();
            int previousCount = audit.ReviewRecent().Verification.Entries;

            using var imported = await client.PostAsJsonAsync(library + "/import",
                new ImportManagedModelRequest { SourcePath = source, FileName = managedName });
            Assert.Equal(HttpStatusCode.OK, imported.StatusCode);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(models, managedName)));
            using var aliased = await client.PostAsJsonAsync(library + "/" + managedName + "/alias",
                new SetManagedModelAliasRequest { Alias = "synthetic alias" });
            Assert.Equal(HttpStatusCode.OK, aliased.StatusCode);
            using var listed = await client.GetAsync(library);
            Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
            using var refused = await client.DeleteAsync(library + "/absent-fixture.gguf");
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
            using var anonymous = factory.CreateClient();
            using var unauthenticated = await anonymous.DeleteAsync(library + "/" + managedName);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(source));
            Assert.True(File.Exists(Path.Combine(models, managedName)));

            AuditReviewedSnapshot snapshot = audit.ReviewRecent();
            Assert.True(snapshot.Verification.Intact);
            var entries = snapshot.Recent
                .Where(entry => entry.Sequence > previousCount &&
                    entry.Action.StartsWith("http.model.library.", StringComparison.Ordinal))
                .OrderBy(entry => entry.Sequence)
                .Select(entry => (entry.Action, entry.Subject, entry.Detail))
                .ToArray();

            if (corporate)
            {
                Assert.Equal(new[]
                {
                    ("http.model.library.import.request", "desktop", "success http=200"),
                    ("http.model.library.alias.request", "desktop", "success http=200"),
                    ("http.model.library.delete.request", "desktop", "rejected http=404"),
                }, entries);
            }
            else
            {
                Assert.Empty(entries);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(CorporateMode.EnvironmentVariable, originalMode);
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("POST", "/api/v1/models/roles/{role}", "set", 200, "success http=200")]
    [InlineData("POST", "/api/v1/models/roles/{role}/reset", "reset", 409, "rejected http=409")]
    [InlineData("POST", "/api/v1/models/corporate-chat-recovery", "packaged_recovery", 200, "success http=200")]
    [InlineData("POST", "/api/v1/models/corporate-chat-recovery", "packaged_recovery", 409, "rejected http=409")]
    [InlineData("POST", "/api/v1/models/roles/{role}/adapter", "adapter_set", 400, "rejected http=400")]
    [InlineData("DELETE", "/api/v1/models/roles/{role}/adapter", "adapter_clear", 403, "denied http=403")]
    public async Task Model_role_binding_audits_only_the_http_outcome(
        string method, string route, string action, int status, string outcome)
    {
        var ctx = Context(method, route);
        ctx.Request.RouteValues["role"] = "synthetic-private-role";
        var entries = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return c.Response.WriteAsync("private result with adapter id or path");
        }, (a, s, d) => entries.Add((a, s, d)));

        var entry = Assert.Single(entries);
        Assert.Equal(("http.model.role_binding." + action + ".request", "desktop", outcome), entry);
        Assert.Equal(AuditHistoryCategory.Models, AuditHistoryCategoryClassifier.Classify(entry.Action));
        Assert.Equal(0, ctx.Request.Body.Position);
    }

    [Theory]
    [InlineData("PUT", "/api/v1/models/candidate-utility/policy/configure", "configure", 200, "success http=200")]
    [InlineData("PUT", "/api/v1/models/candidate-utility/policy/configure", "configure", 409, "rejected http=409")]
    [InlineData("DELETE", "/api/v1/models/candidate-utility/policy", "clear", 200, "success http=200")]
    [InlineData("DELETE", "/api/v1/models/candidate-utility/policy", "clear", 403, "denied http=403")]
    public async Task Candidate_utility_policy_controls_record_only_the_http_outcome(
        string method, string route, string action, int status, string outcome)
    {
        var ctx = Context(method, route);
        ctx.Request.RouteValues["id"] = "synthetic-private-file";
        var entries = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return c.Response.WriteAsync("private policy fingerprint and measurements");
        }, (a, s, d) => entries.Add((a, s, d)));

        var entry = Assert.Single(entries);
        Assert.Equal(("http.model.utility_policy." + action + ".request", "desktop", outcome), entry);
        Assert.Equal(AuditHistoryCategory.Models, AuditHistoryCategoryClassifier.Classify(entry.Action));
        Assert.Equal(0, ctx.Request.Body.Position);
    }

    [Theory]
    [InlineData("GET", "/api/v1/models/candidate-utility/policy")]
    [InlineData("GET", "/api/v1/models/candidate-utility/policy/context")]
    [InlineData("PUT", "/api/v1/models/candidate-utility/policy")]
    [InlineData("POST", "/api/v1/models/candidate-utility/compare")]
    [InlineData("POST", "/api/v1/models/candidate-utility/verified-speed")]
    public void Candidate_utility_reads_and_the_retired_nonmutating_write_are_not_audited(string method, string route) =>
        Assert.Null(CorporateAuditMiddleware.ActionFor(method, route));

    [Theory]
    [InlineData("GET", "/api/v1/models/roles")]
    [InlineData("POST", "/api/v1/models/roles/auto-assign")]
    [InlineData("DELETE", "/api/v1/models/roles/{role}")]
    [InlineData("POST", "/api/v1/models/roles/standard")]
    public async Task No_model_role_binding_audit_for_preview_or_unregistered_shapes(string method, string route)
    {
        var ctx = Context(method, route);
        int writes = 0, reached = 0;
        await CorporateAuditMiddleware.InvokeAsync(ctx, _ =>
        {
            reached++;
            return Task.CompletedTask;
        }, (_, _, _) => writes++);
        Assert.Equal(1, reached);
        Assert.Equal(0, writes);
    }

    [Theory]
    [InlineData(200, "success http=200")]
    [InlineData(400, "rejected http=400")]
    [InlineData(403, "denied http=403")]
    [InlineData(404, "rejected http=404")]
    public async Task Plugin_uninstall_http_audit_omits_installation_identifiers(int status, string outcome)
    {
        const string route = "/api/v2/plugins/{pluginId}/{version}";
        var ctx = Context("DELETE", route, "device:private-owner");
        ctx.Request.RouteValues["pluginId"] = "synthetic-private-plugin";
        ctx.Request.RouteValues["version"] = "42.7.9";
        var entries = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return c.Response.WriteAsync("private result");
        }, (a, s, d) => entries.Add((a, s, d)));

        var entry = Assert.Single(entries);
        Assert.Equal(("http.plugin.uninstall.request",
            CorporateAuditMiddleware.Actor("device:private-owner"), outcome), entry);
        Assert.DoesNotContain("private", entry.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("42.7.9", entry.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", entry.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, ctx.Request.Body.Position);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Absent_plugin_uninstall_is_audited_only_for_the_corporate_owner(bool corporate)
    {
        string? originalMode = Environment.GetEnvironmentVariable(CorporateMode.EnvironmentVariable);
        const string plugins = "/api/v2/plugins";
        string missing = plugins + "/audit-fixture-" + Guid.NewGuid().ToString("N") + "/42.7.9";
        try
        {
            Environment.SetEnvironmentVariable(CorporateMode.EnvironmentVariable, corporate ? "1" : null);
            using var factory = new ApiSecurityTests.PaRuXFactory();
            using HttpClient client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(PaRuXHeaders.Token, factory.Services.GetRequiredService<ServerState>().Token);
            var audit = new AuditLogService();
            int previousCount = audit.ReviewRecent().Verification.Entries;
            using var listed = await client.GetAsync(plugins);
            Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
            using var refused = await client.DeleteAsync(missing);
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
            using var anonymous = factory.CreateClient();
            using var denied = await anonymous.DeleteAsync(missing);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

            var snapshot = audit.ReviewRecent();
            Assert.True(snapshot.Verification.Intact);
            var entries = snapshot.Recent.Where(entry => entry.Sequence > previousCount &&
                entry.Action.StartsWith("http.plugin.", StringComparison.Ordinal)).ToArray();
            if (corporate)
            {
                var entry = Assert.Single(entries);
                Assert.Equal(("http.plugin.uninstall.request", "desktop", "rejected http=404"),
                    (entry.Action, entry.Subject, entry.Detail));
            }
            else
                Assert.Empty(entries);
        }
        finally
        {
            Environment.SetEnvironmentVariable(CorporateMode.EnvironmentVariable, originalMode);
        }
    }

    [Theory]
    [InlineData(204, "success http=204")]
    [InlineData(403, "denied http=403")]
    [InlineData(404, "rejected http=404")]
    public async Task Publisher_revocation_audits_only_the_request_outcome(int status, string outcome)
    {
        const string route = "/api/v2/plugins/trusted-publishers/{fingerprint}";
        const string fingerprint = "synthetic-fingerprint";
        var ctx = Context("DELETE", route, "device:private-id");
        ctx.Request.RouteValues["fingerprint"] = fingerprint;
        var entries = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return Task.CompletedTask;
        }, (a, s, d) => entries.Add((a, s, d)));

        Assert.Equal(("http.plugin.publisher_trust.revoke.request",
            CorporateAuditMiddleware.Actor("device:private-id"), outcome), Assert.Single(entries));
        Assert.DoesNotContain(fingerprint, entries[0].ToString(), StringComparison.Ordinal);
        Assert.Equal(0, ctx.Request.Body.Position);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Publisher_trust_listing_is_not_audited_and_absent_revocation_is_corporate_only(bool corporate)
    {
        string? originalMode = Environment.GetEnvironmentVariable(CorporateMode.EnvironmentVariable);
        const string route = "/api/v2/plugins/trusted-publishers";
        try
        {
            Environment.SetEnvironmentVariable(CorporateMode.EnvironmentVariable, corporate ? "1" : null);
            using var factory = new ApiSecurityTests.PaRuXFactory();
            using HttpClient client = factory.CreateClient();
            client.DefaultRequestHeaders.Add(PaRuXHeaders.Token, factory.Services.GetRequiredService<ServerState>().Token);
            var audit = new AuditLogService();
            int previousCount = audit.ReviewRecent().Verification.Entries;
            string absent = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");

            using var listed = await client.GetAsync(route);
            Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
            using var revoked = await client.DeleteAsync(route + "/" + absent);
            Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
            using var anonymous = factory.CreateClient();
            using var refused = await anonymous.DeleteAsync(route + "/" + absent);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            var snapshot = audit.ReviewRecent();
            Assert.True(snapshot.Verification.Intact);
            var entries = snapshot.Recent.Where(entry => entry.Sequence > previousCount &&
                entry.Action.StartsWith("http.plugin.", StringComparison.Ordinal)).ToArray();
            if (corporate)
            {
                var entry = Assert.Single(entries);
                Assert.Equal(("http.plugin.publisher_trust.revoke.request", "desktop", "rejected http=404"),
                    (entry.Action, entry.Subject, entry.Detail));
            }
            else
                Assert.Empty(entries);
        }
        finally
        {
            Environment.SetEnvironmentVariable(CorporateMode.EnvironmentVariable, originalMode);
        }
    }

    [Fact]
    public async Task Exception_and_cancellation_are_recorded_without_exception_message()
    {
        var ctx = Context("POST", "/api/v1/backup/import");
        var details = new List<string>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => CorporateAuditMiddleware.InvokeAsync(
            ctx, _ => throw new InvalidOperationException("private file"), (_, _, detail) => details.Add(detail)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CorporateAuditMiddleware.InvokeAsync(
            ctx, _ => throw new OperationCanceledException("private token"), (_, _, detail) => details.Add(detail)));
        Assert.Equal(new[] { "exception", "cancelled" }, details);
    }

    [Fact]
    public async Task Unknown_routes_and_unclassified_principals_are_not_logged()
    {
        var ctx = Context("POST", "/api/v1/chat/completions");
        int writes = 0, reached = 0;
        Task Next(HttpContext _) { reached++; return Task.CompletedTask; }
        await CorporateAuditMiddleware.InvokeAsync(ctx, Next, (_, _, _) => writes++);
        var anonymous = Context("POST", "/api/v1/backup/import");
        anonymous.Items.Remove("PaRuXOwner");
        await CorporateAuditMiddleware.InvokeAsync(anonymous, Next, (_, _, _) => writes++);
        Assert.Equal(2, reached);
        Assert.Equal(0, writes);
    }

    [Fact]
    public void Reviewed_routes_exist_in_the_registered_application()
    {
        using var factory = new ApiSecurityTests.PaRuXFactory();
        var actual = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>().SelectMany(e =>
                (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? Array.Empty<string>())
                    .Select(m => m + " " + e.RoutePattern.RawText))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Empty(CorporateAuditMiddleware.ReviewedRoutes.Where(r => !actual.Contains(r)));
    }
}
