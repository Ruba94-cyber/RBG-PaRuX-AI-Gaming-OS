using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeIndexRunControlTests
{
    private static readonly Guid Current = Guid.Parse("da2b94ec-729d-4c12-9a9b-176ba68c5be0");
    private static readonly Guid Replaced = Guid.Parse("754702c9-4b86-4110-ba3c-6e3462eac649");

    [Theory]
    [InlineData("running", true)]
    [InlineData("paused", true)]
    [InlineData("done", false)]
    [InlineData("cancelled", false)]
    [InlineData("unknown", false)]
    public void Stop_is_available_only_for_an_exact_live_observation(string state, bool available)
    {
        Assert.Equal(available, KnowledgeIndexRunControl.CanShowStop(state, Current));
        Assert.False(KnowledgeIndexRunControl.CanShowStop(state, null));
        Assert.False(KnowledgeIndexRunControl.CanShowStop(state, Guid.Empty));
    }

    [Fact]
    public void A_bound_request_cannot_stop_a_replacement_but_legacy_callers_retain_compatibility()
    {
        Assert.True(KnowledgeIndexRunControl.MatchesCurrent(Current, Current));
        Assert.False(KnowledgeIndexRunControl.MatchesCurrent(Replaced, Current));
        Assert.False(KnowledgeIndexRunControl.MatchesCurrent(Guid.Empty, Current));
        Assert.True(KnowledgeIndexRunControl.MatchesCurrent(null, Current));
    }

    [Theory]
    [InlineData("running", true, true)]
    [InlineData("paused", true, true)]
    [InlineData("paused", false, false)]
    [InlineData("cancelled", true, false)]
    [InlineData("done", true, false)]
    public void A_paused_stop_keeps_polling_only_for_the_acknowledged_revision(string state, bool matches, bool poll)
    {
        Guid pending = matches ? Current : Replaced;
        Assert.Equal(poll, KnowledgeIndexRunControl.ShouldPoll(state, Current, pending));
        Assert.False(KnowledgeIndexRunControl.ShouldPoll("paused", Current, null));
        Assert.False(KnowledgeIndexRunControl.ShouldPoll("paused", null, pending));
    }

    [Fact]
    public void Production_clients_use_a_distinct_owner_route_and_the_service_compares_inside_its_job_lock()
    {
        string server = Source("src/PaRuX.Server/Knowledge/KnowledgeService.cs");
        int start = server.IndexOf("private bool ControlFolderJob(", StringComparison.Ordinal);
        int gate = server.IndexOf("lock (_folderJobGate)", start, StringComparison.Ordinal);
        int compare = server.IndexOf("MatchesCurrent(expectedRevision, job.Revision)", start, StringComparison.Ordinal);
        int action = server.IndexOf("control(job)", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && start < gate && gate < compare && compare < action);
        const string route = "app.MapPost(\"/api/v1/knowledge/sources/{id}/cancel-run\"";
        int endpoint = server.IndexOf(route, StringComparison.Ordinal);
        int nextEndpoint = server.IndexOf("app.MapGet(", endpoint, StringComparison.Ordinal);
        Assert.Contains("svc.CancelRun(id, revision)", server[endpoint..nextEndpoint]);
        Assert.Contains("RequireDesktopOwner()", server[endpoint..nextEndpoint]);

        string client = Source("src/PaRuX.App/Services/KnowledgeClient.cs");
        Assert.Contains("/cancel-run?revision=", client);
    }

    [Fact]
    public void Only_the_owner_status_can_expose_a_no_store_run_revision()
    {
        string source = Source("src/PaRuX.Server/Knowledge/KnowledgeSourceStatusResponse.cs");
        Assert.Contains("!DesktopOwnerRouteExtensions.IsDesktopOwner(context)", source);
        Assert.Contains("job with { ControlRevision = null }", source);
        Assert.Contains("if (job?.ControlRevision is not null) context.Response.Headers.CacheControl = \"no-store\";", source);
    }

    [Fact]
    public void Folder_acknowledgement_is_fenced_to_the_same_current_row_and_does_not_claim_settlement()
    {
        string source = Source("src/PaRuX.App/Views/DocumentSearchView.cs");
        // f4cb6ca90: Stop, Pause and Resume share one reviewed request bound to the displayed Core and run.
        int start = source.IndexOf("bool OwnsVisibleControl() =>", StringComparison.Ordinal);
        int invoke = source.IndexOf("await KnowledgeClient.Current.ControlReviewedFolderAsync", start, StringComparison.Ordinal);
        int acknowledged = source.IndexOf("row.StopPendingRevision = bound;", invoke, StringComparison.Ordinal);
        Assert.True(start >= 0 && invoke > start && acknowledged > invoke);
        Assert.Contains("ReferenceEquals(row, current)", source[start..invoke]);
        Assert.Contains("if (!OwnsVisibleControl() || row.RunControlPending is not null", source[start..invoke]);
        Assert.Contains("if (!OwnsVisibleControl() || row.RunControlPending != pending) return;", source[invoke..acknowledged]);
        Assert.Contains("Stop requested. Waiting for the folder status", source);
        Assert.Contains("KnowledgeIndexRunControl.ShouldPoll(item.Status.State, item.Status.ControlRevision", source);
    }

    [Theory]
    [InlineData("paused", true, 1, true)]
    [InlineData("paused", true, 10_001, false)]
    [InlineData("paused", false, 1, false)]
    [InlineData("running", true, 1, false)]
    [InlineData("done", true, 1, false)]
    public void Resume_observation_polls_only_the_still_paused_exact_run_within_its_budget(
        string state, bool same, long now, bool expected)
    {
        Assert.Equal(expected, KnowledgeIndexRunControl.ShouldPollForResume(state, Current,
            same ? Current : Replaced, now, KnowledgeIndexRunControl.ResumeObservationMilliseconds));
        Assert.False(KnowledgeIndexRunControl.ShouldPollForResume(state, null, Current, now, 10_000));
        Assert.False(KnowledgeIndexRunControl.ShouldPollForResume(state, Guid.Empty, Guid.Empty, now, 10_000));
    }

    [Fact]
    public void Desktop_pause_resume_has_no_source_only_fallback_and_requires_same_view_observation_for_acknowledgement()
    {
        string server = Source("src/PaRuX.Server/Knowledge/KnowledgeService.cs");
        string client = Source("src/PaRuX.App/Services/KnowledgeClient.cs");
        foreach (string action in new[] { "pause", "resume" })
        {
            string route = "app.MapPost(\"/api/v1/knowledge/sources/{id}/" + action + "-run\"";
            int start = server.IndexOf(route, StringComparison.Ordinal);
            Assert.True(start >= 0);
            int end = server.IndexOf(".RequireDesktopOwner();", start, StringComparison.Ordinal);
            string verb = char.ToUpperInvariant(action[0]) + action[1..];
            Assert.Contains("Guid revision", server[start..end]);
            Assert.Contains($"svc.{verb}Run(id, revision)", server[start..end]);
            Assert.Contains($"/{action}-run?revision=", client);
            Assert.Contains($"ControlFolderJob(id, job => job.Control.{verb}(), revision, refuseStopping: true)", server);
        }

        string view = Source("src/PaRuX.App/Views/DocumentSearchView.cs");
        Assert.DoesNotContain("KnowledgeClient.Current.PauseAsync(id", view);
        Assert.DoesNotContain("KnowledgeClient.Current.ResumeAsync(id", view);
        int begin = view.IndexOf("bool OwnsVisibleControl() =>", StringComparison.Ordinal);
        int request = view.IndexOf("await KnowledgeClient.Current.ControlReviewedFolderAsync(exactCore, identity, review, bound,", begin, StringComparison.Ordinal);
        int pending = view.IndexOf("row.ResumePending = (bound", request, StringComparison.Ordinal);
        Assert.True(begin >= 0 && request > begin && pending > request);
        Assert.Contains("visit()", view[begin..request]);
        Assert.Contains("row.ActionEpoch == actionEpoch", view[begin..request]);
        Assert.Contains("row.ActionRevision == bound", view[begin..request]);
        Assert.Contains("ReferenceEquals(row, current)", view[begin..request]);
        Assert.Contains("PaRuXServerController.TryReadReviewedCoreIdentity() == exactCore", view[begin..request]);
        Assert.Contains("if (!OwnsVisibleControl() || row.RunControlPending != pending) return;", view[request..pending]);
        string reviewedRoute = Source("src/PaRuX.Server/Knowledge/KnowledgeReviewedDocumentIndexEndpoints.cs");
        Assert.Contains("DesktopOwnerRouteExtensions.RequireDesktopOwner(control);", reviewedRoute);
        Assert.Contains("\"/control-reviewed\"", client);
        Assert.Contains("TryGetReviewedControlJob(id, registration, reset, request.Revision)", server);
        Assert.Contains("ShouldPollForResume(item.Status.State, item.Status.ControlRevision", view);
    }

    private static string Source(string relative)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            string path = Path.Combine(directory.FullName, relative);
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        throw new FileNotFoundException(relative);
    }
}
