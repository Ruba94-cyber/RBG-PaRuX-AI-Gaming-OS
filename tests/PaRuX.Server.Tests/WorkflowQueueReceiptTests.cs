using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowQueueReceiptTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("workflow-receipt-fixture-");
    private TaskStore Rows => new(_root.FullName);
    private WorkflowService Service => new(new WorkflowStore(_root.FullName), Rows);
    private WorkflowDto Create(string? previous = null) => Service.Create(new()
    {
        Name = "Inert local fixture",
        PreviousVersionId = previous,
        Steps = [new() { Goal = "Sentinel {{input}}" }, new() { Goal = "Second sentinel", DependsOnStepIndexes = [0] }],
    });

    private static WorkflowService.RecoverableRunRequest Request(string? input = "exact input") =>
        new(Guid.NewGuid().ToString("N"), input);

    [Fact]
    public void Committed_reply_can_be_checked_and_replayed_with_original_order_even_after_leaf_removal()
    {
        var workflow = Create();
        var request = Request();
        Assert.Null(Service.CheckQueueReceipt(workflow.Id, request));
        Assert.Empty(Rows.List());
        var first = Service.RunRecoverable(workflow.Id, request);
        Assert.True(Service.Delete(workflow.Id));
        var observed = Service.CheckQueueReceipt(workflow.Id, request)!;
        Assert.Equal(request.Nonce, observed.Nonce);
        Assert.Equal(workflow.Id, observed.WorkflowId);
        Assert.Equal(first.CreatedTaskIds, observed.CreatedTaskIds);
        Assert.Equal(first.CreatedTaskIds, Service.RunRecoverable(workflow.Id, request).CreatedTaskIds);
        Assert.Equal(first.CreatedTaskIds[0], Assert.Single(Rows.Get(first.CreatedTaskIds[1])!.DependsOnTaskIds));
        Assert.Equal(2, Rows.List().Count);
    }

    [Fact]
    public void Same_nonce_rejects_different_revision_or_exact_input_and_intentional_repeat_is_distinct()
    {
        var workflow = Create();
        var successor = Create(workflow.Id);
        var request = Request("résumé");
        var first = Service.RunRecoverable(workflow.Id, request);
        Assert.Throws<InvalidDataException>(() => Service.RunRecoverable(successor.Id, request));
        Assert.Throws<InvalidDataException>(() => Service.CheckQueueReceipt(successor.Id, request));
        foreach (var alternative in new[] { "re\u0301sume\u0301", "résumé ", "RÉSUMÉ", "\ud800" })
            Assert.Throws<InvalidDataException>(() => Service.RunRecoverable(workflow.Id, request with { Input = alternative }));
        Assert.Throws<InvalidDataException>(() => Service.RunRecoverable(workflow.Id, request with { Nonce = new string('0', 32) }));
        Assert.Throws<InvalidDataException>(() => Service.CheckQueueReceipt(workflow.Id, request with { Nonce = " " + request.Nonce }));
        Assert.Equal(2, Rows.List().Count);
        var repeated = Service.RunRecoverable(workflow.Id, Request(request.Input));
        Assert.Empty(first.CreatedTaskIds.Intersect(repeated.CreatedTaskIds));
        Assert.Equal(4, Rows.List().Count);
    }

    [Fact]
    public void Receipt_failure_rolls_back_every_task_and_same_nonce_can_succeed_after_known_rollback()
    {
        var workflow = Create();
        var request = Request();
        Assert.Null(Service.CheckQueueReceipt(workflow.Id, request));
        Sql("""
            CREATE TRIGGER ignore_fixture_receipt BEFORE INSERT ON workflow_queue_receipts
            BEGIN SELECT RAISE(IGNORE); END;
            """);
        Assert.Throws<InvalidDataException>(() => Service.RunRecoverable(workflow.Id, request));
        Assert.Null(Service.CheckQueueReceipt(workflow.Id, request));
        Assert.Empty(Rows.List());
        Sql("DROP TRIGGER ignore_fixture_receipt;");
        Assert.Equal(2, Service.RunRecoverable(workflow.Id, request).CreatedTaskIds.Count);
        Assert.Equal(2, Rows.List().Count);
    }

    [Fact]
    public async Task Concurrent_same_nonce_calls_join_one_graph()
    {
        var workflow = Create();
        var request = Request();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<WorkflowService.QueueReceipt> Run() => Task.Run(async () =>
        {
            await ready.Task;
            return Service.RunRecoverable(workflow.Id, request);
        });
        var a = Run();
        var b = Run();
        ready.SetResult();
        var receipts = await Task.WhenAll(a, b);
        Assert.Equal(receipts[0].CreatedTaskIds, receipts[1].CreatedTaskIds);
        Assert.Equal(2, Rows.List().Count);
    }

    [Fact]
    public void Full_store_rejects_new_nonce_but_preserves_original_receipts_and_legacy_behavior()
    {
        var workflow = Create();
        var request = Request();
        var first = Service.RunRecoverable(workflow.Id, request);
        Sql("""
            WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM seq WHERE x<9999)
            INSERT INTO workflow_queue_receipts
            SELECT 'fixture-' || x, 'unused', 'unused', '[]' FROM seq;
            """);
        Assert.Throws<InvalidDataException>(() => Service.RunRecoverable(workflow.Id, Request()));
        Assert.Equal(first.CreatedTaskIds, Service.RunRecoverable(workflow.Id, request).CreatedTaskIds);
        Assert.Equal(2, Rows.List().Count);
        Assert.Empty(first.CreatedTaskIds.Intersect(Service.Run(workflow.Id, new() { Input = request.Input }).CreatedTaskIds));
        Assert.Equal(4, Rows.List().Count);
    }

    private void Sql(string statement)
    {
        using var connection = new SqliteConnection("Data Source=" + Path.Combine(_root.FullName, "orchestrator.db"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = statement;
        command.ExecuteNonQuery();
    }

    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _root.Delete(recursive: true); }
}
