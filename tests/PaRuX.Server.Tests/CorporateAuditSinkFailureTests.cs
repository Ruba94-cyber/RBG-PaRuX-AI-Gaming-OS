using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateAuditSinkFailureTests
{
    [Theory]
    [InlineData(204, "success http=204")]
    [InlineData(403, "denied http=403")]
    public async Task An_unavailable_audit_sink_cannot_replace_the_actual_HTTP_status(int status, string outcome)
    {
        DefaultHttpContext request = ReviewedRoleRequest();
        long failuresBefore = AuditLogService.ObservedWriteFailureCount;
        var auditAttempts = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(request, context =>
        {
            context.Response.StatusCode = status;
            return Task.CompletedTask;
        }, (action, subject, detail) =>
        {
            auditAttempts.Add((action, subject, detail));
            throw new IOException("Synthetic audit sink failure.");
        });

        Assert.Equal(status, request.Response.StatusCode);
        Assert.Equal(("http.role.request", "desktop", outcome), Assert.Single(auditAttempts));
        Assert.True(AuditLogService.ObservedWriteFailureCount > failuresBefore);
    }

    [Theory]
    [InlineData(false, "exception")]
    [InlineData(true, "cancelled")]
    public async Task An_unavailable_audit_sink_preserves_the_original_failure_instance(bool cancelled, string outcome)
    {
        Exception original = cancelled ? new OperationCanceledException("Synthetic request cancellation.")
            : new InvalidOperationException("Synthetic request failure.");
        long failuresBefore = AuditLogService.ObservedWriteFailureCount;
        var auditAttempts = new List<(string Action, string Actor, string Detail)>();
        Exception? observed = await Record.ExceptionAsync(() =>
            CorporateAuditMiddleware.InvokeAsync(ReviewedRoleRequest(), _ => Task.FromException(original),
                (action, subject, detail) =>
                {
                    auditAttempts.Add((action, subject, detail));
                    throw new InvalidOperationException("Synthetic audit sink failure.");
                }));

        Assert.Same(original, observed);
        Assert.Equal(("http.role.request", "desktop", outcome), Assert.Single(auditAttempts));
        Assert.True(AuditLogService.ObservedWriteFailureCount > failuresBefore);
    }

    [Fact]
    public void A_durable_role_restriction_stays_applied_without_replaying_the_failed_audit_attempt()
    {
        var directory = Directory.CreateTempSubdirectory("parux-role-audit-sink-");
        try
        {
            const string target = "device:fixture";
            string path = Path.Combine(directory.FullName, "principal-roles.json");
            var attempted = new List<(string Action, string Actor, string Detail)>();
            var store = new PrincipalRoleStore(path, corporate: true,
                recordAudit: (action, actor, detail) =>
                {
                    attempted.Add((action, actor, detail));
                    if (detail.EndsWith("to=viewer", StringComparison.Ordinal))
                        throw new IOException("Synthetic audit sink failure.");
                });
            Assert.Null(store.SetAsDesktopOwner(target, PrincipalRoles.Operator, PrincipalRoles.Blocked));
            long failuresBefore = AuditLogService.ObservedWriteFailureCount;
            Assert.Null(store.SetAsDesktopOwner(target, PrincipalRoles.Viewer, PrincipalRoles.Operator));
            Assert.Equal(PrincipalRoles.Viewer, new PrincipalRoleStore(path, corporate: true).RoleOf(target));
            Assert.True(AuditLogService.ObservedWriteFailureCount > failuresBefore);

            Assert.Null(store.SetAsDesktopOwner(target, PrincipalRoles.Blocked, PrincipalRoles.Viewer));
            Assert.Equal(PrincipalRoles.Blocked, new PrincipalRoleStore(path, corporate: true).RoleOf(target));
            string actor = CorporateAuditMiddleware.Actor(target);
            Assert.Equal(new[]
            {
                ("role.set", "desktop", $"target={actor} from=blocked to=operator"),
                ("role.set", "desktop", $"target={actor} from=operator to=viewer"),
                ("role.set", "desktop", $"target={actor} from=viewer to=blocked")
            }, attempted);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static DefaultHttpContext ReviewedRoleRequest()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Put;
        context.Items["PaRuXOwner"] = "desktop";
        context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/api/v2/roles"),
            0, EndpointMetadataCollection.Empty, "Reviewed role request fixture."));
        return context;
    }
}
