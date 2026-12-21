using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RepoIndexHistoryStagingBatchTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-history-batch-");

    [Fact]
    public void Staging_keeps_exact_ordered_last_observations_and_original_scope()
    {
        const string prefix = "repo-index:fixture::";
        var graph = new ContextGraphStore(Path.Combine(_fixture.FullName, "state"));
        ContextEntityDto Add(string root, string path, int commits, long last) => graph.CreateEntity(new()
        {
            EntityType = "file", Name = path, Source = root + path,
            MetadataJson = FormattableString.Invariant($$"""{"gitCommitCount":{{commits}},"gitLastCommitUnix":{{last}}}""")
        });
        var unchanged = Add(prefix, "src/same.cs", 7, 500);
        var distinctCase = Add(prefix, "src/SAME.cs", 2, 125);
        var clamped = Add(prefix, "src/zero.cs", 0, 0);
        var changed = Add(prefix, "src/changed's.cs", 1, 200);
        _ = Add("repo-index:another::", "src/changed's.cs", 88, 123);
        var history = Enumerable.Range(0, 259).Select(i => ($"unindexed/history{i}.cs", 0, 0L)).ToArray();
        history[0] = (@"src\same.cs", 1, 10);
        history[1] = ("src/SAME.cs", 2, 125);
        history[126] = ("src/same.cs", 3, 300);
        history[127] = (@"src\zero.cs", -3, -120);
        history[128] = ("src/changed's.cs", 1, 200);
        history[250] = (@"src\same.cs", 8, 510);
        history[256] = ("src/same.cs", 7, 500);
        history[257] = (@"src\changed's.cs", 17, 1000);

        Assert.Equal(changed.Id, Assert.Single(graph.ListFilesWithHistoryMismatch(prefix, history)).Id);
        AssertSameRecord(unchanged, graph.GetEntityBySource("file", unchanged.Source!));
        AssertSameRecord(distinctCase, graph.GetEntityBySource("file", distinctCase.Source!));
        AssertSameRecord(clamped, graph.GetEntityBySource("file", clamped.Source!));
        AssertSameRecord(changed, graph.GetEntityBySource("file", changed.Source!));
    }

    [Fact]
    public void Failed_staging_does_not_mutate_graph_and_a_new_call_keeps_its_own_input()
    {
        const string prefix = "repo-index:fixture::";
        var graph = new ContextGraphStore(Path.Combine(_fixture.FullName, "state"));
        var original = graph.CreateEntity(new()
        {
            EntityType = "file", Name = "only.cs", Source = prefix + "only.cs",
            MetadataJson = """{"gitCommitCount":1,"gitLastCommitUnix":25}"""
        });
        IEnumerable<(string, int, long)> Interrupted()
        {
            yield return ("only.cs", 50, 100);
            for (int i = 0; i < 128; i++) yield return ($"not-indexed/{i}.cs", 2, 99);
            throw new InvalidOperationException("Synthetic iteration failure.");
        }
        Assert.Throws<InvalidOperationException>(() => graph.ListFilesWithHistoryMismatch(prefix, Interrupted()));
        Assert.Empty(graph.ListFilesWithHistoryMismatch(prefix, [("only.cs", 1, 25)]));
        Assert.Equal(original.Id, Assert.Single(graph.ListFilesWithHistoryMismatch(prefix, [])).Id);
        AssertSameRecord(original, graph.GetEntityBySource("file", original.Source!));
    }

    [Fact]
    public void One_changed_projection_keeps_untouched_file_symbol_and_manual_relation_ids()
    {
        string repo = Path.Combine(_fixture.FullName, "repo");
        Directory.CreateDirectory(repo);
        var history = Enumerable.Range(0, 254).ToDictionary(i => $"unindexed/history{i}.js", _ => (0, 0L));
        history["target.js"] = (1, 150);
        history["caller.js"] = (2, 160);
        history["stable.js"] = (3, 170);
        var graph = new ContextGraphStore(Path.Combine(_fixture.FullName, "state"));
        var index = new RepoIndexService(graph) { GitHistoryEvidenceProviderForTest = _ => history };
        File.WriteAllText(Path.Combine(repo, "target.js"), "export function anchor() { return 1; }");
        File.WriteAllText(Path.Combine(repo, "caller.js"), "export function caller() { return anchor(); }");
        File.WriteAllText(Path.Combine(repo, "stable.js"), "export function stable() { return 7; }");
        index.ReindexFiles(repo, ["target.js", "caller.js", "stable.js"]);
        var stable = graph.ListEntities("symbol").Single(row => row.Name == "stable");
        var caller = graph.ListEntities("symbol").Single(row => row.Name == "caller");
        var callerFile = graph.ListEntities("file").Single(row => row.Name == "caller.js");
        var path = graph.ListEntities("file").Single(row => row.Name == "stable.js");
        var manual = graph.CreateRelation(new()
        {
            FromEntityId = caller.Id, ToEntityId = stable.Id, RelationType = "MANUAL_WITNESS", Source = "manual"
        });

        history["target.js"] = (5, 550);
        File.WriteAllText(Path.Combine(repo, "target.js"), "export function anchor() { return 2; }");
        index.ReindexFile(repo, "target.js");

        AssertSameRecord(path, graph.ListEntities("file").Single(row => row.Name == "stable.js"));
        AssertSameRecord(stable, graph.ListEntities("symbol").Single(row => row.Name == "stable"));
        AssertSameRecord(caller, graph.ListEntities("symbol").Single(row => row.Name == "caller"));
        Assert.Contains(graph.GetNeighborhood(caller.Id)!.OutgoingRelations, edge => edge.Id == manual.Id);
        AssertSameRecord(callerFile, graph.ListEntities("file").Single(row => row.Name == "caller.js"));
        Assert.Contains(graph.GetNeighborhood(callerFile.Id)!.OutgoingRelations, edge => edge.RelationType == "CALLS"
            && edge.ToEntityId == graph.ListEntities("symbol").Single(row => row.Name == "anchor").Id);
        Assert.Contains("\"gitCommitCount\":5", graph.ListEntities("file").Single(row => row.Name == "target.js").MetadataJson);
    }

    private static void AssertSameRecord(ContextEntityDto expected, ContextEntityDto? current)
    {
        Assert.NotNull(current);
        Assert.Equal((expected.Id, expected.EntityType, expected.Name, expected.Source, expected.MetadataJson,
            expected.CreatedUtc, expected.UpdatedUtc),
            (current!.Id, current.EntityType, current.Name, current.Source, current.MetadataJson,
            current.CreatedUtc, current.UpdatedUtc));
    }

    public void Dispose()
    {
        try { SqlitePoolIsolation.ClearDatabasePools(Path.Combine(_fixture.FullName, "state", "context-graph.db")); }
        finally { _fixture.Delete(recursive: true); }
    }
}
