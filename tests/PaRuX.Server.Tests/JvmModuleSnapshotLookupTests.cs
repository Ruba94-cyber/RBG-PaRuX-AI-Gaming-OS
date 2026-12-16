using System.Collections;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class JvmModuleSnapshotLookupTests
{
    [Fact]
    public void Reused_full_snapshot_leaf_lookup_visits_every_path_once_and_keeps_resolution_parity()
    {
        using var root = new Fixture();
        var paths = new CountingPaths(Enumerable.Range(0, 1000).Select(i => $"unrelated/File{i}.cs")
            .Concat(["jvm/Wanted.JAVA", "jvm/Wanted.kt", "first/Clash.java", "second/Clash.java", "third/Clash.JAVA"]));
        string[] specs = ["example.Wanted", "example.Clash", "example.wanted", "example.Absent"];
        var normal = Enumerable.Range(0, 25).Select(_ => RepoIndexService.ResolveImportSpecs(
            root.Project, "jvm/Main.java", specs, paths).ToArray()).ToArray();
        int oldVisits = paths.Visits;
        Assert.All(normal, targets => Assert.Equal(new[] { "jvm/Wanted.JAVA" }, targets));
        Assert.True(oldVisits > 25 * paths.Count);

        paths.Visits = 0;
        var leaves = new RepoIndexService.JvmModuleLeafLookup(paths, default);
        foreach (var expected in normal)
        {
            Assert.Equal(expected, RepoIndexService.ResolveImportSpecs(
                root.Project, "jvm/Main.java", specs, paths, leaves.Find));
            Assert.Equal(new[] { "jvm/Wanted.kt" }, RepoIndexService.ResolveImportSpecs(
                root.Project, "jvm/Main.kt", specs, paths, leaves.Find));
        }
        Assert.Equal(paths.Count, paths.Visits);
    }

    [Fact]
    public void Full_sqlite_graph_links_only_the_correct_language_and_refuses_competing_leafs()
    {
        using var fixture = new Fixture();
        fixture.Write("jvm/Main.java", "import demo.Wanted;\nimport demo.Clash;\nimport demo.wanted;\nclass Main {}");
        fixture.Write("jvm/Main.kt", "import demo.Wanted\nimport demo.Clash\nclass Main {}");
        fixture.Write("java/Wanted.java", "class Wanted {}");
        fixture.Write("kt/Wanted.kt", "class Wanted");
        fixture.Write("a/Clash.java", "class Clash {}");
        fixture.Write("b/Clash.java", "class Clash {}");
        fixture.Write("c/Clash.kt", "class Clash");

        var graph = new ContextGraphStore(fixture.State);
        var service = new SemanticIndexV2Service(fixture.State, new RepoIndexService(graph));
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = fixture.Project });
        var result = Assert.Single(service.Sync(new() { Aliases = new() { "fixture" } }).Repositories);
        Assert.True(result.FullRebuild);
        var files = graph.ListEntities("file");
        string[] Imports(string name)
        {
            string id = Assert.Single(files, row => row.Name == name).Id;
            return graph.GetNeighborhood(id)!.OutgoingRelations.Where(row => row.RelationType == "DEPENDS_ON")
                .Select(row => Assert.Single(files, file => file.Id == row.ToEntityId).Name)
                .OrderBy(path => path, StringComparer.Ordinal).ToArray();
        }
        Assert.Equal(new[] { "java/Wanted.java" }, Imports("jvm/Main.java"));
        Assert.Equal(new[] { "c/Clash.kt", "kt/Wanted.kt" }, Imports("jvm/Main.kt"));
    }

    private sealed class CountingPaths(IEnumerable<string> paths)
        : HashSet<string>(paths, StringComparer.OrdinalIgnoreCase), IReadOnlySet<string>
    {
        internal int Visits;
        IEnumerator<string> IEnumerable<string>.GetEnumerator() => Read().GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => Read().GetEnumerator();

        private IEnumerable<string> Read()
        {
            foreach (string path in (HashSet<string>)this)
            {
                Visits++;
                yield return path;
            }
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-jvm-snapshot-");
        public string Project => _root.CreateSubdirectory("project").FullName;
        public string State => _root.CreateSubdirectory("state").FullName;

        public void Write(string relative, string source)
        {
            string path = Path.Combine(Project, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, source);
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            _root.Delete(recursive: true);
        }
    }
}
