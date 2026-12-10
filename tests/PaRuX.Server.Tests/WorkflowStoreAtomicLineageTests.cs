using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowStoreAtomicLineageTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "parux-workflow-lineage-" + Guid.NewGuid().ToString("N"));

    private WorkflowStore OpenStore() => new(_directory);

    private static CreateWorkflowRequest Request(string name, string? previous = null) => new()
    {
        Name = name,
        PreviousVersionId = previous,
        Steps = [new() { Name = "Fixture", Goal = "Store-only fixture" }]
    };

    [Fact]
    public async Task Simultaneous_appends_allow_one_successor_and_persist_it_on_reopen()
    {
        WorkflowDto parent = OpenStore().Create(Request("Parent"));
        using var start = new Barrier(2);
        Task<(WorkflowDto? Row, string? Error)> Attempt(string name) => Task.Run(() =>
        {
            WorkflowStore writer = OpenStore();
            Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(10)));
            try { return (writer.Create(Request(name, parent.Id)), (string?)null); }
            catch (InvalidDataException ex) { return ((WorkflowDto?)null, ex.Message); }
        });

        var attempts = await Task.WhenAll(Attempt("First"), Attempt("Second"));
        WorkflowDto winner = Assert.Single(attempts, value => value.Row is not null).Row!;
        Assert.Contains("latest version", Assert.Single(attempts, value => value.Error is not null).Error);
        WorkflowStore reopened = OpenStore();
        Assert.Equal(2, reopened.List().Count);
        Assert.Equal(1, reopened.Get(parent.Id)!.VersionNumber);
        Assert.Equal(2, reopened.Get(winner.Id)!.VersionNumber);
        Assert.Equal(parent.Id, reopened.Get(winner.Id)!.PreviousVersionId);
    }

    [Fact]
    public async Task Simultaneous_append_and_delete_have_exactly_one_success()
    {
        WorkflowDto parent = OpenStore().Create(Request("Parent"));
        using var start = new Barrier(2);
        Task<WorkflowDto?> append = Task.Run(() =>
        {
            WorkflowStore writer = OpenStore();
            Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(10)));
            try { return writer.Create(Request("Child", parent.Id)); }
            catch (InvalidDataException ex)
            {
                Assert.Equal("Previous workflow version not found.", ex.Message);
                return null;
            }
        });
        Task<bool> delete = Task.Run(() =>
        {
            WorkflowStore writer = OpenStore();
            Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(10)));
            return writer.Delete(parent.Id);
        });

        await Task.WhenAll(append, delete);
        WorkflowDto? child = await append;
        bool deleted = await delete;
        Assert.NotEqual(child is not null, deleted);
        WorkflowStore reopened = OpenStore();
        if (child is null)
        {
            Assert.Null(reopened.Get(parent.Id));
            Assert.Empty(reopened.List());
        }
        else
        {
            Assert.NotNull(reopened.Get(parent.Id));
            Assert.Equal(parent.Id, reopened.Get(child.Id)!.PreviousVersionId);
            Assert.Equal(2, reopened.List().Count);
        }
    }

    [Fact]
    public void Existing_branches_are_not_rewritten_and_each_leaf_can_still_append_or_delete()
    {
        WorkflowStore store = OpenStore();
        WorkflowDto parent = store.Create(Request("Parent"));
        WorkflowDto first = store.Create(Request("First", parent.Id));
        using (var sql = OpenIndependentConnection())
        using (SqliteCommand sibling = sql.CreateCommand())
        {
            sibling.CommandText = @"INSERT INTO workflows
(id, name, description, steps_json, version_number, previous_version_id, created_utc, updated_utc)
SELECT 'legacy-sibling', 'Legacy sibling', description, steps_json, version_number, previous_version_id, created_utc, updated_utc
FROM workflows WHERE id = $source;";
            sibling.Parameters.AddWithValue("$source", first.Id);
            Assert.Equal(1, sibling.ExecuteNonQuery());
        }

        Assert.False(store.Delete(parent.Id));
        Assert.Contains("latest version", Assert.Throws<InvalidDataException>(
            () => store.Create(Request("Third sibling", parent.Id))).Message);
        WorkflowDto descendant = store.Create(Request("Next", first.Id));
        WorkflowStore reopened = OpenStore();
        Assert.Equal(parent.Id, reopened.Get(first.Id)!.PreviousVersionId);
        Assert.Equal(parent.Id, reopened.Get("legacy-sibling")!.PreviousVersionId);
        Assert.Equal(2, reopened.Get("legacy-sibling")!.VersionNumber);
        Assert.Equal(first.Id, reopened.Get(descendant.Id)!.PreviousVersionId);
        Assert.Equal(3, reopened.Get(descendant.Id)!.VersionNumber);
        Assert.True(reopened.Delete("legacy-sibling"));
        Assert.False(reopened.Delete(parent.Id));
    }

    [Fact]
    public async Task Independent_sqlite_writer_committing_a_child_blocks_competing_delete()
    {
        WorkflowStore store = OpenStore();
        WorkflowDto parent = store.Create(Request("Parent"));
        using SqliteConnection sql = OpenIndependentConnection();
        using SqliteTransaction tx = sql.BeginTransaction(deferred: false);
        using (SqliteCommand writer = sql.CreateCommand())
        {
            writer.Transaction = tx;
            writer.CommandText = @"INSERT INTO workflows
(id, name, description, steps_json, version_number, previous_version_id, created_utc, updated_utc)
SELECT 'independent-child', 'Independent child', description, steps_json, version_number + 1, id, created_utc, updated_utc
FROM workflows WHERE id = $parent;";
            writer.Parameters.AddWithValue("$parent", parent.Id);
            Assert.Equal(1, writer.ExecuteNonQuery());
        }
        using var entered = new ManualResetEventSlim();
        Task<bool> delete = Task.Run(() =>
        {
            entered.Set();
            return store.Delete(parent.Id);
        });
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        tx.Commit();

        Assert.False(await delete);
        WorkflowStore reopened = OpenStore();
        Assert.NotNull(reopened.Get(parent.Id));
        Assert.Equal(parent.Id, reopened.Get("independent-child")!.PreviousVersionId);
    }

    private SqliteConnection OpenIndependentConnection()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_directory, "workflows.db"),
            Pooling = false,
            Cache = SqliteCacheMode.Private
        }.ToString());
        connection.Open();
        return connection;
    }

    public void Dispose()
    {
        using var pooled = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_directory, "workflows.db"),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString());
        SqliteConnection.ClearPool(pooled);
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
