using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration;
using PaRuX.Server.Workflow;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowQueuedCancellationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-workflow-cancel-receipt-");
    private TaskStore Rows => new(_root.FullName);
    private WorkflowService Workflows => new(new WorkflowStore(_root.FullName), Rows);

    [Fact]
    public void One_confirmed_run_cancels_only_its_unchanged_unstarted_queue_and_second_check_is_a_no_op()
    {
        var (workflow, request, ids) = Queue(5);
        var other = Workflows.RunRecoverable(workflow.Id, new(Guid.NewGuid().ToString("N"), "another bounded fixture"));
        var live = Rows.Create(new() { Goal = "unrelated inert fixture" });
        Assert.True(Rows.UpdateStatus(ids[0], new() { Status = AgentTaskStatus.Running, Stage = "Started" }));
        using var lease = Rows.TryClaimExecution(ids[0]);
        Assert.NotNull(lease);
        Assert.True(Rows.UpdateStatus(ids[1], new() { Status = AgentTaskStatus.Completed, ResultJson = "{}" }));
        Assert.True(Rows.UpdateStatus(ids[2], new() { Status = AgentTaskStatus.Running }));
        Assert.True(Rows.UpdateStatus(ids[2], new() { Status = AgentTaskStatus.Queued }));
        Assert.True(Rows.UpdateStatus(ids[4], new() { Status = AgentTaskStatus.Waiting }));

        var exact = Rows.CancelQueuedWorkflowSteps(workflow.Id, request, default)!;
        Assert.True(exact.IsExact(request.Nonce, workflow.Id, 5));
        Assert.Equal((1, 1, 3), (exact.CancelledQueued, exact.UnchangedSettled, exact.UnchangedNonterminal));
        Assert.Equal(AgentTaskStatus.Running, Rows.Get(ids[0])!.Status);
        Assert.False(lease!.StopToken.IsCancellationRequested);
        Assert.Equal("{}", Rows.Get(ids[1])!.ResultJson);
        Assert.Equal(AgentTaskStatus.Queued, Rows.Get(ids[2])!.Status);
        var cancelled = Rows.Get(ids[3])!;
        Assert.Equal(AgentTaskStatus.Cancelled, cancelled.Status);
        Assert.Equal(AgentTaskStatus.Waiting, Rows.Get(ids[4])!.Status);
        Assert.Equal(AgentTaskStatus.Queued, Rows.Get(live.Id)!.Status);
        Assert.All(other.CreatedTaskIds, id => Assert.Equal(AgentTaskStatus.Queued, Rows.Get(id)!.Status));
        Assert.False(Rows.UpdateStatus(ids[3], new() { Status = AgentTaskStatus.Running }));
        Assert.Null(Rows.TryClaimExecution(ids[3]));
        var repeated = Rows.CancelQueuedWorkflowSteps(workflow.Id, request, default)!;
        Assert.Equal((0, 2, 3), (repeated.CancelledQueued, repeated.UnchangedSettled, repeated.UnchangedNonterminal));
        Assert.Equal(cancelled.UpdatedUtc, Rows.Get(ids[3])!.UpdatedUtc);
        Assert.Equal(11, Rows.List().Count);
    }

    [Fact]
    public void Missing_wrong_custody_aborted_or_uncommittable_updates_never_partially_cancel()
    {
        var (workflow, request, ids) = Queue(2);
        Assert.Null(Rows.CancelQueuedWorkflowSteps(workflow.Id, request with { Nonce = Guid.NewGuid().ToString("N") }, default));
        Assert.Null(Rows.CancelQueuedWorkflowSteps(workflow.Id, request with { InputSha256 = "undefined" }, default));
        Assert.Throws<InvalidDataException>(() => Rows.CancelQueuedWorkflowSteps(workflow.Id,
            request with { InputSha256 = new string('A', 64) }, default));
        Assert.Throws<InvalidDataException>(() => Rows.CancelQueuedWorkflowSteps(Guid.NewGuid().ToString("N"), request, default));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => Rows.CancelQueuedWorkflowSteps(workflow.Id, request, cancelled.Token));

        using var db = Open();
        using var trigger = db.CreateCommand();
        trigger.CommandText = $"""
            CREATE TRIGGER ignore_second_fixture_step BEFORE UPDATE ON agent_tasks
            WHEN OLD.id = '{ids[1]}' BEGIN SELECT RAISE(IGNORE); END;
            """;
        trigger.ExecuteNonQuery();
        Assert.Null(Rows.CancelQueuedWorkflowSteps(workflow.Id, request, default));
        Assert.All(ids, id => Assert.Equal(AgentTaskStatus.Queued, Rows.Get(id)!.Status));
        trigger.CommandText = "DROP TRIGGER ignore_second_fixture_step;";
        trigger.ExecuteNonQuery();
        Assert.Equal(2, Rows.CancelQueuedWorkflowSteps(workflow.Id, request, default)!.CancelledQueued);

        var missing = Queue(2);
        trigger.CommandText = "DELETE FROM agent_tasks WHERE id=$missing;";
        trigger.Parameters.AddWithValue("$missing", missing.Ids[1]);
        Assert.Equal(1, trigger.ExecuteNonQuery());
        Assert.Null(Rows.CancelQueuedWorkflowSteps(missing.Workflow.Id, missing.Request, default));
        Assert.Equal(AgentTaskStatus.Queued, Rows.Get(missing.Ids[0])!.Status);
    }

    [Fact]
    public async Task Concurrent_queue_cancel_and_real_store_execution_claim_never_both_win_the_same_step()
    {
        for (int i = 0; i < 10; ++i)
        {
            var (workflow, request, ids) = Queue(1);
            string id = Assert.Single(ids);
            var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var starter = Task.Run(async () =>
            {
                await barrier.Task;
                if (!Rows.UpdateStatus(id, new() { Status = AgentTaskStatus.Running, Stage = "Started" })) return null;
                return Rows.TryClaimExecution(id);
            });
            var stop = Task.Run(async () =>
            {
                await barrier.Task;
                return Rows.CancelQueuedWorkflowSteps(workflow.Id, request, default);
            });
            barrier.SetResult();
            using var execution = await starter;
            var receipt = await stop;
            Assert.NotNull(receipt);
            if (execution is null)
            {
                Assert.Equal(1, receipt!.CancelledQueued);
                Assert.Equal(AgentTaskStatus.Cancelled, Rows.Get(id)!.Status);
            }
            else
            {
                Assert.Equal(1, receipt!.UnchangedNonterminal);
                Assert.Equal(AgentTaskStatus.Running, Rows.Get(id)!.Status);
            }
        }
    }

    [Fact]
    public async Task The_real_route_returns_attested_transport_shape_and_never_grants_nonowners()
    {
        var (workflow, request, ids) = Queue(3);
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(Rows);
        await using var core = builder.Build();
        WorkflowQueuedCancellationEndpoint.Map(core);
        var endpoint = Assert.Single(((IEndpointRouteBuilder)core).DataSources.SelectMany(s => s.Endpoints)
            .OfType<RouteEndpoint>());
        Assert.Equal("/api/v1/workflows/{id}/cancel-queued", endpoint.RoutePattern.RawText);
        var limit = endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Http.Metadata.IRequestSizeLimitMetadata>();
        Assert.Equal(512L, limit!.MaxRequestBodySize);

        foreach (var owner in new[] { "web:fixture", "device:fixture", "api-key" })
        {
            var denied = await Post(owner, IPAddress.Loopback);
            Assert.Equal(403, (int)denied.StatusCode);
            Assert.Equal(AgentTaskStatus.Queued, Rows.Get(ids[0])!.Status);
        }
        var remote = await Post("desktop", IPAddress.Parse("192.0.2.1"));
        Assert.Equal(403, (int)remote.StatusCode);
        Assert.Equal(AgentTaskStatus.Queued, Rows.Get(ids[0])!.Status);

        using (var locked = Open())
        using (var busy = locked.BeginTransaction(deferred: false))
        {
            using var denied = await Post("desktop", IPAddress.Loopback);
            Assert.Equal(503, (int)denied.StatusCode);
            busy.Rollback();
        }
        Assert.All(ids, id => Assert.Equal(AgentTaskStatus.Queued, Rows.Get(id)!.Status));
        var serialized = JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        foreach (string invalid in new[]
        {
            serialized.Insert(1, "\"nonce\":\"" + request.Nonce + "\","),
            serialized.Insert(1, "\"input\":\"fictional\","),
            serialized[..^1],
            serialized + new string(' ', 513)
        })
        {
            using var denied = await Post("desktop", IPAddress.Loopback, invalid);
            Assert.Equal(400, (int)denied.StatusCode);
        }
        Assert.All(ids, id => Assert.Equal(AgentTaskStatus.Queued, Rows.Get(id)!.Status));

        var peer = Peer();
        var attempt = new WorkflowQueueAttempt(workflow.Id, FixtureInput, 3);
        // Keep the exact nonce minted by the UI and the matching committed queue.
        var appRun = Workflows.RunRecoverable(workflow.Id, new(attempt.Nonce, attempt.Input));
        Assert.True(Rows.UpdateStatus(appRun.CreatedTaskIds[1], new() { Status = AgentTaskStatus.Running, Stage = "Started" }));
        Assert.True(Rows.UpdateStatus(appRun.CreatedTaskIds[2], new() { Status = AgentTaskStatus.Completed, ResultJson = "{}" }));
        HttpClient? transport = null;
        var review = new WorkflowQueueSession(peer, () => peer,
            (_, _, _, _) => Task.FromResult<WorkflowQueueSession.Receipt?>(
                new(attempt.Nonce, workflow.Id, appRun.CreatedTaskIds.ToList()) { CanCancelQueued = true }),
            readStep: (_, id, _) =>
            {
                var observed = Rows.ReadWorkflowStepStatus(id);
                return Task.FromResult<WorkflowQueueSession.StepStatus?>(observed is null ? null : new(observed.Id, observed.Status));
            },
            cancelQueued: (original, pending, ct) =>
                WorkflowQueueSession.CancelQueuedFromAttestedTransportAsync(transport!, original, pending, ct));
        Assert.True(await review.SendAsync(attempt, false, default));
        Assert.True(review.CanCancelQueued(attempt));
        using var connected = new HttpClient(new Inert(async (outbound, ct) =>
        {
            Assert.Equal(HttpMethod.Post, outbound.Method);
            Assert.Equal("/api/v1/workflows/" + workflow.Id + "/cancel-queued", outbound.RequestUri!.AbsolutePath);
            string body = await outbound.Content!.ReadAsStringAsync(ct);
            Assert.DoesNotContain(FixtureInput, body);
            using var json = JsonDocument.Parse(body);
            Assert.Equal(new[] { "nonce", "inputSha256" }, json.RootElement.EnumerateObject().Select(field => field.Name));
            return await Post("desktop", IPAddress.Loopback, body);
        }));
        transport = connected;
        var result = await review.CancelQueuedOnceAsync(attempt, default);
        Assert.Equal((1, 1, 1), (result!.CancelledQueued, result.UnchangedSettled, result.UnchangedNonterminal));
        Assert.All(ids, id => Assert.Equal(AgentTaskStatus.Queued, Rows.Get(id)!.Status));
        Assert.True(review.HasConfirmedReceipt(attempt)); // Reopen uses the same exact retained session/receipt.
        Assert.Equal(new[] { AgentTaskStatus.Cancelled, AgentTaskStatus.Running, AgentTaskStatus.Completed },
            await review.CheckRunAsync(attempt, default));
        Assert.Equal(appRun.CreatedTaskIds,
            Workflows.CheckQueueReceipt(workflow.Id, new(attempt.Nonce, attempt.Input))!.CreatedTaskIds);
        Assert.False(review.CanCancelQueued(attempt));
        Assert.Null(await review.CancelQueuedOnceAsync(attempt, default));

        async Task<HttpResponseMessage> Post(string owner, IPAddress address, string? json = null)
        {
            var context = new DefaultHttpContext { RequestServices = core.Services };
            context.Connection.RemoteIpAddress = address;
            context.Items["PaRuXOwner"] = owner;
            context.Request.Method = HttpMethods.Post;
            context.Request.RouteValues["id"] = workflow.Id;
            context.Request.ContentType = "application/json";
            using var body = new MemoryStream(Encoding.UTF8.GetBytes(json ??
                JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
            context.Request.ContentLength = body.Length;
            context.Request.Body = body;
            using var output = new MemoryStream();
            context.Response.Body = output;
            await endpoint.RequestDelegate!(context);
            var response = new HttpResponseMessage((HttpStatusCode)context.Response.StatusCode)
            {
                Content = new ByteArrayContent(output.ToArray())
            };
            if (context.Response.ContentType is { } mime) response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(mime);
            if (context.Response.Headers.CacheControl.FirstOrDefault() is { } cache)
                response.Headers.CacheControl = CacheControlHeaderValue.Parse(cache);
            return response;
        }
    }

    [Theory]
    [InlineData("unsupported")]
    [InlineData("late-peer")]
    [InlineData("changed-before")]
    [InlineData("unconfirmed-response")]
    [InlineData("wrong-receipt")]
    public async Task Desktop_uses_no_legacy_mutation_no_rebinding_and_never_resends_after_dispatch(string mode)
    {
        var peer = Peer();
        var current = peer;
        var replacement = peer with { ProcessId = peer.ProcessId + 1 };
        var attempt = new WorkflowQueueAttempt(Guid.NewGuid().ToString("N"), FixtureInput, 1);
        int calls = 0;
        var review = new WorkflowQueueSession(peer, () => current, (_, _, _, _) => Task.FromResult<WorkflowQueueSession.Receipt?>(
            new(attempt.Nonce, attempt.WorkflowId, [Guid.NewGuid().ToString("N")]) { CanCancelQueued = mode != "unsupported" }),
            cancelQueued: (actual, _, _) =>
            {
                Assert.Equal(peer, actual);
                calls++;
                if (mode == "late-peer") current = replacement;
                return Task.FromResult<WorkflowQueuedCancellationReceipt?>(mode == "unconfirmed-response" ? null
                    : new(attempt.Nonce, attempt.WorkflowId, mode == "wrong-receipt" ? 2 : 1, 0, 0));
            });
        Assert.Null(await review.CancelQueuedOnceAsync(attempt, default));
        Assert.True(await review.SendAsync(attempt, false, default));
        Assert.Equal(mode != "unsupported", review.CanCancelQueued(attempt));
        if (mode == "changed-before") current = replacement;
        Assert.Null(await review.CancelQueuedOnceAsync(attempt, default));
        if (mode != "changed-before") current = peer;
        Assert.Null(await review.CancelQueuedOnceAsync(attempt, default));
        Assert.Equal(mode is "late-peer" or "unconfirmed-response" or "wrong-receipt" ? 1 : 0, calls);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("1", true)]
    [InlineData("2", false)]
    [InlineData("1, 1", false)]
    public async Task Actual_queue_receipt_parser_requires_an_exact_capability_header(string? marker, bool expected)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                nonce = Guid.NewGuid().ToString("N"), workflowId = Guid.NewGuid().ToString("N"),
                createdTaskIds = new[] { Guid.NewGuid().ToString("N") }
            }), Encoding.UTF8, "application/json")
        };
        if (marker is not null) response.Headers.TryAddWithoutValidation(WorkflowQueuedCancellation.CapabilityHeader, marker);
        Assert.Equal(expected, (await WorkflowQueueSession.ReadQueueReceiptResponseAsync(response, default))!.CanCancelQueued);
    }

    [Fact]
    public void Actual_run_review_wires_one_explicit_confirmation_and_retires_its_controls()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string controls = view.Split("confirmCancelQueue.Click +=")[1].Split("bool previewRetired")[0];
        Assert.Contains("!OwnsReview() || !cancelQueue.IsExpanded || !confirmCancelQueue.IsEnabled || checkingStep", controls);
        Assert.Contains("exactSession.CancelQueuedOnceAsync(exactAttempt, reviewToken)", controls);
        Assert.Contains("!OwnsReview() || !ReferenceEquals(session, exactSession) || !ReferenceEquals(submitted, exactAttempt)", controls);
        Assert.Single(view.Split("CancelQueuedOnceAsync(").Skip(1));
        Assert.DoesNotContain("CheckRunAsync(", controls);
        Assert.DoesNotContain("SendAsync(", controls);
        Assert.Contains("cancelQueue.Visibility = cancelQueueStatus.Visibility = Visibility.Collapsed;", view);
        Assert.Contains("session.CanCancelQueued(submitted);", view);
    }

    private const string FixtureInput = "fictional notes to format locally";

    private (WorkflowDto Workflow, WorkflowQueuedCancellationRequest Request, IReadOnlyList<string> Ids) Queue(int count)
    {
        var workflow = Workflows.Create(new() { Name = "Local harmless fixture",
            Steps = Enumerable.Range(0, count).Select(i => new WorkflowStepTemplate
                { Goal = "Format inert note " + i + " {{input}}", Role = "documentation" }).ToList() });
        var request = new WorkflowQueuedCancellationRequest(Guid.NewGuid().ToString("N"),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FixtureInput))));
        var receipt = Workflows.RunRecoverable(workflow.Id, new(request.Nonce, FixtureInput));
        return (workflow, request, receipt.CreatedTaskIds);
    }

    private static WorkflowQueueIdentity Peer() =>
        new(new Uri("http://127.0.0.1:12345"), "fixture-owner", 123, 20, 21, "fixture-image", "fixture-bootstrap");

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root.FullName, "orchestrator.db"), Pooling = false
        }.ConnectionString);
        db.Open();
        return db;
    }

    private sealed class Inert(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) => send(req, ct);
    }

    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _root.Delete(recursive: true); }
}
