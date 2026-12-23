using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.Orchestration;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkflowDependencyOrderTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("workflow-edge-order-fixture-");
    private TaskStore Rows => new(_root.FullName);

    [Fact]
    public void Reviewed_predecessor_order_survives_reopen_and_owns_the_first_bounded_result()
    {
        // Two opposite permutations guarantee at least one would lose reviewed priority
        // if the row reader reverted to the generated IDs' key order.
        var ids = Rows.CreateWorkflowTasks([
            new("Inert predecessor A", "review", []),
            new("Inert predecessor B", "review", []),
            new("Inert consumer A first", "review", [0, 1]),
            new("Inert consumer B first", "review", [1, 0]),
        ]);
        var reopened = Rows;
        Assert.Equal(new[] { ids[0], ids[1] }, reopened.Get(ids[2])!.DependsOnTaskIds);
        var bFirst = reopened.Get(ids[3])!;
        Assert.Equal(new[] { ids[1], ids[0] }, bFirst.DependsOnTaskIds);
        string body = new string('x', 3000);
        var preview = AgentDependencyEvidenceCompiler.Compile(bFirst.DependsOnTaskIds.Select(id =>
            new AgentDependencyEvidenceCompiler.Input(id, "review", "PASS",
                System.Text.Json.JsonSerializer.Serialize(new { summary = body }))), 1000);
        Assert.Equal(1, preview.DependencyCount);
        Assert.Contains("[DEPENDENCY RESULT " + ids[1], preview.PromptText);
        Assert.DoesNotContain("[DEPENDENCY RESULT " + ids[0], preview.PromptText);
    }

    [Fact]
    public void Legacy_edge_table_migrates_idempotently_without_reinterpreting_generic_edges()
    {
        var old = Rows;
        var one = old.Create(new() { Goal = "Inert first task" });
        var two = old.Create(new() { Goal = "Inert second task" });
        var expected = new[] { one.Id, two.Id }.OrderBy(id => id, StringComparer.Ordinal).ToArray();
        var generic = old.Create(new() { Goal = "Ordinary task", DependsOnTaskIds = expected.Reverse().ToList() });
        Sql("""
            ALTER TABLE agent_task_edges RENAME TO private_fixture_edges;
            CREATE TABLE agent_task_edges (
              task_id TEXT NOT NULL, depends_on_task_id TEXT NOT NULL, PRIMARY KEY (task_id, depends_on_task_id)
            );
            INSERT INTO agent_task_edges SELECT task_id, depends_on_task_id FROM private_fixture_edges;
            DROP TABLE private_fixture_edges;
            """);

        Assert.Equal(expected, Rows.Get(generic.Id)!.DependsOnTaskIds);
        Assert.Equal(expected, Rows.Get(generic.Id)!.DependsOnTaskIds);
        Assert.Equal(0L, (long)Sql("SELECT COUNT(*) FROM agent_task_edges WHERE workflow_ordinal IS NOT NULL;")!);
        Assert.Equal(1L, (long)Sql("SELECT COUNT(*) FROM pragma_table_info('agent_task_edges') WHERE name = 'workflow_ordinal';")!);
    }

    [Fact]
    public void Corrupt_or_skipped_ordered_edge_cannot_silently_commit()
    {
        var store = Rows;
        var ids = store.CreateWorkflowTasks([
            new("Inert A", "review", []), new("Inert B", "review", []), new("Inert C", "review", [1, 0]),
        ]);
        Assert.Throws<SqliteException>(() => Sql("UPDATE agent_task_edges SET workflow_ordinal = 64;"));
        Assert.Throws<SqliteException>(() => Sql("UPDATE agent_task_edges SET workflow_ordinal = 'not-an-ordinal';"));
        Assert.Throws<SqliteException>(() => Sql("UPDATE agent_task_edges SET workflow_ordinal = 0;"));
        Assert.Equal(new[] { ids[1], ids[0] }, store.Get(ids[2])!.DependsOnTaskIds);

        Sql("""
            CREATE TRIGGER ignore_fixture_ordinal BEFORE INSERT ON agent_task_edges
            WHEN NEW.workflow_ordinal = 1 BEGIN SELECT RAISE(IGNORE); END;
            """);
        Assert.Throws<InvalidDataException>(() => store.CreateWorkflowTasks([
            new("New inert A", "review", []), new("New inert B", "review", []), new("New inert C", "review", [1, 0]),
        ]));
        Assert.Equal(ids.OrderBy(id => id, StringComparer.Ordinal),
            Rows.List().Select(row => row.Id).OrderBy(id => id, StringComparer.Ordinal));
    }

    private object? Sql(string statement)
    {
        using var connection = new SqliteConnection("Data Source=" + Path.Combine(_root.FullName, "orchestrator.db"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = statement;
        return command.ExecuteScalar();
    }

    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _root.Delete(recursive: true); }
}
