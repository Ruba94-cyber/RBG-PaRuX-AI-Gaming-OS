using Microsoft.Data.Sqlite;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RagMissingDocumentPruneTests
{
    [Fact]
    public void Only_absent_documents_for_the_reviewed_source_are_committed()
    {
        using var db = Create();
        bool changed = Prune(db, () => { });
        Assert.True(changed);
        Assert.Equal("keep,other", ReadIds(db, "rag_documents"));
        Assert.Equal("keep,other", ReadIds(db, "rag_chunks"));
        Assert.Equal("keep,other", ReadIds(db, "rag_chunk_embeddings"));
        Assert.False(Prune(db, () => { }));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Retirement_rolls_back_documents_chunks_and_provider_vectors(bool gaming, bool lastDelete)
    {
        using var db = Create();
        using var cancel = new CancellationTokenSource();
        bool retire = false;
        int removed = 0;
        db.CreateFunction("fixture_retire", () =>
        {
            if (++removed == (lastDelete ? 2 : 1))
            {
                retire = true;
                if (!gaming) cancel.Cancel();
            }
            return 0;
        });
        Exec(db, "CREATE TEMP TRIGGER retire AFTER DELETE ON rag_documents BEGIN SELECT fixture_retire(); END;");

        Action admission = () =>
        {
            cancel.Token.ThrowIfCancellationRequested();
            if (retire) throw new InvalidOperationException("fixture gaming enabled");
        };
        if (gaming)
            Assert.Throws<InvalidOperationException>(() => Prune(db, admission));
        else
            Assert.Throws<OperationCanceledException>(() => Prune(db, admission));
        Assert.True(retire);
        AssertIntact(db);
    }

    [Fact]
    public void Sql_failure_after_first_candidate_leaves_no_partial_prune()
    {
        using var db = Create();
        int attempted = 0;
        db.CreateFunction("fixture_failed", () => ++attempted == 2 ? 1 : 0);
        Exec(db, """
            CREATE TEMP TRIGGER fail_second BEFORE DELETE ON rag_documents
            WHEN fixture_failed() = 1 BEGIN SELECT RAISE(ABORT, 'fixture write failure'); END;
            """);

        Assert.Throws<SqliteException>(() => Prune(db, () => { }));
        Assert.Equal(2, attempted);
        AssertIntact(db);
    }

    [Fact]
    public void Stale_registration_refuses_the_sweep_before_any_write()
    {
        using var db = Create();
        Assert.Throws<InvalidOperationException>(() => RagMissingDocumentPrune.Apply(db, "fixture-source",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase), () => { }, _ => throw new InvalidOperationException("fixture stale registration")));
        AssertIntact(db);
    }

    [Fact]
    public void Differently_cased_inventory_name_does_not_keep_stale_exact_path()
    {
        using var db = Create();
        Exec(db, """
            INSERT INTO rag_documents VALUES ('new-case', 'fixture-source', 'Keep.txt');
            INSERT INTO rag_chunks VALUES ('new-case', 'new-case');
            INSERT INTO rag_chunk_embeddings VALUES ('new-case');
            """);

        // Deliberately pass the former caller's case-insensitive collection to
        // ensure reconciliation uses its persisted path semantics instead.
        var observed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Keep.txt" };
        Assert.True(RagMissingDocumentPrune.Apply(db, "fixture-source", observed, () => { },
            tx => Assert.Same(db, tx.Connection)));
        foreach (string table in new[] { "rag_documents", "rag_chunks", "rag_chunk_embeddings" })
            Assert.Equal("new-case,other", ReadIds(db, table));
        Assert.False(RagMissingDocumentPrune.Apply(db, "fixture-source", observed, () => { }, _ => { }));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Keyset_batches_progress_over_retained_and_deleted_rows_and_rollback_the_second_page(
        bool keepFirstPage, bool cancelSecondPage)
    {
        using var db = Create();
        Exec(db, """
            DELETE FROM rag_chunks;
            DELETE FROM rag_documents;
            CREATE INDEX ix_rag_documents_source ON rag_documents(source_id);
            WITH RECURSIVE n(i) AS (VALUES(0) UNION ALL SELECT i+1 FROM n WHERE i<300)
            INSERT INTO rag_documents(rowid, id, source_id, file_path)
            SELECT CASE i WHEN 0 THEN -9223372036854775808 WHEN 300 THEN 9223372036854775807 ELSE i-200 END,
            printf('doc-%03d', i), 'fixture-source', printf('doc-%03d.txt', i) FROM n;
            INSERT INTO rag_documents VALUES ('other', 'other-source', 'doc-129.txt');
            INSERT INTO rag_chunks SELECT id, id FROM rag_documents;
            INSERT INTO rag_chunk_embeddings SELECT id FROM rag_documents;
            """);

        string[] retained = Enumerable.Range(0, 301)
            .Where(i => keepFirstPage ? i < 128 || i == 299 : i is 1 or 256 or 299)
            .Select(i => $"doc-{i:D3}").ToArray();
        int readsAtFirstDelete = -1, admissions = 0, deleteCount = 0;
        using var cancellation = new CancellationTokenSource();
        db.CreateFunction("fixture_page_delete", () =>
        {
            if (++deleteCount == 1) readsAtFirstDelete = admissions;
            if (cancelSecondPage && deleteCount == 129) cancellation.Cancel();
            return 0;
        });
        Exec(db, "CREATE TEMP TRIGGER page_probe AFTER DELETE ON rag_documents BEGIN SELECT fixture_page_delete(); END;");

        bool Reconcile() => RagMissingDocumentPrune.Apply(db, "fixture-source",
            retained.Select(id => id + ".txt"),
            () => { admissions++; cancellation.Token.ThrowIfCancellationRequested(); },
            tx => Assert.Same(db, tx.Connection));

        string[] expected;
        if (cancelSecondPage)
        {
            Assert.Throws<OperationCanceledException>(() => Reconcile());
            Assert.Equal(129, deleteCount);
            expected = Enumerable.Range(0, 301).Select(i => $"doc-{i:D3}").ToArray();
        }
        else
        {
            Assert.True(Reconcile());
            Assert.Equal(301 - retained.Length, deleteCount);
            Assert.False(Reconcile());
            expected = retained;
        }
        foreach (string table in new[] { "rag_documents", "rag_chunks", "rag_chunk_embeddings" })
            Assert.Equal(string.Join(',', expected.Append("other")), ReadIds(db, table));

        // One 128-row page before the first deletion, or two if the first
        // page contains only retained IDs. This counts admission checkpoints,
        // not elapsed time or process RAM on the developer's machine.
        int firstDeleteBudget = keepFirstPage ? 270 : 140;
        Assert.InRange(readsAtFirstDelete, 1, firstDeleteBudget);
    }

    private static bool Prune(SqliteConnection db, Action admission) =>
        RagMissingDocumentPrune.Apply(db, "fixture-source", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "keep.txt" },
            admission, tx => Assert.Same(db, tx.Connection));

    private static void AssertIntact(SqliteConnection db)
    {
        const string expected = "gone1,gone2,keep,other";
        Assert.Equal(expected, ReadIds(db, "rag_documents"));
        Assert.Equal(expected, ReadIds(db, "rag_chunks"));
        Assert.Equal(expected, ReadIds(db, "rag_chunk_embeddings"));
    }

    private static SqliteConnection Create()
    {
        var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        Exec(db, """
            CREATE TABLE rag_documents(id TEXT PRIMARY KEY, source_id TEXT NOT NULL, file_path TEXT NOT NULL);
            CREATE TABLE rag_chunks(id TEXT PRIMARY KEY, document_id TEXT NOT NULL);
            CREATE TABLE rag_chunk_embeddings(chunk_id TEXT PRIMARY KEY);
            CREATE TRIGGER trg_rag_chunks_delete_embeddings AFTER DELETE ON rag_chunks
            BEGIN DELETE FROM rag_chunk_embeddings WHERE chunk_id = OLD.id; END;

            INSERT INTO rag_documents VALUES
              ('gone1','fixture-source','gone1.txt'), ('gone2','fixture-source','gone2.txt'),
              ('keep','fixture-source','keep.txt'), ('other','other-source','gone2.txt');
            INSERT INTO rag_chunks SELECT id, id FROM rag_documents;
            INSERT INTO rag_chunk_embeddings SELECT id FROM rag_chunks;
            """);
        return db;
    }

    private static string ReadIds(SqliteConnection db, string table)
    {
        using SqliteCommand command = db.CreateCommand();
        string column = table == "rag_chunk_embeddings" ? "chunk_id" : "id";
        command.CommandText = $"SELECT {column} FROM {table} ORDER BY {column};";
        using SqliteDataReader reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read()) ids.Add(reader.GetString(0));
        return string.Join(',', ids);
    }

    private static void Exec(SqliteConnection db, string sql)
    {
        using SqliteCommand command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
