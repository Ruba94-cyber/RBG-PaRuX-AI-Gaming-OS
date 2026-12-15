using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SemanticIndexBenchmarkChurnTests
{
    [Fact]
    public void Same_length_rewrites_have_distinct_observed_epochs_even_if_raw_writes_share_a_timestamp()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-semantic-churn-");
        try
        {
            string path = Path.Combine(temp.FullName, "fixture.cs");
            File.WriteAllText(path, "return 1;");
            SemanticIndexBenchmarkChurn.RecordInitialEpoch(path);
            DateTime before = File.GetLastWriteTimeUtc(path);
            long length = new FileInfo(path).Length;

            SemanticIndexBenchmarkChurn.RewritePreservingLength(path, () =>
            {
                File.WriteAllText(path, "return 2;");
                // Model a metadata-equivalent ordinary write on a coarser clock.
                File.SetLastWriteTimeUtc(path, before);
            });

            DateTime after = File.GetLastWriteTimeUtc(path);
            Assert.Equal(SemanticIndexBenchmarkChurn.InitialWriteUtc, before);
            Assert.Equal(SemanticIndexBenchmarkChurn.EditedWriteUtc, after);
            Assert.True(after > before);
            Assert.Equal(length, new FileInfo(path).Length);
            Assert.Equal("return 2;", File.ReadAllText(path));
            Assert.Equal(after, File.GetLastWriteTimeUtc(path)); // Read/no-op never restamps.
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void Unprepared_or_size_changing_edits_do_not_enter_the_measured_same_length_lane()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-semantic-churn-");
        try
        {
            string path = Path.Combine(temp.FullName, "fixture.py");
            File.WriteAllText(path, "return 1");
            File.SetLastWriteTimeUtc(path, SemanticIndexBenchmarkChurn.EditedWriteUtc);
            int writes = 0;
            Assert.Throws<InvalidDataException>(() =>
                SemanticIndexBenchmarkChurn.RewritePreservingLength(path, () => writes++));
            Assert.Equal(0, writes);

            SemanticIndexBenchmarkChurn.RecordInitialEpoch(path);
            Assert.Throws<InvalidDataException>(() =>
                SemanticIndexBenchmarkChurn.RewritePreservingLength(path, () => File.WriteAllText(path, "return 22")));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void Prepared_epochs_cover_only_the_existing_churn_indexes_not_the_rest_of_the_corpus()
    {
        const int fileCount = 50_000, edits = 500;
        var expected = Enumerable.Range(1, edits).Select(edit => edit * 7);
        Assert.True(expected.SequenceEqual(Enumerable.Range(0, fileCount)
            .Where(i => SemanticIndexBenchmarkChurn.Includes(i, edits))));
        Assert.True(expected.SequenceEqual(Enumerable.Range(1, edits).Select(SemanticIndexBenchmarkChurn.CorpusIndex)));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public void Every_benchmark_language_renames_one_exact_declaration_at_the_same_byte_length(int languageCount)
    {
        string[] extensions = [".cs", ".py", ".ts", ".go", ".java", ".js"];
        var probes = SemanticIndexBenchmarkChurn.SymbolProbes(500, languageCount,
            index => $"fixture/source{index:D6}{extensions[index % languageCount]}");
        Assert.Equal(languageCount, probes.Count);
        Assert.Equal(languageCount, probes.Select(probe => Path.GetExtension(probe.RelativePath)).Distinct().Count());
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-semantic-language-churn-");
        try
        {
            foreach (var probe in probes)
            {
                Assert.True(SemanticIndexBenchmarkChurn.Includes(probe.Index, 500));
                string path = Path.Combine(temp.FullName, probe.RelativePath);
                SemanticIndexV2MultiLanguage50kBenchmark.WriteFile(temp.FullName, probe.RelativePath, probe.Index, 1, null);
                Assert.Contains(probe.Before, File.ReadAllLines(path)[probe.Line - 1]);
                SemanticIndexBenchmarkChurn.RecordInitialEpoch(path);
                SemanticIndexBenchmarkChurn.RewritePreservingLength(path, () =>
                    SemanticIndexV2MultiLanguage50kBenchmark.WriteFile(temp.FullName, probe.RelativePath, probe.Index, 2, null,
                        renameChurnType: true));
                Assert.Contains(probe.After, File.ReadAllLines(path)[probe.Line - 1]);
                Assert.DoesNotContain(probe.Before, File.ReadAllText(path), StringComparison.Ordinal);
            }
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void Real_saved_symbol_reader_requires_the_current_exact_location_and_no_stale_symbol()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-semantic-churn-receipt-");
        try
        {
            string database = Path.Combine(temp.FullName, "index.db");
            string key = SavedRepoSymbolSearchPolicy.RepositoryKey(temp.FullName)!;
            string scope = SavedRepoSymbolSearchPolicy.ScopeTag(key);
            var probe = new SemanticIndexBenchmarkChurn.SymbolProbe(7, "file.go", "Mod000007", "Alt000007", 3);
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = database, Pooling = false
            }.ConnectionString);
            db.Open();
            using (var schema = db.CreateCommand())
            {
                schema.CommandText = "CREATE TABLE context_entities(id TEXT,name TEXT,source TEXT,entity_type TEXT,metadata_json TEXT);";
                schema.ExecuteNonQuery();
            }
            void Insert(string id, string name, int line)
            {
                using var insert = db.CreateCommand();
                insert.CommandText = "INSERT INTO context_entities VALUES($id,$name,$source,'symbol',$metadata);";
                insert.Parameters.AddWithValue("$id", id);
                insert.Parameters.AddWithValue("$name", name);
                insert.Parameters.AddWithValue("$source", "repo-index:" + key + "::" + probe.RelativePath);
                insert.Parameters.AddWithValue("$metadata", System.Text.Json.JsonSerializer.Serialize(new
                    { relativePath = probe.RelativePath, line }));
                insert.ExecuteNonQuery();
            }
            using var write = db.CreateCommand();
            bool Observe(bool edited) => SemanticIndexBenchmarkChurn.MatchesSymbolProbe(probe, scope, edited,
                name => SavedRepoSymbolReader.Read(database, key, name, CancellationToken.None,
                    probe.RelativePath, filterFile: true));

            Insert("older", probe.Before, probe.Line);
            Insert("old-alias", probe.Before + ".Version", 5);
            Assert.True(Observe(false));
            Assert.False(Observe(true));
            Insert("newer", probe.After, probe.Line);
            Insert("new-alias", probe.After + ".Version", 5);
            Assert.False(Observe(true)); // A renamed symbol must retire its predecessor, not only add a row.
            write.CommandText = "DELETE FROM context_entities WHERE id='older';";
            write.ExecuteNonQuery();
            Assert.False(Observe(true)); // Retiring only the old type can leave a stale alias.
            write.CommandText = "DELETE FROM context_entities WHERE id='old-alias';";
            write.ExecuteNonQuery();
            Assert.True(Observe(true));
            Insert("another", probe.After, 4);
            Assert.False(Observe(true)); // Ambiguous or wrong locations are not benchmark evidence.
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void File_membership_requires_an_exact_saved_declaration_or_a_confirmed_absent_file()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-semantic-membership-");
        try
        {
            string database = Path.Combine(temp.FullName, "index.db");
            string key = SavedRepoSymbolSearchPolicy.RepositoryKey(temp.FullName)!;
            string scope = SavedRepoSymbolSearchPolicy.ScopeTag(key);
            var probe = SemanticIndexBenchmarkChurn.MembershipProbe(7, "go/file.go");
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = database, Pooling = false
            }.ConnectionString);
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TABLE context_entities(id TEXT,name TEXT,source TEXT,entity_type TEXT,metadata_json TEXT);";
            command.ExecuteNonQuery();

            void Insert(string id, string name, string type, int line)
            {
                using var insert = db.CreateCommand();
                insert.CommandText = "INSERT INTO context_entities VALUES($id,$name,$source,$type,$metadata);";
                insert.Parameters.AddWithValue("$id", id);
                insert.Parameters.AddWithValue("$name", name);
                insert.Parameters.AddWithValue("$source", "repo-index:" + key + "::" + probe.RelativePath);
                insert.Parameters.AddWithValue("$type", type);
                insert.Parameters.AddWithValue("$metadata", System.Text.Json.JsonSerializer.Serialize(new
                    { relativePath = probe.RelativePath, line }));
                insert.ExecuteNonQuery();
            }

            bool Matches(bool indexed) => SemanticIndexBenchmarkChurn.MatchesFileMembership(probe, scope, indexed,
                SavedRepoSymbolReader.Read(database, key, probe.Name, default, probe.RelativePath, filterFile: true));
            Assert.True(Matches(false));
            Assert.False(Matches(true));
            Insert("file", "file.go", "file", 3);
            Assert.False(Matches(false)); // A surviving file row is not proof of deletion.
            Assert.False(Matches(true));  // A file row alone is not proof of declaration indexing.
            Insert("alias", probe.Name + ".Version", "symbol", 5);
            Assert.False(Matches(true));
            Insert("type", probe.Name, "symbol", 3);
            Assert.True(Matches(true));
            Insert("duplicate", probe.Name, "symbol", 4);
            Assert.False(Matches(true));
            command.CommandText = "DELETE FROM context_entities;";
            command.ExecuteNonQuery();
            Assert.True(Matches(false));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void The_opt_in_run_requires_persisted_membership_outside_all_three_measurement_windows()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, "tests", "PaRuX.Server.Tests",
            "SemanticIndexV2MultiLanguage50kBenchmark.cs"));
        int first = source.IndexOf("SemanticRepositorySyncResult initial", StringComparison.Ordinal);
        int incremental = source.IndexOf("SemanticRepositorySyncResult incremental", StringComparison.Ordinal);
        int noop = source.IndexOf("SemanticRepositorySyncResult noop", StringComparison.Ordinal);
        int end = source.IndexOf("int hitsAtK", StringComparison.Ordinal);
        foreach (var (begin, next, edited) in new[] { (first, incremental, false), (incremental, noop, true), (noop, end, true) })
        {
            string lane = source[begin..next];
            int proof = lane.IndexOf($"AssertFileMembership(edited: {(edited ? "true" : "false")})", StringComparison.Ordinal);
            int stopped = lane.IndexOf("clock.Stop();", StringComparison.Ordinal);
            Assert.True(stopped >= 0 && proof > stopped);
            int restarted = lane.IndexOf("clock.Restart();", StringComparison.Ordinal);
            Assert.True(restarted < 0 || proof < restarted);
        }
        Assert.Contains("BENCH50K verifiedAddedFiles=", source);
    }

    [Fact]
    public void Benchmark_prepares_churn_outside_timing_without_forcing_content_hashes_on_the_no_op_lane()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, "tests", "PaRuX.Server.Tests",
            "SemanticIndexV2MultiLanguage50kBenchmark.cs"));
        int initial = source.IndexOf("SemanticRepositorySyncResult initial", StringComparison.Ordinal);
        int edit = source.IndexOf("SemanticIndexBenchmarkChurn.RewritePreservingLength(", StringComparison.Ordinal);
        int stamp = source.IndexOf("SemanticIndexBenchmarkChurn.RecordInitialEpoch(", StringComparison.Ordinal);
        int incrementalTimer = source.IndexOf("clock.Restart();", initial, StringComparison.Ordinal);
        int noop = source.IndexOf("SemanticRepositorySyncResult noop", StringComparison.Ordinal);
        Assert.True(stamp >= 0 && stamp < initial && initial < edit && edit < incrementalTimer && incrementalTimer < noop);
        Assert.True(!source.Contains("VerifyAllHashes = true", StringComparison.Ordinal));
    }
}
