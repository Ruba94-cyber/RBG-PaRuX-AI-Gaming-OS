using PaRuX.Server;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SemanticIndexBenchmarkChurnTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("cancelled")]
    [InlineData("stale")]
    [InlineData("wrong-workspace")]
    [InlineData("missing-manifest")]
    [InlineData("mutated-manifest")]
    public void Single_edit_and_untouched_id_witness_use_exact_saved_SQLite_state(string scenario)
    {
        var temp = Directory.CreateTempSubdirectory("parux-bench-one-edit-");
        string root = temp.CreateSubdirectory("repo").FullName;
        string state = temp.CreateSubdirectory("state").FullName;
        try
        {
            string[] extensions = [".cs", ".py", ".ts", ".go", ".java", ".js"];
            var stable = extensions.Select((ext, index) =>
                SemanticIndexBenchmarkChurn.MembershipProbe(index + 1, $"src/stable{index}{ext}")).ToArray();
            var isolated = new SemanticIndexBenchmarkChurn.SymbolProbe(0, "src/edit.cs", "Mod000000", "Alt000000", 2);
            const string bulkFile = "src/bulk.cs";
            int totalFiles = stable.Length + 2;
            void Write(string file, int index, int version = 1, bool rename = false) =>
                SemanticIndexV2MultiLanguage50kBenchmark.WriteFile(root, file, index, version, null, renameChurnType: rename);
            foreach (var witness in stable) Write(witness.RelativePath, witness.Index);
            Write(isolated.RelativePath, isolated.Index);
            Write(bulkFile, 7);
            string isolatedPath = Path.Combine(root, isolated.RelativePath);
            SemanticIndexBenchmarkChurn.RecordInitialEpoch(isolatedPath);
            SemanticIndexBenchmarkChurn.RecordInitialEpoch(Path.Combine(root, bulkFile));
            string key = Assert.IsType<string>(SavedRepoSymbolSearchPolicy.RepositoryKey(root));
            string scope = SavedRepoSymbolSearchPolicy.ScopeTag(key);
            var graph = new ContextGraphStore(state);
            var service = new SemanticIndexV2Service(state, new RepoIndexService(graph))
            {
                TypeScriptSourceForTests = _ => null, PythonSourceForTests = _ => null
            };
            service.Register(new() { Alias = "bench", RepositoryRoot = root });
            SavedRepoSymbolSearchResult Search(string name) => SavedRepoSymbolReader.Read(Path.Combine(state, "context-graph.db"),
                key, name, CancellationToken.None, isolated.RelativePath, filterFile: true);
            SemanticRepositorySyncResult Sync() => service.Sync(new() { Aliases = ["bench"] }).Repositories.Single();
            SemanticIndexBenchmarkChurn.StableIdentity Capture(SemanticIndexBenchmarkChurn.FileMembershipProbe witness) =>
                SemanticIndexBenchmarkChurn.CaptureStableIdentity(state, graph, root, witness, CancellationToken.None);

            Assert.True(Sync().FullRebuild);
            var baseline = stable.Select(Capture).ToArray();
            Assert.Equal(6, baseline.Select(item => item.FileId).Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(6, baseline.Select(item => item.SymbolId).Distinct(StringComparer.Ordinal).Count());
            SemanticIndexBenchmarkChurn.RewritePreservingLength(Path.Combine(root, bulkFile), () => Write(bulkFile, 7, 2));
            Assert.Equal(1, Sync().ChangedFiles);
            Assert.Equal(baseline, stable.Select(Capture));
            Assert.Equal(0, Sync().ChangedFiles);
            Assert.Equal(baseline, stable.Select(Capture));

            if (scenario is "missing-manifest" or "mutated-manifest")
            {
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false
                }.ToString());
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = scenario == "missing-manifest"
                    ? "DELETE FROM semantic_files WHERE alias='bench' AND relative_path=$file"
                    : "UPDATE semantic_files SET sha256=$changed WHERE alias='bench' AND relative_path=$file";
                command.Parameters.AddWithValue("$file", stable[0].RelativePath);
                command.Parameters.AddWithValue("$changed", new string(baseline[0].Digest[0] == '0' ? '1' : '0', 64));
                Assert.Equal(1, command.ExecuteNonQuery());
                if (scenario == "missing-manifest")
                    Assert.Throws<InvalidDataException>(() => Capture(stable[0]));
                else
                    Assert.NotEqual(baseline[0], Capture(stable[0]));
                return;
            }

            byte[] original = File.ReadAllBytes(isolatedPath);
            int writes = 0, calls = 0;
            void Rewrite() { writes++; Write(isolated.RelativePath, isolated.Index, 2, rename: true); }
            SemanticRepositorySyncResult Activate()
            {
                calls++;
                if (scenario == "stale")
                    return new() { Alias = "bench", RepositoryRoot = root, IndexedFiles = totalFiles, UnchangedFiles = totalFiles - 1, ChangedFiles = 1 };
                var result = Sync();
                if (scenario == "wrong-workspace") result.RepositoryRoot = Path.Combine(root, "other");
                return result;
            }
            if (scenario == "cancelled")
            {
                var stopped = new CancellationToken(canceled: true);
                Assert.Throws<OperationCanceledException>(() => SemanticIndexBenchmarkChurn.CaptureStableIdentity(
                    state, graph, root, stable[0], stopped));
                Assert.Throws<OperationCanceledException>(() => SemanticIndexBenchmarkChurn.MeasureSingleEdit(
                    isolated, scope, root, Search, Rewrite, Activate, totalFiles, stopped));
                Assert.Equal(0, writes);
                Assert.Equal(0, calls);
                Assert.Equal(original, File.ReadAllBytes(isolatedPath));
            }
            else if (scenario != "success")
            {
                Assert.Throws<InvalidDataException>(() => SemanticIndexBenchmarkChurn.MeasureSingleEdit(
                    isolated, scope, root, Search, Rewrite, Activate, totalFiles, CancellationToken.None));
                Assert.Equal(1, writes);
                Assert.Equal(1, calls);
            }
            else
            {
                TimeSpan time = SemanticIndexBenchmarkChurn.MeasureSingleEdit(
                    isolated, scope, root, Search, Rewrite, Activate, totalFiles, CancellationToken.None);
                Assert.True(time >= TimeSpan.Zero);
                Assert.Equal(1, writes);
                Assert.Equal(1, calls);
                Assert.Equal(original.Length, new FileInfo(isolatedPath).Length);
                Assert.Empty(Search(isolated.Before).Symbols);
                Assert.Contains(Search(isolated.After).Symbols, symbol => symbol.Name == isolated.After);
                Assert.Equal(baseline, stable.Select(Capture));
                Assert.Equal(0, Sync().ChangedFiles);
                Assert.Equal(baseline, stable.Select(Capture));
            }
        }
        finally
        {
            foreach (string file in new[] { "context-graph.db", "semantic-index-v2.db" })
                SqlitePoolIsolation.ClearDatabasePools(Path.Combine(state, file));
            temp.Delete(recursive: true);
        }
    }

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

    [Theory]
    [InlineData(5, 2)]
    [InlineData(6, 3)]
    public void Cross_file_import_fixtures_use_existing_slots_and_repoint_equal_length_import_text(int languages, int count)
    {
        string[] extensions = [".cs", ".py", ".ts", ".go", ".java", ".js"];
        string Relative(int index) => $"pkg{index / languages % 200:D3}/mod{index:D6}{extensions[index % languages]}";
        var declarations = SemanticIndexBenchmarkChurn.SymbolProbes(500, languages, Relative);
        var probes = SemanticIndexBenchmarkChurn.ImportProbes(declarations, 50_000, 500, languages * 200, Relative);
        Assert.Equal(count, probes.Count);
        foreach (var probe in probes.Values)
        {
            Assert.True(SemanticIndexBenchmarkChurn.Includes(probe.Source.Index, 500));
            Assert.False(SemanticIndexBenchmarkChurn.Includes(probe.Before.Index, 500));
            Assert.False(SemanticIndexBenchmarkChurn.Includes(probe.After.Index, 500));
            Assert.Equal(probe.Line(false).Length, probe.Line(true).Length); // Both strings are ASCII.
            Assert.Contains(probe.Before.Name, probe.Line(false));
            Assert.Contains(probe.After.Name, probe.Line(true));
            Assert.DoesNotContain(probe.Before.Name, probe.Line(true), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Real_small_corpus_import_churn_retires_stale_links_and_keeps_each_target_declaration()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-semantic-import-churn-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("fixture").FullName;
            string state = temp.CreateSubdirectory("state").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const int edits = 500;
            const int languageCount = 5;
            string Relative(int index) => SemanticIndexV2MultiLanguage50kBenchmark.RelativePath(index);
            var symbols = SemanticIndexBenchmarkChurn.SymbolProbes(edits, languageCount, Relative);
            var probes = SemanticIndexBenchmarkChurn.ImportProbes(symbols, 50_000, edits, languageCount * 200, Relative).Values;
            Assert.Equal(2, probes.Count());

            foreach (var probe in probes)
            {
                SemanticIndexV2MultiLanguage50kBenchmark.WriteFile(root, probe.Source.RelativePath, probe.Source.Index,
                    1, null, importLine: probe.Line(edited: false));
                SemanticIndexBenchmarkChurn.RecordInitialEpoch(Path.Combine(root, probe.Source.RelativePath));
                foreach (var target in new[] { probe.Before, probe.After })
                    SemanticIndexV2MultiLanguage50kBenchmark.WriteFile(root, target.RelativePath, target.Index, 1, null);
            }

            var graph = new ContextGraphStore(state);
            var index = new SemanticIndexV2Service(state, new RepoIndexService(graph))
            { TypeScriptSourceForTests = _ => null, PythonSourceForTests = _ => null };
            index.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = ["fixture"] };
            Assert.Equal(6, Assert.Single(index.Sync(request).Repositories).IndexedFiles);
            string database = Path.Combine(state, "context-graph.db");
            bool Verified(SemanticIndexBenchmarkChurn.ImportProbe probe, bool edited) =>
                SemanticIndexBenchmarkChurn.MatchesImportProbe(probe, graph, root, database, edited);
            foreach (var probe in probes)
            {
                Assert.True(Verified(probe, edited: false));
                Assert.False(Verified(probe, edited: true));
                SemanticIndexBenchmarkChurn.RewritePreservingLength(Path.Combine(root, probe.Source.RelativePath),
                    () => SemanticIndexV2MultiLanguage50kBenchmark.WriteFile(root, probe.Source.RelativePath, probe.Source.Index,
                        2, null, renameChurnType: true, importLine: probe.Line(edited: true)));
            }

            var changed = Assert.Single(index.Sync(request).Repositories);
            Assert.False(changed.FullRebuild);
            Assert.Equal(2, changed.ChangedFiles);
            Assert.Equal(0, Assert.Single(index.Sync(request).Repositories).ChangedFiles);
            foreach (var probe in probes)
            {
                Assert.True(Verified(probe, edited: true));
                Assert.False(Verified(probe, edited: false));
            }

            var first = probes.First();
            string scope = RepoIndexService.RepoScope(root);
            string from = Assert.Single(graph.ListEntitiesBySource("file", scope + first.Source.RelativePath)).Id;
            string retired = Assert.Single(graph.ListEntitiesBySource("file", scope + first.Before.RelativePath)).Id;
            graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = from, ToEntityId = retired, RelationType = "DEPENDS_ON", Source = scope });
            Assert.False(Verified(first, edited: true));
        }
        finally
        {
            string state = Path.Combine(temp.FullName, "state");
            PaRuX.Server.SqlitePoolIsolation.ClearDatabasePools(Path.Combine(state, "context-graph.db"));
            PaRuX.Server.SqlitePoolIsolation.ClearDatabasePools(Path.Combine(state, "semantic-index-v2.db"));
            temp.Delete(recursive: true);
        }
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
    public void The_opt_in_run_requires_persisted_membership_and_cross_file_churn_outside_all_three_measurement_windows()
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
            int stopped = lane.IndexOf("clock.Stop();", StringComparison.Ordinal);
            int restarted = lane.IndexOf("clock.Restart();", StringComparison.Ordinal);
            foreach (string check in new[] { "AssertFileMembership", "AssertImportRefresh" })
            {
                int proof = lane.IndexOf($"{check}(edited: {(edited ? "true" : "false")})", StringComparison.Ordinal);
                Assert.True(stopped >= 0 && proof > stopped);
                Assert.True(restarted < 0 || proof < restarted);
            }
        }
        Assert.Contains("BENCH50K verifiedAddedFiles=", source);
        Assert.Contains("BENCH50K verifiedCrossFileImports=", source);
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
