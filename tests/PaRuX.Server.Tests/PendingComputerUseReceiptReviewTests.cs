using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PendingComputerUseReceiptReviewTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-pending-receipt-");
    private const string TaskId = "a4fee8d3d0f14444ba24f85bb85d25be";
    private const string Route = "/api/v1/orchestrator/tasks/" + TaskId + "/receipt-observation";
    private const string PendingRoute = Route + "?receiptReview=verifying";
    private static readonly Guid Run = new("42eec96b-821b-49b6-915a-ef2038ac170a");
    private static readonly Guid OtherRun = new("42eec96b-821b-49b6-915a-ef2038ac170b");
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "unverified")]
    public async Task Pending_exact_signature_review_is_explicit_and_never_promotes_a_goal_verdict(bool actionSet, string? verdict)
    {
        string evidence = FixtureEnvelope(actionSet);
        var store = FreshStore(evidence, verdict);
        await using var core = await OpenCore(store);
        using var client = core.GetTestClient();
        using var legacy = await client.GetAsync(Route);
        Assert.Equal(HttpStatusCode.NotFound, legacy.StatusCode);
        var review = Assert.IsType<CommandCenterDispatchReview>(CommandCenterDispatchReview.Capture(store.Get(TaskId)!));
        int reads = 0, checks = 0;
        var result = await review.CheckAsync(id =>
        {
            Assert.Equal(TaskId, id);
            reads++;
            return Read(client, PendingRoute);
        }, (id, run, body) =>
        {
            Assert.True(actionSet);
            Assert.Equal(TaskId, id);
            Assert.Equal(Run, run);
            Assert.Equal(evidence, body);
            checks++;
            return Task.FromResult<ComputerUseRunAttestation.VerifiedActionDispatches?>(new(1, 1));
        }, () => true, (id, run, body) =>
        {
            Assert.False(actionSet);
            Assert.Equal(TaskId, id);
            Assert.Equal(Run, run);
            Assert.Equal(evidence, body);
            checks++;
            return Task.FromResult(true);
        });
        Assert.Equal((2, 1), (reads, checks));
        Assert.Equal(CommandCenterDispatchReviewState.Verified, result.State);
        string line = Assert.IsType<string>(review.BuildVerifiedTaskLine(result));
        Assert.DoesNotContain("reports PASS", line, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(AgentTaskStatus.Verifying, store.Get(TaskId)!.Status);
        Assert.Equal(verdict, store.Get(TaskId)!.VerificationStatus);

        using var remote = core.GetTestClient();
        remote.DefaultRequestHeaders.Add("X-Parux-Fixture-Remote", "1");
        using var denied = await remote.GetAsync(PendingRoute);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var malformed = await client.GetAsync(PendingRoute + "&receiptReview=verifying");
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
    }

    [Theory]
    [InlineData("prior-attempt-before", 0)]
    [InlineData("prior-attempt-after", 1)]
    [InlineData("fingerprint-after", 1)]
    [InlineData("terminal-after", 1)]
    [InlineData("verdict-after", 1)]
    public async Task Stored_attempt_replacement_or_settlement_retires_pending_presentation_before_or_after_check(
        string change, int checksExpected)
    {
        string evidence = FixtureEnvelope(actionSet: true);
        var store = FreshStore(evidence, null);
        await using var core = await OpenCore(store);
        using var client = core.GetTestClient();
        var captured = Assert.IsType<CommandCenterDispatchReview>(CommandCenterDispatchReview.Capture(store.Get(TaskId)!));
        if (change == "prior-attempt-before")
        {
            Change("computer_use_run_id", OtherRun.ToString("N"));
            Assert.Null(CommandCenterDispatchReview.Capture(store.Get(TaskId)!));
        }

        int checks = 0;
        var result = await captured.CheckAsync(_ => Read(client, PendingRoute), (_, _, _) =>
        {
            checks++;
            if (change == "prior-attempt-after") Change("computer_use_run_id", OtherRun.ToString("N"));
            if (change == "fingerprint-after") Change("result_json", evidence + " ");
            if (change == "terminal-after") Change("status", "completed");
            if (change == "verdict-after") Change("verification_status", "unverified");
            return Task.FromResult<ComputerUseRunAttestation.VerifiedActionDispatches?>(new(1, 1));
        }, () => true);

        Assert.Equal(checksExpected, checks);
        Assert.Equal(CommandCenterDispatchReviewState.Changed, result.State);
        Assert.Null(result.Dispatches);
        Assert.Null(captured.BuildVerifiedTaskLine(result));
    }

    [Theory]
    [InlineData("pass")]
    [InlineData("fail")]
    [InlineData("error")]
    [InlineData("inconclusive")]
    [InlineData("unknown")]
    public async Task A_verifying_row_with_a_conflicting_verdict_is_not_reviewable(string verdict)
    {
        var store = FreshStore(FixtureEnvelope(actionSet: false), verdict);
        Assert.Null(CommandCenterDispatchReview.Capture(store.Get(TaskId)!));
        await using var core = await OpenCore(store);
        using var response = await core.GetTestClient().GetAsync(PendingRoute);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public void A_pending_row_requires_the_worker_ready_summary_and_never_borrows_a_queued_result()
    {
        var store = FreshStore(FixtureEnvelope(actionSet: false, ready: false), null);
        Assert.Null(CommandCenterDispatchReview.Capture(store.Get(TaskId)!));
        Change("status", "queued");
        Change("result_json", FixtureEnvelope(actionSet: true));
        Assert.Null(CommandCenterDispatchReview.Capture(store.Get(TaskId)!));
    }

    [Fact]
    public async Task Malformed_wire_verdict_never_becomes_a_null_pending_verdict()
    {
        string wire = JsonSerializer.Serialize(new
        {
            id = TaskId, role = "computer-use", status = "verifying", verificationStatus = true,
            computerUseRunId = Run, resultFingerprint = ComputerUseReceiptObservation.Fingerprint("{}")
        }, Wire);
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(wire, Encoding.UTF8, "application/json")
        };
        response.Headers.CacheControl = new() { NoStore = true };
        await Assert.ThrowsAsync<LocalAiException>(() => CommandCenterTaskReceipt.ReadAsync(response, TaskId, default,
            includePending: true));
    }

    private static async Task<CommandCenterTaskReceipt?> Read(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        string body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("synthetic private canary", body, StringComparison.Ordinal);
        Assert.DoesNotContain("guiRunReceipt", body, StringComparison.Ordinal);
        Assert.DoesNotContain("guiRunAttestation", body, StringComparison.Ordinal);
        return await CommandCenterTaskReceipt.ReadAsync(response, TaskId, default, includePending: true);
    }

    private static async Task<WebApplication> OpenCore(TaskStore store)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(store);
        var app = builder.Build();
        app.Use(async (http, next) =>
        {
            http.Items["PaRuXOwner"] = "desktop";
            http.Connection.RemoteIpAddress = http.Request.Headers.ContainsKey("X-Parux-Fixture-Remote")
                ? IPAddress.Parse("192.0.2.1") : IPAddress.Loopback;
            await next();
        });
        ReviewedComputerUseReceiptEndpoints.Map(app);
        await app.StartAsync();
        return app;
    }

    private TaskStore FreshStore(string evidence, string? verdict)
    {
        var store = new TaskStore(_fixture.FullName);
        _ = store.Get(TaskId);
        using var connection = Connection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO agent_tasks(id, goal, role, status, result_json, verification_status,
                created_utc, updated_utc, computer_use_run_id, delegated_context, worktree_path)
            VALUES($id, 'synthetic private canary', 'computer-use', 'verifying', $result, $verdict,
                '2026-01-01T00:00:00.0000000Z', '2026-01-01T00:00:00.0000000Z', $run,
                'synthetic private canary', 'synthetic private canary');
            """;
        command.Parameters.AddWithValue("$id", TaskId);
        command.Parameters.AddWithValue("$result", evidence);
        command.Parameters.AddWithValue("$verdict", (object?)verdict ?? DBNull.Value);
        command.Parameters.AddWithValue("$run", Run.ToString("N"));
        Assert.Equal(1, command.ExecuteNonQuery());
        return store;
    }

    private void Change(string column, string value)
    {
        using var connection = Connection();
        using var command = connection.CreateCommand();
        command.CommandText = column switch
        {
            "computer_use_run_id" => "UPDATE agent_tasks SET computer_use_run_id=$value WHERE id=$id;",
            "result_json" => "UPDATE agent_tasks SET result_json=$value WHERE id=$id;",
            "status" => "UPDATE agent_tasks SET status=$value WHERE id=$id;",
            "verification_status" => "UPDATE agent_tasks SET verification_status=$value WHERE id=$id;",
            _ => throw new InvalidOperationException()
        };
        command.Parameters.AddWithValue("$id", TaskId);
        command.Parameters.AddWithValue("$value", value);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    private SqliteConnection Connection()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_fixture.FullName, "orchestrator.db"), Pooling = false
        }.ConnectionString);
        connection.Open();
        return connection;
    }

    // Structural fixtures only. No signing method/key or Computer Use is called;
    // tests inject the existing verifier boundary's typed outcome.
    private static string FixtureEnvelope(bool actionSet, bool ready = true)
    {
        var summary = new ComputerUseGuiRunReceipt
        {
            SchemaVersion = 1, Outcome = ready ? "ready_for_independent_verifier" : "incomplete",
            ReasonCode = "handoff_only", Assurance = "executor-reported-not-independently-attested",
            GoalReported = ready, ReadyForIndependentVerifier = ready, ActionsAttempted = 1, StepsTaken = 1,
            ActionsDelivered = 1, ActionDeliveryOrdinalMask = 1
        };
        return JsonSerializer.Serialize(new
        {
            guiRunReceipt = summary,
            guiRunAttestation = new ComputerUseReceiptAttestation(1, Run.ToString("N"), 1_767_225_600, new string('A', 88)),
            guiActionAttestations = actionSet ? new[] { new object() } : null,
            fixtureResult = "synthetic private canary"
        }, Wire);
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_fixture.FullName, "orchestrator.db"));
        _fixture.Delete(recursive: true);
    }
}
