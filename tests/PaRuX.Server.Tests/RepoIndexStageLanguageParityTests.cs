using System.Text;
using System.Text.Json;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RepoIndexStageLanguageParityTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("parux-stage-languages-");
    private string State => Path.Combine(_temp.FullName, "state");

    [Fact]
    public void Mixed_javascript_tsx_jsx_java_kotlin_go_use_same_live_projection_and_topology()
    {
        string repository = _temp.CreateSubdirectory("repo").FullName;
        Dictionary<string, string> inputs = new(StringComparer.Ordinal)
        {
            ["js/main.mjs"] = "import { named } from\n './other.js';\nimport defaultValue from\n './default.js';\nimport * as ns from\n './namespace.mjs';\nexport * from\n './star.mjs';\nexport { last } from\n './reexport.cjs';\nexport function start() { return named(); }",
            ["js/other.js"] = "export function named() {}",
            ["js/default.js"] = "export default 1;",
            ["js/namespace.mjs"] = "export const example = 1;",
            ["js/star.mjs"] = "export function star() {}",
            ["js/reexport.cjs"] = "function last() {}",
            ["ui/Widget.tsx"] = "export function RenderWidget() { return <span />; }\n",
            ["ui/Widget.test.tsx"] = "import { RenderWidget } from './Widget';\nexport function TestWidget() { return RenderWidget(); }\n",
            ["legacy/Panel.jsx"] = "export function RenderPanel() { return <div />; }\n",
            ["legacy/Panel.test.jsx"] = "import { RenderPanel } from './Panel';\nexport function TestPanel() { return RenderPanel(); }\n",
            ["java/MathBox.java"] = "package demo;\npublic final class MathBox {\n  public static int javaCompute() { return 7; }\n}\n",
            ["java/JavaCaller.java"] = "package other;\nimport demo.MathBox;\npublic final class JavaCaller {\n  public int useJava() { return MathBox.javaCompute(); }\n}\n",
            ["kotlin/KotlinBox.kt"] = "package demo\nclass KotlinBox {\n  fun kotlinCompute(): Int = 7\n}\n",
            ["kotlin/KotlinCaller.kt"] = "package other\nimport demo.KotlinBox\nclass KotlinCaller {\n  fun useKotlin(): Int = KotlinBox().kotlinCompute()\n}\n",
            ["go/compute.go"] = "package archive\nfunc GoCompute() int { return 7 }\n",
            ["go/caller.go"] = "package archive\nfunc UseGoCalculation() int { return GoCompute() }\n"
        };

        var captured = inputs.Select(pair => new RepoIndexStageEvidence.InputFile(pair.Key,
            Encoding.UTF8.GetBytes(pair.Value))).ToArray();
        foreach (var input in captured)
        {
            string file = Path.Combine(repository, input.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, input.Content.ToArray());
        }
        var store = new ContextGraphStore(State);
        int historyReads = 0;
        var live = new RepoIndexService(store)
        {
            GitHistoryEvidenceProviderForTest = _ =>
            {
                historyReads++;
                return new Dictionary<string, (int CommitCount, long LastCommitUnix)>();
            }
        };
        live.ReindexFiles(repository, inputs.Keys);
        Assert.Equal(1, historyReads);

        string snapshot = RepoIndexStageEvidence.Build(repository, captured, default).SnapshotSha256;
        var detached = RepoIndexStageEvidence.PreparedRepoProjection.Prepare(repository, captured, snapshot, default);
        var liveRows = store.ExportSnapshot();
        var expected = liveRows.Entities.ToDictionary(row => row.Id,
            row => Entity(row.Source!, row.EntityType, row.Name, row.MetadataJson), StringComparer.Ordinal);
        var actual = detached.Entities.ToDictionary(row => row.StageId,
            row => Entity(row.Source, row.Kind == RepoIndexStageEvidence.EntityKind.File ? "file" : "symbol",
                row.Name, row.MetadataJson), StringComparer.Ordinal);
        Assert.Equal(Ordered(expected.Values), Ordered(actual.Values));

        Assert.Equal(Ordered(liveRows.Relations.Select(row => Edge(row.RelationType, row.Source,
                expected[row.FromEntityId], expected[row.ToEntityId], row.MetadataJson))),
            Ordered(detached.Edges.Select(row => Edge(LegacyKind(row.Kind), row.Source,
                actual[row.FromStageId], actual[row.ToStageId], row.MetadataJson))));
        string scope = RepoIndexService.RepoScope(repository);
        Assert.Equal(Ordered(store.EnumerateTopologyInputs(scope).Select(row =>
                Input(row.Source, expected[row.EntityId], row.ImportsJson, row.CallsJson))),
            Ordered(detached.Topology.Select(row => Input(row.Source, actual[row.FileStageId], row.ImportsJson, row.CallsJson))));
        Assert.Equal(inputs.Count, detached.Sources.Count);

        // Positive contract: equality alone must not accept two empty or weakened parsers.
        foreach (string name in new[] { "RenderWidget", "RenderPanel", "javaCompute", "kotlinCompute", "GoCompute" })
            Assert.Contains(detached.Entities, row => row.Kind == RepoIndexStageEvidence.EntityKind.Symbol && row.Name == name);
        var byId = detached.Entities.ToDictionary(row => row.StageId, StringComparer.Ordinal);
        AssertEdge(RepoIndexStageEvidence.EdgeKind.DependsOn, "js/main.mjs", "js/other.js");
        AssertEdge(RepoIndexStageEvidence.EdgeKind.DependsOn, "js/main.mjs", "js/default.js");
        AssertEdge(RepoIndexStageEvidence.EdgeKind.DependsOn, "js/main.mjs", "js/namespace.mjs");
        AssertEdge(RepoIndexStageEvidence.EdgeKind.DependsOn, "js/main.mjs", "js/star.mjs");
        AssertEdge(RepoIndexStageEvidence.EdgeKind.DependsOn, "js/main.mjs", "js/reexport.cjs");
        AssertEdge(RepoIndexStageEvidence.EdgeKind.DependsOn, "ui/Widget.test.tsx", "ui/Widget.tsx");
        AssertEdge(RepoIndexStageEvidence.EdgeKind.DependsOn, "legacy/Panel.test.jsx", "legacy/Panel.jsx");
        AssertEdge(RepoIndexStageEvidence.EdgeKind.DependsOn, "java/JavaCaller.java", "java/MathBox.java");
        AssertEdge(RepoIndexStageEvidence.EdgeKind.DependsOn, "kotlin/KotlinCaller.kt", "kotlin/KotlinBox.kt");
        AssertEdge(RepoIndexStageEvidence.EdgeKind.Tests, "ui/Widget.test.tsx", "ui/Widget.tsx");
        AssertEdge(RepoIndexStageEvidence.EdgeKind.Tests, "legacy/Panel.test.jsx", "legacy/Panel.jsx");
        AssertEdge(RepoIndexStageEvidence.EdgeKind.Calls, "go/caller.go", "GoCompute");

        void AssertEdge(RepoIndexStageEvidence.EdgeKind kind, string from, string to) =>
            Assert.Contains(detached.Edges, edge => edge.Kind == kind && byId[edge.FromStageId].Name == from &&
                byId[edge.ToStageId].Name == to);
    }

    [Theory]
    [InlineData("unsupported.lua", false)]
    [InlineData("over-budget.tsx", true)]
    public void Expansion_does_not_enable_other_lexers_or_relax_capture_bounds(string path, bool oversized)
    {
        string repository = _temp.CreateSubdirectory("repo").FullName;
        byte[] content = oversized ? new byte[RepoIndexStageEvidence.MaxFileBytes + 1] :
            "class Example\nend\n"u8.ToArray();
        Assert.Throws<InvalidDataException>(() => RepoIndexStageEvidence.Build(repository,
            [new(path, content)], default, (_, _) => throw new InvalidOperationException("Stage must not start.")));
        Assert.False(Directory.Exists(State));
    }

    private static string Entity(string source, string kind, string name, string? metadata) =>
        JsonSerializer.Serialize(new[] { source, kind, name, metadata });
    private static string Edge(string kind, string? source, string from, string to, string? metadata) =>
        JsonSerializer.Serialize(new[] { kind, source, from, to, metadata });
    private static string Input(string source, string owner, string imports, string calls) =>
        JsonSerializer.Serialize(new[] { source, owner, imports, calls });
    private static string[] Ordered(IEnumerable<string> items) => items.Order(StringComparer.Ordinal).ToArray();
    private static string LegacyKind(RepoIndexStageEvidence.EdgeKind kind) => kind switch
    {
        RepoIndexStageEvidence.EdgeKind.Contains => "CONTAINS",
        RepoIndexStageEvidence.EdgeKind.Tests => "TESTS",
        RepoIndexStageEvidence.EdgeKind.DependsOn => "DEPENDS_ON",
        RepoIndexStageEvidence.EdgeKind.Calls => "CALLS",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, "context-graph.db"));
        _temp.Delete(recursive: true);
    }
}
