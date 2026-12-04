using System.Text;
using System.Text.Json;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RepoIndexStageNativeSourceParityTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("parux-stage-native-source-");
    private string State => Path.Combine(_temp.FullName, "state");

    [Fact]
    public void Rust_and_ordinary_native_sources_and_headers_match_legacy_projection()
    {
        string repo = _temp.CreateSubdirectory("repo").FullName;
        Dictionary<string, string> files = new(StringComparer.Ordinal)
        {
            ["native/include/Telemetry.h"] = "struct SamplePacket { int channel; };\n",
            ["native/collect.c"] = "#include \"native/include/Telemetry.h\"\nint collect_packet(void) { return 7; }\n",
            ["native/caller.c"] = "#include \"include/Telemetry.h\"\nint use_packet(void) { return collect_packet(); }\n",
            ["native/include/Reading.hpp"] = "struct ReadingItem { int value; };\n",
            ["native/read.cpp"] = "#include \"include/Reading.hpp\"\nint ReadCppValue() { return 5; }\n",
            ["native/cpp_caller.cpp"] = "#include \"include/Reading.hpp\"\nint CallCppReader() { return ReadCppValue(); }\n",
            ["rust/lib.rs"] = "pub mod calculator;\npub fn report_total() -> i32 {\n    calculator::sum_readings()\n}\n",
            ["rust/calculator/mod.rs"] = "pub fn sum_readings() -> i32 {\n    7\n}\n"
        };

        var capture = files.Select(pair =>
            new RepoIndexStageEvidence.InputFile(pair.Key, Encoding.UTF8.GetBytes(pair.Value))).ToArray();
        foreach (var file in capture)
        {
            string target = Path.Combine(repo, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, file.Content.ToArray());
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
        live.ReindexFiles(repo, files.Keys);
        Assert.Equal(1, historyReads); // Fixed empty fixture, not an invoked Git process.

        string digest = RepoIndexStageEvidence.Build(repo, capture, default).SnapshotSha256;
        var stage = RepoIndexStageEvidence.PreparedRepoProjection.Prepare(repo, capture, digest, default);
        var graph = store.ExportSnapshot();
        var liveById = graph.Entities.ToDictionary(row => row.Id,
            row => Row(row.Source, row.EntityType, row.Name, row.MetadataJson), StringComparer.Ordinal);
        var stageById = stage.Entities.ToDictionary(row => row.StageId,
            row => Row(row.Source, row.Kind == RepoIndexStageEvidence.EntityKind.File ? "file" : "symbol",
                row.Name, row.MetadataJson), StringComparer.Ordinal);
        Assert.Equal(Ordered(liveById.Values), Ordered(stageById.Values));
        Assert.Equal(files.Count, stage.Sources.Count);
        Assert.Equal(Ordered(graph.Relations.Select(row => Row(
                row.RelationType, row.Source, liveById[row.FromEntityId], liveById[row.ToEntityId], row.MetadataJson))),
            Ordered(stage.Edges.Select(row => Row(
                LegacyKind(row.Kind), row.Source, stageById[row.FromStageId], stageById[row.ToStageId], row.MetadataJson))));

        string scope = RepoIndexService.RepoScope(repo);
        Assert.Equal(Ordered(store.EnumerateTopologyInputs(scope).Select(row =>
                Row(row.Source, liveById[row.EntityId], row.ImportsJson, row.CallsJson))),
            Ordered(stage.Topology.Select(row =>
                Row(row.Source, stageById[row.FileStageId], row.ImportsJson, row.CallsJson))));

        // Require useful positive evidence, not two empty results that happen to agree.
        var byId = stage.Entities.ToDictionary(row => row.StageId, StringComparer.Ordinal);
        Expect(RepoIndexStageEvidence.EdgeKind.Contains, "native/include/Telemetry.h", "SamplePacket");
        Expect(RepoIndexStageEvidence.EdgeKind.Contains, "native/collect.c", "collect_packet");
        Expect(RepoIndexStageEvidence.EdgeKind.Contains, "native/include/Reading.hpp", "ReadingItem");
        Expect(RepoIndexStageEvidence.EdgeKind.Contains, "native/read.cpp", "ReadCppValue");
        Expect(RepoIndexStageEvidence.EdgeKind.Contains, "rust/calculator/mod.rs", "sum_readings");
        Expect(RepoIndexStageEvidence.EdgeKind.DependsOn, "native/collect.c", "native/include/Telemetry.h");
        Expect(RepoIndexStageEvidence.EdgeKind.DependsOn, "native/cpp_caller.cpp", "native/include/Reading.hpp");
        Expect(RepoIndexStageEvidence.EdgeKind.DependsOn, "rust/lib.rs", "rust/calculator/mod.rs");
        Expect(RepoIndexStageEvidence.EdgeKind.Calls, "native/caller.c", "collect_packet");
        Expect(RepoIndexStageEvidence.EdgeKind.Calls, "native/cpp_caller.cpp", "ReadCppValue");
        Expect(RepoIndexStageEvidence.EdgeKind.Calls, "rust/lib.rs", "sum_readings");

        void Expect(RepoIndexStageEvidence.EdgeKind kind, string from, string to) =>
            Assert.Contains(stage.Edges, edge => edge.Kind == kind &&
                byId[edge.FromStageId].Name == from && byId[edge.ToStageId].Name == to);
    }

    [Theory]
    [InlineData("unsupported.inl", false)]
    [InlineData("over-budget.cpp", true)]
    public void Native_source_stage_still_refuses_unverified_alias_and_oversized_source(string path, bool oversized)
    {
        string repo = _temp.CreateSubdirectory("repo").FullName;
        byte[] bytes = oversized ? new byte[RepoIndexStageEvidence.MaxFileBytes + 1]
            : "struct Fixture { int value; };\n"u8.ToArray();
        Assert.Throws<InvalidDataException>(() => RepoIndexStageEvidence.Build(repo, [new(path, bytes)], default,
            (_, _) => throw new InvalidOperationException("The fixture should refuse before creating a stage.")));
        Assert.False(Directory.Exists(State));
    }

    private static string Row(params string?[] cells) => JsonSerializer.Serialize(cells);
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
