using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RoleAuditReviewTextTests
{
    private const string Digest = "abcdef012345abcdef012345";

    [Theory]
    [InlineData("device", false, "Paired device: Operator → Viewer")]
    [InlineData("device", true, "Dispositivo abbinato: Operatore → Sola lettura")]
    [InlineData("web", false, "Browser session: Operator → Viewer")]
    [InlineData("web", true, "Sessione browser: Operatore → Sola lettura")]
    public void Reviewed_transition_explains_the_exact_change_without_identifiers(string kind, bool italian, string expected)
    {
        var row = Row($"target={kind}:{Digest} from=operator to=viewer");
        Assert.Equal(expected, RoleAuditReviewText.Format(row, checkpointMatched: true, italian));
        Assert.Null(RoleAuditReviewText.Format(row, checkpointMatched: false, italian));
    }

    [Theory]
    [InlineData("target=device:private-identifier from=operator to=viewer")]
    [InlineData("target=web:" + Digest + " from=operator to=viewer extra=private")]
    [InlineData("target=device:" + Digest + " from=admin to=viewer")]
    [InlineData("target=web:" + Digest + " from=operator to=operator")]
    [InlineData("target=web:" + Digest + " from=operator  to=viewer")]
    public void Unrecognized_details_are_not_rendered(string detail) =>
        Assert.Null(RoleAuditReviewText.Format(Row(detail), checkpointMatched: true, italian: false));

    [Theory]
    [InlineData("http.role.request", "desktop")]
    [InlineData("role.set", "device")]
    public void Other_actions_or_subjects_do_not_get_transition_labels(string action, string subject)
    {
        AuditEntry row = Row($"target=device:{Digest} from=blocked to=viewer");
        row.Action = action;
        row.Subject = subject;
        Assert.Null(RoleAuditReviewText.Format(row, checkpointMatched: true, italian: false));
    }

    [Theory]
    [InlineData(202, false, "Request accepted (HTTP 202)")]
    [InlineData(202, true, "Richiesta accettata (HTTP 202)")]
    [InlineData(200, false, "Request succeeded (HTTP 200)")]
    [InlineData(204, true, "Richiesta riuscita (HTTP 204)")]
    [InlineData(401, true, "Richiesta negata (HTTP 401)")]
    [InlineData(403, false, "Request denied (HTTP 403)")]
    [InlineData(409, false, "Request rejected (HTTP 409)")]
    [InlineData(503, true, "Richiesta rifiutata (HTTP 503)")]
    public async Task Verified_HTTP_outcomes_are_explained_without_raw_fields(
        int status, bool italian, string expected)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-audit-outcome-");
        try
        {
            var audit = new AuditLogService(Path.Combine(temp.FullName, "audit.jsonl"));
            DefaultHttpContext request = RoleRequest();
            await CorporateAuditMiddleware.InvokeAsync(request, context =>
            {
                context.Response.StatusCode = status;
                return Task.CompletedTask;
            }, (action, subject, detail) => audit.Append(action, subject, detail));

            var reviewed = audit.ReviewRecent(ActivityLogReviewWindow.Limit);
            Assert.True(ActivityLogReviewWindow.MatchesRecentSnapshot(reviewed));
            Assert.True(reviewed.Verification.Checkpointed);
            AuditEntry entry = Assert.Single(reviewed.Recent);
            Assert.Equal("http.role.request", entry.Action);
            string? detail = RoleAuditReviewText.Format(entry, reviewed.Verification.Checkpointed, italian);
            Assert.Equal(expected, detail);
            Assert.DoesNotContain("private-canary", detail!, StringComparison.Ordinal);
            Assert.DoesNotContain(entry.Subject, detail!, StringComparison.Ordinal);
            Assert.Null(RoleAuditReviewText.Format(Assert.Single(audit.Recent()), checkpointMatched: false, italian));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true, false, "Request cancelled")]
    [InlineData(true, true, "Richiesta annullata")]
    [InlineData(false, false, "Request ended with an error")]
    [InlineData(false, true, "Richiesta terminata con errore")]
    public async Task Verified_interrupted_requests_do_not_render_exception_or_endpoint_text(
        bool cancelled, bool italian, string expected)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-audit-outcome-");
        try
        {
            var audit = new AuditLogService(Path.Combine(temp.FullName, "audit.jsonl"));
            Exception error = cancelled ? new OperationCanceledException("private-canary") :
                new InvalidOperationException("private-canary");
            await Assert.ThrowsAnyAsync<Exception>(() => CorporateAuditMiddleware.InvokeAsync(RoleRequest(),
                _ => Task.FromException(error), (action, subject, detail) => audit.Append(action, subject, detail)));
            var reviewed = audit.ReviewRecent(ActivityLogReviewWindow.Limit);
            Assert.True(reviewed.Verification.Checkpointed);
            AuditEntry entry = Assert.Single(reviewed.Recent);
            Assert.Equal(expected, RoleAuditReviewText.Format(entry, reviewed.Verification.Checkpointed, italian));
            Assert.DoesNotContain("private-canary", entry.Detail, StringComparison.Ordinal);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("http.role.request", "success http=202")]
    [InlineData("http.role.request", "accepted http=200")]
    [InlineData("http.role.request", "denied http=404")]
    [InlineData("http.role.request", "rejected http=403")]
    [InlineData("http.role.request", "denied http=403 private-canary")]
    [InlineData("http.role.request", "denied http=403 ")]
    [InlineData("http.role.request", "success http=+20")]
    [InlineData("http.role.request", "success http=٢٠٠")]
    [InlineData("http.role.request", "rejected http=999")]
    [InlineData("http.role.request", "exception private-canary")]
    [InlineData("http.role.request", "cancelled http=403")]
    [InlineData("http.role..request", "success http=200")]
    [InlineData("http.role", "success http=200")]
    [InlineData("http.Role.request", "success http=200")]
    [InlineData("non-http.role.request", "success http=200")]
    [InlineData("http.unknown.request", "success http=200")]
    public void Ambiguous_or_non_outcome_details_stay_hidden(string action, string detail)
    {
        var entry = new AuditEntry { Action = action, Subject = "desktop", Detail = detail };
        Assert.Null(RoleAuditReviewText.Format(entry, checkpointMatched: true, italian: false));
        Assert.Null(RoleAuditReviewText.Format(entry, checkpointMatched: true, italian: true));
    }

    private static DefaultHttpContext RoleRequest()
    {
        var request = new DefaultHttpContext();
        request.Request.Method = HttpMethods.Put;
        request.Request.Path = "/api/v2/roles";
        request.Request.QueryString = new QueryString("?value=private-canary");
        request.Items["PaRuXOwner"] = "desktop";
        request.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse("/api/v2/roles"),
            0, EndpointMetadataCollection.Empty, "private-canary"));
        return request;
    }

    [Theory]
    [InlineData(true, 101, 100, false, "Only the most recent entries are shown.")]
    [InlineData(true, 101, 100, true, "Sono mostrate solo le voci più recenti.")]
    [InlineData(true, 100, 100, false, null)]
    [InlineData(false, 101, 100, false, null)]
    [InlineData(true, 0, 0, false, null)]
    public void Expanded_review_labels_only_successful_truncated_windows(
        bool intact, int total, int shown, bool italian, string? expected)
    {
        Assert.InRange(ActivityLogReviewWindow.Limit, 16, 500);
        Assert.Equal(expected, ActivityLogReviewWindow.OmittedEntriesNotice(
            new AuditVerification { Intact = intact, Entries = total }, shown, italian));
    }

    [Theory]
    [InlineData(false, 20, 7L, false, "First mismatch at entry 7.")]
    [InlineData(false, 20, 21L, true, "Prima discrepanza alla voce 21.")]
    [InlineData(false, 0, 1L, false, "First mismatch at entry 1.")]
    [InlineData(false, 20, 22L, false, null)]
    [InlineData(false, 20, 0L, false, null)]
    [InlineData(false, 0, null, false, null)]
    [InlineData(true, 20, 7L, false, null)]
    public void Audit_failure_position_requires_a_bounded_mismatch_from_the_failed_snapshot(
        bool intact, int total, long? position, bool italian, string? expected)
    {
        var result = new AuditVerification
        {
            Intact = intact, Entries = total, FirstBrokenSequence = position, Message = "synthetic private detail"
        };
        Assert.Equal(expected, ActivityLogReviewWindow.FailurePositionNotice(result, italian));
    }

    private static AuditEntry Row(string detail) => new() { Action = "role.set", Subject = "desktop", Detail = detail };
}
