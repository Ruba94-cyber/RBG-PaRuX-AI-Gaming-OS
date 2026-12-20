using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;
using Xunit.Abstractions;

namespace PaRuX.Server.Tests;

public sealed class KnowledgeFtsHydrationTests(ITestOutputHelper output)
{
    internal const string OptIn = "PARUX_BENCH_RAG_FTS";

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Full_text_hydration_preserves_ranked_passages_scores_and_citation_coordinates(bool exact, bool scoped)
    {
        using var fixture = new Fixture(48);
        var mode = exact ? KnowledgeSearchMode.Auto : KnowledgeSearchMode.Lexical;
        string query = exact ? "How do procedures KZ-178 and JQ-967 compare?" : "workshop maintenance stop bearing";
        string[]? sources = scoped ? ["scoped"] : null;
        IReadOnlyList<KnowledgeHit> first = fixture.Index.Search(query, mode, 10, sources);
        Assert.Equal(10, first.Count);
        Assert.Equal(10, first.Select(hit => hit.ChunkId).Distinct().Count());
        if (exact)
        {
            Assert.Contains("KZ-178", first[0].Text, StringComparison.Ordinal);
            Assert.Contains("JQ-967", first[1].Text, StringComparison.Ordinal);
        }
        foreach (var hit in first)
        {
            Assert.Contains("fixture index " + hit.ChunkId + " ", hit.Text, StringComparison.Ordinal);
            Assert.Equal((int?)((hit.ChunkId % 32) + 1), hit.Position.Page);
            Assert.Equal(hit.ChunkId * 300, hit.Position.CharOffset);
            Assert.Equal(((hit.ChunkId - 1) / 10) + 1, hit.IndexedFileId);
            Assert.Equal(((hit.ChunkId - 1) % 10) + 1, hit.IndexedChunkOrdinal);
            Assert.Equal(exact ? "exact" : "lexical", hit.Match);
            Assert.True(double.IsFinite(hit.Score) && hit.Score >= 1);
            if (scoped) Assert.Equal("scoped", hit.IndexedSourceId);
        }

        Assert.Equal(first.ToArray(), fixture.Index.Search(query, mode, 10, sources).ToArray());
        Assert.Empty(fixture.Index.Search(query, mode, 10, ["missing"]));
        Assert.Empty(fixture.Index.Search("unrepresented vocabulary zygotaxis", KnowledgeSearchMode.Lexical, 10, sources));
        Assert.Equal(first.ToArray(), fixture.Index.Search(query, mode, 10, sources).ToArray());
    }

    [Fact]
    public void Cancellation_during_second_hydration_does_not_publish_partial_results_or_retain_a_reader()
    {
        using var fixture = new Fixture(48);
        using var cancel = new CancellationTokenSource();
        const string query = "workshop maintenance stop bearing";
        var expected = fixture.Index.Search(query, KnowledgeSearchMode.Lexical);
        Assert.Equal(10, expected.Count);
        Assert.True(expected.Select(hit => hit.Score).Distinct().Count() < expected.Count);

        // Only hydration projects the file path. SQLite therefore executes
        // this fixture function during the second ranked-row lookup, not FTS.
        using (var connection = fixture.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                DROP VIEW kn_searchable_files;
                CREATE VIEW kn_searchable_files AS
                SELECT id, source_id, name, hash, tier, previous_indexed_version,
                       fixture_read_path(path) AS path FROM kn_files;
                """;
            command.ExecuteNonQuery();
        }

        int calls = 0;
        bool shouldCancel = true;
        fixture.Index.ConfigureConnectionForTests = connection =>
            connection.CreateFunction<string, string>("fixture_read_path", path =>
            {
                if (++calls == 2 && shouldCancel) cancel.Cancel();
                return path;
            });

        Assert.ThrowsAny<OperationCanceledException>(() =>
            fixture.Index.Search(query, KnowledgeSearchMode.Lexical, ct: cancel.Token));
        Assert.Equal(2, calls);

        shouldCancel = false;
        using (var connection = fixture.Open())
        using (var command = connection.CreateCommand())
        {
            // A truncating checkpoint is blocked when a previous reader
            // still owns a WAL snapshot (first column: busy).
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            Assert.Equal(0L, command.ExecuteScalar());
        }
        Assert.Equal(expected.ToArray(), fixture.Index.Search(query, KnowledgeSearchMode.Lexical).ToArray());
    }

    // Run this same test serially on baseline and candidate
    // (PARUX_BENCH_RAG_FTS=1, detailed logger, alternate revision order).
    // Only compare like-for-like output digests and warm measurements.
    [RagFtsBenchmarkFact, Trait("Category", "OptInLargeCorpus")]
    public void Warm_search_with_30k_chunks()
    {
        using var fixture = new Fixture(3000);
        var workloads = new (string Name, string Query, KnowledgeSearchMode Mode, int Count, string[]? Scope)[]
        {
            ("lexical-10", "workshop maintenance stop bearing", KnowledgeSearchMode.Lexical, 10, null),
            ("scoped-50", "workshop maintenance stop bearing", KnowledgeSearchMode.Lexical, 50, ["scoped"]),
            ("exact-10", "How do procedures KZ-178 and JQ-967 compare?", KnowledgeSearchMode.Auto, 10, null),
            ("scoped-exact-50", "How do procedures KZ-178 and JQ-967 compare?", KnowledgeSearchMode.Auto, 50, ["scoped"]),
            ("rare-10", "mechatronics", KnowledgeSearchMode.Lexical, 10, null)
        };
        foreach (var work in workloads)
        {
            IReadOnlyList<KnowledgeHit> Search() => fixture.Index.Search(work.Query, work.Mode, work.Count, work.Scope);
            IReadOnlyList<KnowledgeHit> expected = Search();
            Assert.Equal(work.Count, expected.Count);
            for (int i = 0; i < 3; i++) _ = Search();
            for (int i = 0; i < 8; i++)
            {
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                var hits = Search();
                double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
                Assert.Equal(expected.ToArray(), hits.ToArray());
                output.WriteLine(FormattableString.Invariant($"sample,{work.Name},{elapsed:F4},{bytes}"));
            }
            output.WriteLine($"proof,{work.Name},{Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(expected)))}");
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-fts-");
        private readonly string _db;
        public KnowledgeIndex Index { get; }

        public Fixture(int fileCount)
        {
            _db = Path.Combine(_root.FullName, "knowledge.db");
            Index = new KnowledgeIndex(_db) { GamingActive = () => false };
            try
            {
                Assert.True(Index.HasFts5);
                using var connection = Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    BEGIN IMMEDIATE;
                    WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<$files)
                    INSERT INTO kn_files(id,source_id,path,name,size,mtime_ticks,hash,tier,indexed_utc)
                    SELECT i, CASE WHEN i%3=0 THEN 'scoped' ELSE 'wider' END,
                    'docs/volume-'||i||'.txt', 'volume-'||i||'.txt', 4096, 100000+i, 'fixture-'||i, 'Full', '2026-01-01' FROM n;
                    WITH RECURSIVE n(i) AS (VALUES(1) UNION ALL SELECT i+1 FROM n WHERE i<$chunks)
                    INSERT INTO kn_chunks(id,file_id,ord,text,heading,page,char_offset)
                    SELECT i,((i-1)/10)+1,((i-1)%10)+1,
                    'fixture index '||i||' workshop maintenance stop bearing '||
                    CASE WHEN i%7=0 THEN 'diagnostic KZ-178' ELSE 'normal procedure' END ||
                    CASE WHEN i%11=0 THEN ' checklist JQ-967' ELSE '' END ||
                    CASE WHEN i%333=0 THEN ' special inspection mechatronics' ELSE '' END ||
                    CASE WHEN i%5=0 THEN ' '||i||' parallel maintenance schedule' ELSE '' END,
                    'Chapter '||i, (i%32)+1, i*300 FROM n;
                    INSERT INTO kn_fts(kn_fts) VALUES('rebuild');
                    INSERT INTO kn_tri(kn_tri) VALUES('rebuild');
                    COMMIT;
                    """;
                command.Parameters.AddWithValue("$files", fileCount);
                command.Parameters.AddWithValue("$chunks", fileCount * 10);
                command.ExecuteNonQuery();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal SqliteConnection Open()
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _db, Pooling = false }.ToString());
            connection.Open();
            return connection;
        }

        public void Dispose()
        {
            Index.Dispose();
            _root.Delete(recursive: true);
        }
    }
}

public sealed class RagFtsBenchmarkFactAttribute : FactAttribute
{
    public RagFtsBenchmarkFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(KnowledgeFtsHydrationTests.OptIn) != "1")
            Skip = $"Set {KnowledgeFtsHydrationTests.OptIn}=1 to run the synthetic 30,000 chunk benchmark.";
    }
}
