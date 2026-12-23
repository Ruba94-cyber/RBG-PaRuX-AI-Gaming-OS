using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LargeImportReferrerTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-import-referrer-fixture-");
    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _fixture.Delete(recursive: true); }

    [Theory]
    [InlineData("bounded-ascii")]
    [InlineData("nul-import-fallback")]
    [InlineData("unicode-fallback")]
    [InlineData("control-fallback")]
    [InlineData("small-batch")]
    public void Matches_the_order_and_exact_scope_of_the_SQLite_literal_batches(string variant)
    {
        const string scope = "repo-index:fixture::";
        var graph = new ContextGraphStore(_fixture.FullName);
        string Token(int index) => $"stub_{index:0000}";
        List<string> tokens = Enumerable.Range(0, variant == "small-batch" ? 5 : 417).Select(Token).ToList();
        tokens[1] = "MIXED";
        tokens[3] = "%_";
        if (variant != "small-batch") tokens[408] = "/";
        if (variant == "unicode-fallback") tokens[5] = "ődk";
        if (variant == "control-fallback") tokens[5] = "fragment\0";
        tokens.Insert(9 >= tokens.Count ? tokens.Count : 9, "mixed");
        tokens.Add(string.Empty);

        List<(string Source, string EntityId, ContextGraphStore.TopologyInputs Inputs)> inputs = [];
        void Add(string prefix, string name, params string[] imports) =>
            inputs.Add((prefix + name, name, new(JsonSerializer.Serialize(imports), "[]")));
        Add(scope, "a.cpp", Token(203), Token(205), "unrelated");
        Add(scope, "b.ts", "e/MiXeD", Token(201) + Token(405), Token(2));
        Add(scope, "c.rs", "unicode-Ődk-and-ődk", (variant == "nul-import-fallback" ? "fragment\0" : "fragment_") + Token(2), "literal%_inside");
        Add(scope, "d.py", "path/separator", "no-match");
        Add("repo-index:fixture-other::", "a.cpp", "MIXED", Token(2), "literal%_inside", "foreign\0" + Token(2));
        Add("repo-index:fixture2::", "a.cpp", "MIXED");
        graph.UpsertTopologyInputs(inputs);

        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_fixture.FullName, "context-graph.db"), Pooling = false
        }.ToString());
        db.Open();
        var legacy = new HashSet<ContextGraphStore.TopologyImportReferrer>();
        foreach (string[] batch in tokens.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).Chunk(200))
        {
            using var command = db.CreateCommand();
            command.Parameters.AddWithValue("$prefix", scope);
            var parameters = batch.Select((term, index) =>
            {
                string key = "$p" + index;
                command.Parameters.AddWithValue(key, term);
                return "instr(lower(import_spec), lower(" + key + ")) > 0";
            });
            command.CommandText = "SELECT DISTINCT source, import_spec FROM repo_topology_import_refs "
                + "WHERE source >= $prefix AND source < $prefix || char(1114111) AND substr(source,1,length($prefix))=$prefix AND ("
                + string.Join(" OR ", parameters) + ");";
            using var reader = command.ExecuteReader();
            while (reader.Read()) legacy.Add(new(reader.GetString(0), reader.GetString(1)));
        }

        Assert.NotEmpty(legacy);
        Assert.Equal(legacy.ToArray(), graph.FindTopologyImportReferrers(scope, tokens));
        Assert.Equal(legacy.ToArray(), graph.FindTopologyImportReferrers(scope, tokens));
    }

    [Fact]
    public void Large_incremental_cpp_change_links_a_previously_unresolved_import_without_replacing_the_caller()
    {
        string root = _fixture.CreateSubdirectory("code").FullName;
        string state = _fixture.CreateSubdirectory("graphs").FullName;
        const string callerPath = "src/caller.cpp", targetPath = "src/late_target.h";
        void Write(string relative, string body)
        {
            string file = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, body);
        }

        Write(callerPath, "#include \"late_target.h\"\nvoid caller_marker() {}");
        for (int i = 0; i < 230; i++) Write($"filler/keep_{i:0000}.h", $"void keeper{i}();");
        var graph = new ContextGraphStore(state);
        var index = new RepoIndexService(graph) { GitHistoryEvidenceProviderForTest = _ => new Dictionary<string, (int, long)>() };
        var service = new SemanticIndexV2Service(state, index);
        service.Register(new() { Alias = "fixture", RepositoryRoot = root });
        var request = new SemanticIndexSyncRequest { Aliases = new() { "fixture" } };
        Assert.True(Assert.Single(service.Sync(request).Repositories).FullRebuild);
        ContextEntityDto FileRow(string path) => Assert.Single(graph.ListEntities("file"), file => file.Name == path);
        var caller = FileRow(callerPath);
        Assert.DoesNotContain(graph.GetNeighborhood(caller.Id)!.OutgoingRelations, item => item.RelationType == "DEPENDS_ON");

        for (int i = 0; i < 105; i++) Write($"delta/new_{i:0000}.h", $"void fresh{i}();");
        Write(targetPath, "void accepted_target();");
        var added = Assert.Single(service.Sync(request).Repositories);
        Assert.False(added.FullRebuild);
        Assert.Equal(106, added.AddedFiles);
        Assert.Equal(caller.Id, FileRow(callerPath).Id);
        Assert.Contains(graph.GetNeighborhood(caller.Id)!.OutgoingRelations,
            item => item.RelationType == "DEPENDS_ON" && item.ToEntityId == FileRow(targetPath).Id);

        File.Delete(Path.Combine(root, targetPath));
        for (int i = 0; i < 105; i++) Write($"delta/new_{i:0000}.h", $"void edited{i}();");
        var removed = Assert.Single(service.Sync(request).Repositories);
        Assert.False(removed.FullRebuild);
        Assert.Equal(1, removed.RemovedFiles);
        Assert.Equal(105, removed.ChangedFiles);
        Assert.Equal(caller.Id, FileRow(callerPath).Id);
        Assert.DoesNotContain(graph.GetNeighborhood(caller.Id)!.OutgoingRelations, item => item.RelationType == "DEPENDS_ON");
    }
}
