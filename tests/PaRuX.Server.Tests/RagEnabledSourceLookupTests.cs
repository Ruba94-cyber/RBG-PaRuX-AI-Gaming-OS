using System.Diagnostics;
using Microsoft.Data.Sqlite;
using PaRuX.Server;
using Xunit;
using Xunit.Abstractions;

namespace PaRuX.Server.Tests;

public sealed class RagEnabledSourceLookupTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-source-lookup-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_root, "rag", "rag.db");

    [Fact]
    public void Enabled_id_queries_match_the_registry_without_returning_disabled_or_missing_sources()
    {
        var rag = Seed();
        string first = rag.AddSource(Path.Combine(_root, "other-one")).Id;
        string second = rag.AddSource(Path.Combine(_root, "other-two")).Id;
        rag.SetSourceEnabled(first, false);

        Assert.Equal(rag.ListSources().Select(x => x.Id).Order(), rag.ListSourceIds(enabledOnly: false).Order());
        Assert.Equal(rag.ListSources().Where(x => x.Enabled).Select(x => x.Id).Order(), rag.ListEnabledSourceIds().Order());
        Assert.False(rag.IsEnabledSource(first));
        Assert.False(rag.IsEnabledSource("missing"));
        Assert.True(rag.IsEnabledSource(second));

        rag.SetSourceEnabled(second, false);
        Assert.False(rag.IsEnabledSource(second));
        Assert.DoesNotContain(second, rag.ListEnabledSourceIds());
    }

    [BenchmarkOptInFact("PARUX_MEASURE_SOURCE_LOOKUP")]
    public void Compare_registry_lookup_on_many_synthetic_folders()
    {
        var rag = Seed();
        const int rows = 1000;
        using (var connection = new SqliteConnection(SqlitePoolIsolation.BuildConnectionString(Database, SqliteOpenMode.ReadWrite, SqliteCacheMode.Shared)))
        {
            connection.Open();
            using var insert = connection.CreateCommand();
            insert.CommandText = """
                WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM n WHERE i+1 < $rows)
                INSERT INTO rag_sources(id, folder_path, added_utc, enabled)
                SELECT printf('fixture-%04d', i), printf('folder-%04d', i), '2026-01-01T00:00:00Z', i % 2 FROM n;
                """;
            insert.Parameters.AddWithValue("$rows", rows);
            Assert.Equal(rows, insert.ExecuteNonQuery());
        }

        string[] oldIds() => rag.ListSources().Where(x => x.Enabled).Select(x => x.Id).ToArray();
        bool oldSelected() => oldIds().Contains("fixture-0999");
        Assert.Equal(oldIds().Order(), rag.ListEnabledSourceIds().Order());
        Assert.True(oldSelected() && rag.IsEnabledSource("fixture-0999"));
        (double oldList, double newList) = Measure(() => _ = oldIds(), () => _ = rag.ListEnabledSourceIds());
        (double oldOne, double newOne) = Measure(() => _ = oldSelected(), () => _ = rag.IsEnabledSource("fixture-0999"));
        output.WriteLine($"Synthetic registry, {rows} added sources, median of 9 alternating pairs (warm; ms)");
        output.WriteLine(FormattableString.Invariant($"All enabled IDs: {oldList:F4} -> {newList:F4}; one enabled ID: {oldOne:F4} -> {newOne:F4}."));
    }

    private static (double, double) Measure(Action before, Action after)
    {
        double[] a = new double[9], b = new double[9];
        for (int i = 0; i < a.Length; i++)
        {
            if (i % 2 == 0) { a[i] = Time(before); b[i] = Time(after); }
            else { b[i] = Time(after); a[i] = Time(before); }
        }
        Array.Sort(a);
        Array.Sort(b);
        return (a[a.Length / 2], b[b.Length / 2]);

        static double Time(Action operation)
        {
            long start = Stopwatch.GetTimestamp();
            operation();
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
    }

    private RagStore Seed()
    {
        var rag = new RagStore(new EmbeddingService(Path.Combine(_root, "emb")), Path.Combine(_root, "rag"));
        rag.AddSource(Path.Combine(_root, "fixture-root"));
        return rag;
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Database);
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}
