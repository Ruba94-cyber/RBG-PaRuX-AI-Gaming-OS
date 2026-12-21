using System.Net;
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

public sealed class ReviewedComputerUseReceiptEndpointTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-receipt-observe-" + Guid.NewGuid().ToString("N"));
    private const string TaskId = "a4fee8d3d0f14444ba24f85bb85d25be";
    private const string Private = "SYNTHETIC-CONFIDENTIAL-FIXTURE";
    private static readonly Guid Run = new("42eec96b-821b-49b6-915a-ef2038ac170a");

    [Theory]
    [InlineData("desktop", true, true)]
    [InlineData("desktop", false, false)]
    [InlineData("paired", true, false)]
    [InlineData("browser", true, false)]
    public async Task Attested_owner_projection_omits_raw_result_and_unrelated_private_task_fields(string principal,
        bool local, bool allowed)
    {
        var store = new TaskStore(_root);
        _ = store.Get(TaskId); // Initialize an isolated schema. No action/task worker is started.
        Seed(status: "completed", verdict: null, run: Run.ToString("N"), result: "{ \"marker\":\"" + Private + "-result\" }");
        AgentTaskDto retained = Assert.IsType<AgentTaskDto>(store.Get(TaskId));
        Assert.Contains(Private, retained.Goal);
        Assert.Contains(Private, retained.DelegatedContext);
        Assert.Contains(Private, retained.Error);
        Assert.Contains(Private, retained.WorktreePath);
        Assert.Contains(Private, retained.ResultJson);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(store);
        await using var app = builder.Build();
        app.Use(async (http, next) =>
        {
            http.Items["PaRuXOwner"] = principal;
            http.Connection.RemoteIpAddress = local ? IPAddress.Loopback : IPAddress.Parse("192.0.2.1");
            await next();
        });
        ReviewedComputerUseReceiptEndpoints.Map(app);
        await app.StartAsync();

        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/api/v1/orchestrator/tasks/" + TaskId + "/receipt-observation");
        Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
        string body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(Private, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("resultJson", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("delegatedContext", body, StringComparison.OrdinalIgnoreCase);
        if (!allowed) return;

        Assert.True(response.Headers.CacheControl?.NoStore == true);
        using var parsed = JsonDocument.Parse(body);
        Assert.Equal(6, parsed.RootElement.EnumerateObject().Count());
        var observation = await CommandCenterTaskReceipt.ReadAsync(response, TaskId, default);
        Assert.Equal(Run, observation.ComputerUseRunId);
        Assert.Null(observation.VerificationStatus);
        Assert.Equal(ComputerUseReceiptObservation.Fingerprint(retained.ResultJson), observation.ResultFingerprint);
        Assert.DoesNotContain(observation.ResultFingerprint, observation.ToString());
    }

    [Theory]
    [InlineData("canonical", true)]
    [InlineData("legacy", false)]
    [InlineData("verifying", false)]
    [InlineData("oversized", false)]
    [InlineData("wrong-role", false)]
    [InlineData("raw-verdict", false)]
    [InlineData("aliased-id", false)]
    public void Neither_ordinary_or_bad_records_nor_invalid_requests_yield_evidence(string state, bool available)
    {
        var store = new TaskStore(_root);
        _ = store.Get(TaskId);
        Seed(status: state == "verifying" ? "verifying" : "failed", verdict: state == "raw-verdict" ? Private : "fail",
            run: state == "legacy" ? null : Run.ToString("N"),
            result: state == "oversized" ? new string('x', 32_769) : "{}",
            role: state == "wrong-role" ? "coding" : "computer-use");
        string input = state == "aliased-id" ? TaskId.ToUpperInvariant() : TaskId;
        Assert.Equal(available, store.ObserveComputerUseReceipt(input) is not null);
    }

    [Fact]
    public void Only_the_exact_original_text_yields_the_same_transport_identity()
    {
        const string first = "{\"x\":\"Ω\"}";
        const string differentlyFramed = "{ \"x\":\"Ω\" }";
        Assert.NotEqual(ComputerUseReceiptObservation.Fingerprint(first), ComputerUseReceiptObservation.Fingerprint(differentlyFramed));
        Assert.Null(ComputerUseReceiptObservation.Fingerprint(new string((char)0xD800, 1)));
    }

    private void Seed(string status, string? verdict, string? run, string result, string role = "computer-use")
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root, "orchestrator.db"), Pooling = false
        }.ToString());
        db.Open();
        using SqliteCommand insert = db.CreateCommand();
        insert.CommandText = """
            INSERT INTO agent_tasks(id, goal, role, status, result_json, error, verification_status,
                created_utc, updated_utc, computer_use_run_id, delegated_context, worktree_path)
            VALUES($id, $goal, $role, $status, $result, $error, $verdict,
                '2026-01-01T00:00:00.0000000Z', '2026-01-01T00:00:00.0000000Z', $run, $context, $path);
            """;
        insert.Parameters.AddWithValue("$id", TaskId);
        insert.Parameters.AddWithValue("$role", role);
        insert.Parameters.AddWithValue("$status", status);
        insert.Parameters.AddWithValue("$verdict", (object?)verdict ?? DBNull.Value);
        insert.Parameters.AddWithValue("$run", (object?)run ?? DBNull.Value);
        insert.Parameters.AddWithValue("$result", result);
        insert.Parameters.AddWithValue("$goal", Private + "-goal");
        insert.Parameters.AddWithValue("$error", Private + "-error");
        insert.Parameters.AddWithValue("$context", Private + "-context");
        insert.Parameters.AddWithValue("$path", Private + "-path");
        Assert.Equal(1, insert.ExecuteNonQuery());
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
