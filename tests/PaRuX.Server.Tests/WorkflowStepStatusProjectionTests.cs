using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowStepStatusProjectionTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-workflow-status-");
    private readonly ServiceProvider _services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
    private const string ExactHeader = "X-PaRuX-Workflow-Step-Status";

    [Fact]
    public async Task A_completed_large_sqlite_result_still_has_a_small_verified_exact_step_status()
    {
        var store = new TaskStore(_fixture.FullName);
        string task = Create(store, 300 * 1024);
        var ordinary = await Render(store, task, owner: "desktop");
        Assert.True(ordinary.Body.Length > 256 * 1024);
        Assert.Contains("fixture-private-goal", Encoding.UTF8.GetString(ordinary.Body));
        Assert.Contains("resultJson", Encoding.UTF8.GetString(ordinary.Body));

        var exact = await Render(store, task, owner: "desktop", flag: "1");
        using var lean = new HttpClient(new Transport((req, _) =>
        {
            Assert.Equal(task, req.RequestUri!.Segments[^1]);
            Assert.Equal("1", Assert.Single(req.Headers.GetValues(ExactHeader)));
            return Task.FromResult(Response(exact));
        }));
        using var legacy = new HttpClient(new Transport((_, _) => Task.FromResult(Response(ordinary))),
            disposeHandler: true) { MaxResponseContentBufferSize = 256 * 1024 };
        var original = Peer();
        var leanSession = Pair(original, () => original, lean, task);
        var legacySession = Pair(original, () => original, legacy, task);
        Assert.True(await leanSession.Session.SendAsync(leanSession.Attempt, false, default));
        Assert.True(await legacySession.Session.SendAsync(legacySession.Attempt, false, default));
        Assert.Equal("completed", await leanSession.Session.CheckStepAsync(leanSession.Attempt, 0, default));
        Assert.Null(await legacySession.Session.CheckStepAsync(legacySession.Attempt, 0, default));

        Assert.Equal(200, exact.Code);
        Assert.Equal("1", exact.Mark);
        Assert.Equal("no-store", exact.Cache);
        Assert.Equal("application/json; charset=utf-8", exact.Mime);
        Assert.InRange(exact.Body.Length, 1, 150);
        using var json = JsonDocument.Parse(exact.Body);
        Assert.Equal(new[] { "id", "status" }, json.RootElement.EnumerateObject().Select(field => field.Name));

    }

    [Theory]
    [InlineData("web:fixture", "1", 403)]
    [InlineData("device:fixture", "1", 403)]
    [InlineData("api-key", "1", 403)]
    [InlineData(null, "1", 403)]
    [InlineData("desktop", "invalid", 400)]
    [InlineData("desktop", "1, 1", 400)]
    public async Task Negotiation_never_upgrades_nonowner_or_malformed_requests(string? owner, string flag, int expected)
    {
        var store = new TaskStore(_fixture.FullName);
        var task = Create(store, 12);
        var denied = await Render(store, task, owner, flag, refuseReads: true);
        Assert.Equal(expected, denied.Code);
        Assert.Empty(denied.Body);
        Assert.Null(denied.Mark);
        Assert.Equal("no-store", denied.Cache);
        if (owner is not null)
        {
            var ordinary = await Render(store, task, owner);
            Assert.Equal(200, ordinary.Code);
            Assert.Null(ordinary.Mark);
            Assert.Equal(await RenderPriorOrdinary(store, task), ordinary.Body);
        }
    }

    [Fact]
    public async Task Remote_desktop_marker_and_unrecognized_durable_status_fail_closed()
    {
        var store = new TaskStore(_fixture.FullName);
        var task = Create(store, 12);
        var remote = await Render(store, task, "desktop", "1", refuseReads: true,
            address: IPAddress.Parse("192.0.2.1"));
        Assert.Equal(403, remote.Code);
        Assert.Null(remote.Mark);
        using var db = OpenFixture();
        using var update = db.CreateCommand();
        update.CommandText = "UPDATE agent_tasks SET status='invented' WHERE id=$id;";
        update.Parameters.AddWithValue("$id", task);
        Assert.Equal(1, update.ExecuteNonQuery());
        var unsupported = await Render(store, task, "desktop", "1");
        Assert.Equal(404, unsupported.Code);
        Assert.Null(unsupported.Mark);
        Assert.Empty(unsupported.Body);
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("old-ranged")]
    [InlineData("projected-ranged")]
    [InlineData("contradictory-cache")]
    [InlineData("duplicate")]
    [InlineData("extra-projected")]
    [InlineData("wrong-status")]
    [InlineData("wrong-id")]
    [InlineData("unknown-marker")]
    [InlineData("changed-peer")]
    [InlineData("legacy-short-frame")]
    [InlineData("projected-short-frame")]
    [InlineData("legacy-bad-json")]
    [InlineData("projected-bad-json")]
    [InlineData("legacy-bad-mime")]
    [InlineData("projected-bad-mime")]
    [InlineData("projected-too-large")]
    [InlineData("legacy-content-encoding")]
    [InlineData("projected-content-encoding")]
    [InlineData("ambiguous-transfer")]
    [InlineData("cancelled")]
    public async Task Only_a_whole_known_status_from_the_original_core_is_used_without_a_second_get(string variant)
    {
        var peer = Peer();
        WorkflowQueueIdentity current = peer;
        using var cancellation = new CancellationTokenSource();
        string task = Guid.NewGuid().ToString("N");
        int calls = 0;
        using var client = new HttpClient(new Transport((request, _) =>
        {
            calls++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(peer.Endpoint.Port, request.RequestUri!.Port);
            Assert.Equal(task, request.RequestUri.Segments[^1]);
            if (variant == "changed-peer") current = peer with { ProcessId = peer.ProcessId + 1 };
            if (variant == "cancelled") cancellation.Cancel();
            string fields = variant switch
            {
                "duplicate" => "\",\"status\":\"completed\",\"status\":\"running\"",
                "wrong-status" => "\",\"status\":\"invented\"",
                "legacy" or "extra-projected" => "\",\"status\":\"completed\",\"resultJson\":\"ignored\"",
                _ => "\",\"status\":\"completed\""
            };
            string id = variant == "wrong-id" ? Guid.NewGuid().ToString("N") : task;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"id\":\"" + id + fields + "}", Encoding.UTF8, "application/json")
            };
            if (variant is not ("legacy" or "old-ranged") && !variant.StartsWith("legacy-", StringComparison.Ordinal))
                response.Headers.TryAddWithoutValidation(ExactHeader, variant == "unknown-marker" ? "2" : "1");
            if (variant != "contradictory-cache") response.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
            if (variant is "old-ranged" or "projected-ranged")
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 4, 8);
            if (variant.EndsWith("-bad-json", StringComparison.Ordinal))
                response.Content = new StringContent("{\"id\":\"" + id + fields, Encoding.UTF8, "application/json");
            if (variant.EndsWith("-bad-mime", StringComparison.Ordinal))
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
            if (variant.EndsWith("-short-frame", StringComparison.Ordinal))
                response.Content.Headers.ContentLength = response.Content.Headers.ContentLength!.Value + 1L;
            if (variant.EndsWith("-content-encoding", StringComparison.Ordinal))
                response.Content.Headers.ContentEncoding.Add("gzip");
            if (variant == "projected-too-large")
                response.Content = new StringContent("{\"id\":\"" + id + fields + "}" + new string(' ', 512),
                    Encoding.UTF8, "application/json");
            if (variant == "ambiguous-transfer")
            {
                response.Headers.TransferEncodingChunked = true;
                response.Content.Headers.ContentLength = 100;
            }
            return Task.FromResult(response);
        }));
        var trial = Pair(peer, () => current, client, task);
        Assert.True(await trial.Session.SendAsync(trial.Attempt, false, default));
        Assert.Equal(variant == "legacy" ? "completed" : null,
            await trial.Session.CheckStepAsync(trial.Attempt, 0, cancellation.Token));
        Assert.Equal(1, calls);
    }

    private static WorkflowQueueIdentity Peer() =>
        new(new Uri("http://127.0.0.1:12345"), "fixture-owner", 123, 20, 21, "fixture-image", "fixture-bootstrap");

    private static (WorkflowQueueSession Session, WorkflowQueueAttempt Attempt) Pair(
        WorkflowQueueIdentity exact, Func<WorkflowQueueIdentity?> current, HttpClient inertClient, string task)
    {
        var attempt = new WorkflowQueueAttempt(Guid.NewGuid().ToString("N"), "fixture input", 1);
        var session = new WorkflowQueueSession(exact, current,
            (_, _, _, _) => Task.FromResult<WorkflowQueueSession.Receipt?>(new(attempt.Nonce, attempt.WorkflowId, [task])),
            (identity, id, ct) => WorkflowQueueSession.ReadStepFromAttestedTransportAsync(inertClient, identity, id, ct));
        return (session, attempt);
    }

    private string Create(TaskStore store, int resultLength)
    {
        var task = store.Create(new() { Goal = "fixture-private-goal", Role = "documentation" });
        using var connection = OpenFixture();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE agent_tasks SET status='completed', result_json=$result WHERE id=$id;";
        command.Parameters.AddWithValue("$result", JsonSerializer.Serialize(new { output = new string('a', resultLength) }));
        command.Parameters.AddWithValue("$id", task.Id);
        Assert.Equal(1, command.ExecuteNonQuery());
        return task.Id;
    }

    private SqliteConnection OpenFixture()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_fixture.FullName, "orchestrator.db"), Pooling = false, Mode = SqliteOpenMode.ReadWrite
        }.ConnectionString);
        connection.Open();
        return connection;
    }

    private async Task<byte[]> RenderPriorOrdinary(TaskStore store, string id)
    {
        var context = new DefaultHttpContext { RequestServices = _services };
        using var bytes = new MemoryStream();
        context.Response.Body = bytes;
        await Results.Ok(store.Get(id)).ExecuteAsync(context);
        return bytes.ToArray();
    }

    private async Task<(int Code, byte[] Body, string? Mark, string? Cache, string? Mime)> Render(
        TaskStore store, string id, string? owner, string? flag = null, bool refuseReads = false, IPAddress? address = null)
    {
        var context = new DefaultHttpContext { RequestServices = _services };
        context.Connection.RemoteIpAddress = address ?? IPAddress.Loopback;
        if (owner is not null) context.Items["PaRuXOwner"] = owner;
        if (flag is not null) context.Request.Headers[ExactHeader] = flag;
        using var bytes = new MemoryStream();
        context.Response.Body = bytes;
        await WorkflowStepStatusRead.Handle(context, id,
            task => !refuseReads ? store.Get(task) : throw new InvalidOperationException("The refused request hydrated a task."),
            task => !refuseReads ? store.ReadWorkflowStepStatus(task)
                : throw new InvalidOperationException("The refused request projected a task.")).ExecuteAsync(context);
        return (context.Response.StatusCode, bytes.ToArray(), context.Response.Headers[ExactHeader].FirstOrDefault(),
            context.Response.Headers.CacheControl.FirstOrDefault(), context.Response.ContentType);
    }

    private static HttpResponseMessage Response((int Code, byte[] Body, string? Mark, string? Cache, string? Mime) response)
    {
        var result = new HttpResponseMessage((HttpStatusCode)response.Code) { Content = new ByteArrayContent(response.Body) };
        if (response.Mime is not null) result.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(response.Mime);
        if (response.Cache is not null) result.Headers.CacheControl = CacheControlHeaderValue.Parse(response.Cache);
        if (response.Mark is not null) result.Headers.TryAddWithoutValidation(ExactHeader, response.Mark);
        return result;
    }

    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) => send(req, ct);
    }

    public void Dispose()
    {
        _services.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _fixture.Delete(recursive: true);
    }
}
