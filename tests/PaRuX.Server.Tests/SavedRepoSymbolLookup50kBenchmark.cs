using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;
using Xunit.Abstractions;

namespace PaRuX.Server.Tests;

/// <summary>Measures saved SQLite lookups only, not repository indexing, native acceptance, or competitors.</summary>
[Trait("Category", "Benchmark")]
[Trait("Benchmark", "SavedRepoSymbolLookup50k")]
public sealed class SavedRepoSymbolLookup50kBenchmark(ITestOutputHelper output)
{
    private const int FileCount = 50_000;
    private const int SymbolsPerFile = 4;
    private const int Repeats = 20;
    private const string Repository = "saved-symbol-fixture-v1";
    private static readonly string[] Extensions = ["cs", "py", "go", "rs", "tsx"];

    [BenchmarkOptInFact("PARUX_BENCH_SAVED_SYMBOL_50K")]
    public void Read_prebuilt_saved_symbols()
    {
        (string Label, string Query, int Count, bool Truncated)[] queries =
        [
            ("rare-unicode", "RAREÜNIQUETARGET", 17, false),
            ("no-result", "not found", 0, false),
            ("narrow-ascii", "StandardComponent009876", 4, false),
            ("common", "StandardComponent", 25, true)
        ];

        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-saved-symbol-bench-");
        try
        {
            string database = Path.Combine(temp.FullName, "context-graph.db");
            Seed(database);
            SavedRepoSymbolSearchResult Read(int index) =>
                SavedRepoSymbolReader.Read(database, Repository, queries[index].Query, CancellationToken.None);

            double[][] elapsed = queries.Select(_ => new double[Repeats]).ToArray();
            long[][] allocated = queries.Select(_ => new long[Repeats]).ToArray();
            var fingerprints = new string[queries.Length];
            for (int i = 0; i < queries.Length; i++)
            {
                var warmup = Read(i);
                Assert.Equal("indexed", warmup.Status);
                Assert.Equal(queries[i].Count, warmup.Symbols.Count);
                Assert.Equal(queries[i].Truncated, warmup.Truncated);
                fingerprints[i] = Fingerprint(warmup);
            }

            // Alternate ordering across rounds. Use the same cohort and machine per revision.
            for (int sample = 0; sample < Repeats; sample++)
            for (int position = 0; position < queries.Length; position++)
            {
                int i = (sample & 1) == 0 ? position : queries.Length - 1 - position;
                long before = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                var result = Read(i);
                elapsed[i][sample] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                allocated[i][sample] = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(fingerprints[i], Fingerprint(result));
            }

            output.WriteLine($"SAVED_SYMBOL_LOOKUP cohort={Repository} files={FileCount} rows={FileCount * SymbolsPerFile} " +
                $"samplesPerQuery={Repeats} warmupsPerQuery=1");
            for (int i = 0; i < queries.Length; i++)
            {
                Array.Sort(elapsed[i]);
                Array.Sort(allocated[i]);
                var (label, _, count, truncated) = queries[i];
                output.WriteLine(FormattableString.Invariant(
                    $"SAVED_SYMBOL_LOOKUP query={label} status=indexed count={count} truncated={truncated} fingerprint={fingerprints[i]} p50Ms={NearestRank(elapsed[i], 50):F3} p95Ms={NearestRank(elapsed[i], 95):F3} p50ThreadAllocatedBytes={NearestRank(allocated[i], 50)} p95ThreadAllocatedBytes={NearestRank(allocated[i], 95)}"));
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static T NearestRank<T>(T[] sorted, int percentile)
        => sorted[(sorted.Length * percentile + 99) / 100 - 1];

    // Hash the ordered public rows and result envelope, not machine-dependent performance or the temporary path.
    private static string Fingerprint(SavedRepoSymbolSearchResult result)
    {
        using var buffer = new MemoryStream();
        using (var fields = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            fields.Write(result.Status);
            fields.Write(result.Symbols.Count);
            fields.Write(result.Truncated);
            foreach (var symbol in result.Symbols)
            {
                fields.Write(symbol.Name);
                fields.Write(symbol.RelativePath);
                fields.Write(symbol.IndexedLine.HasValue);
                if (symbol.IndexedLine is int line) fields.Write(line);
            }
        }
        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }

    private static void Seed(string database)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database, Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE context_entities(
                id TEXT PRIMARY KEY, entity_type TEXT NOT NULL, name TEXT NOT NULL, metadata_json TEXT,
                source TEXT, created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL);
            CREATE INDEX ix_context_entities_type ON context_entities(entity_type);
            CREATE INDEX ix_context_entities_type_name ON context_entities(entity_type, name COLLATE NOCASE);
            CREATE INDEX ix_context_entities_source ON context_entities(source);
            """;
        command.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO context_entities VALUES ($id, 'symbol', $name, $meta, $source,
                '2024-01-01T00:00:00Z', '2024-01-01T00:00:00Z');
            """;
        var id = command.Parameters.Add("$id", SqliteType.Text);
        var name = command.Parameters.Add("$name", SqliteType.Text);
        var source = command.Parameters.Add("$source", SqliteType.Text);
        var metadata = command.Parameters.Add("$meta", SqliteType.Text);
        for (int file = 0; file < FileCount; file++)
        {
            string number = file.ToString("D6", CultureInfo.InvariantCulture);
            string relative = FormattableString.Invariant($"src/module{file % 1000:D4}/Component{number}.{Extensions[file % Extensions.Length]}");
            source.Value = $"repo-index:{Repository}::{relative}";
            metadata.Value = JsonSerializer.Serialize(new { relativePath = relative, line = 12 });
            for (int slot = 0; slot < SymbolsPerFile; slot++)
            {
                string member = slot.ToString(CultureInfo.InvariantCulture);
                id.Value = number + "/" + member;
                name.Value = slot == 0 && file % 3037 == 0
                    ? $"RareÜniqueTarget{number}" : $"StandardComponent{number}Member{member}";
                command.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }
}
