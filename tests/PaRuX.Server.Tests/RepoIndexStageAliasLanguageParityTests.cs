using System.Text;
using System.Text.Json;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RepoIndexStageAliasLanguageParityTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("parux-stage-alias-lang-");
    private string State => Path.Combine(_temp.FullName, "state");

    [Fact]
    public void Js_and_ts_module_variants_ruby_and_native_aliases_match_legacy_typed_projection()
    {
        string repo = _temp.CreateSubdirectory("source").FullName;
        Dictionary<string, string> sources = new(StringComparer.Ordinal)
        {
            ["mjs/measure.mjs"] = "export function MeasureMjs() { return 1; }\nexport class Panel {\n  refresh = () => 2;\n}\nexport const\n  LocalPanel = class InternalPanel {\n    stabilizePanel() {}\n    readPanel = () => true;\n  };\n",
            ["mjs/reader.mjs"] = "import { MeasureMjs } from './measure.mjs';\nexport function ReadMjs() { return MeasureMjs(); }\n",
            ["cjs/measure.cjs"] = "function MeasureCjs() { return 2; }\nmodule.exports = { MeasureCjs };\n",
            ["cjs/reader.cjs"] = "const { MeasureCjs } = require('./measure.cjs');\nfunction ReadCjs() { return MeasureCjs(); }\n",
            ["mts/measure.mts"] = "export function MeasureMts(value: number) { return value; }\n",
            ["mts/reader.mts"] = "import { MeasureMts } from './measure.mts';\nexport function ReadMts() { return MeasureMts(3); }\n",
            ["cts/measure.cts"] = "function MeasureCts(value: number) { return value; }\nexport { MeasureCts };\n",
            ["cts/reader.cts"] = "import { MeasureCts } from './measure.cts';\nfunction ReadCts() { return MeasureCts(4); }\n",
            ["ruby/measure.rb"] = "def measure_ruby()\n  5\nend\n",
            ["ruby/reader.rb"] = "require_relative 'measure'\ndef read_ruby()\n  measure_ruby()\nend\n",
            ["cpp/include/Base.h"] = "struct BaseReading { int value; };\n",
            ["cpp/include/MeasureCc.hh"] = "#include \"Base.h\"\nstruct CcReading { int value; };\n",
            ["cpp/measure.cc"] = "#include \"include/MeasureCc.hh\"\nint MeasureCc() { return 6; }\n",
            ["cpp/reader.cc"] = "#include \"include/MeasureCc.hh\"\nint ReadCc() { return MeasureCc(); }\n",
            ["cpp/include/MeasureCxx.hxx"] = "#include \"Base.h\"\nstruct CxxReading { int value; };\n",
            ["cpp/measure.cxx"] = "#include \"include/MeasureCxx.hxx\"\nint MeasureCxx() { return 7; }\n",
            ["cpp/reader.cxx"] = "#include \"include/MeasureCxx.hxx\"\nint ReadCxx() { return MeasureCxx(); }\n"
        };
        var captured = sources.Select(pair => new RepoIndexStageEvidence.InputFile(pair.Key,
            Encoding.UTF8.GetBytes(pair.Value))).ToArray();
        foreach (var file in captured)
        {
            string destination = Path.Combine(repo, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllBytes(destination, file.Content.ToArray());
        }

        var graph = new ContextGraphStore(State);
        int historyReads = 0;
        var legacy = new RepoIndexService(graph)
        {
            GitHistoryEvidenceProviderForTest = _ =>
            {
                historyReads++;
                return new Dictionary<string, (int CommitCount, long LastCommitUnix)>();
            }
        };
        legacy.ReindexFiles(repo, sources.Keys);
        Assert.Equal(1, historyReads); // fixed empty history, no Git process.

        string digest = RepoIndexStageEvidence.Build(repo, captured, default).SnapshotSha256;
        var staged = RepoIndexStageEvidence.PreparedRepoProjection.Prepare(repo, captured, digest, default);
        var live = graph.ExportSnapshot();
        var liveIds = live.Entities.ToDictionary(row => row.Id,
            row => Row(row.Source, row.EntityType, row.Name, row.MetadataJson), StringComparer.Ordinal);
        var stageIds = staged.Entities.ToDictionary(row => row.StageId,
            row => Row(row.Source, row.Kind == RepoIndexStageEvidence.EntityKind.File ? "file" : "symbol",
                row.Name, row.MetadataJson), StringComparer.Ordinal);
        Assert.Equal(sources.Count, staged.Sources.Count);
        Assert.Equal(Ordered(liveIds.Values), Ordered(stageIds.Values));
        Assert.Equal(Ordered(live.Relations.Select(edge => Row(edge.RelationType, edge.Source,
                liveIds[edge.FromEntityId], liveIds[edge.ToEntityId], edge.MetadataJson))),
            Ordered(staged.Edges.Select(edge => Row(LegacyKind(edge.Kind), edge.Source,
                stageIds[edge.FromStageId], stageIds[edge.ToStageId], edge.MetadataJson))));
        Assert.Equal(Ordered(graph.EnumerateTopologyInputs(RepoIndexService.RepoScope(repo)).Select(row =>
                Row(row.Source, liveIds[row.EntityId], row.ImportsJson, row.CallsJson))),
            Ordered(staged.Topology.Select(row =>
                Row(row.Source, stageIds[row.FileStageId], row.ImportsJson, row.CallsJson))));

        // Every admitted extension must have non-empty positive evidence, not just
        // equality of two projections that might both omit declarations/topology.
        var byId = staged.Entities.ToDictionary(row => row.StageId, StringComparer.Ordinal);
        Expect(RepoIndexStageEvidence.EdgeKind.Contains, "mjs/measure.mjs", "MeasureMjs");
        Expect(RepoIndexStageEvidence.EdgeKind.Contains, "mjs/measure.mjs", "refresh");
        var field = Assert.Single(staged.Entities, row => row.Name == "refresh");
        Assert.Contains("\"signature\":\"callable field refresh\"", field.MetadataJson);
        Assert.Contains("\"line\":3", field.MetadataJson);
        Expect(RepoIndexStageEvidence.EdgeKind.Contains, "mjs/measure.mjs", "LocalPanel");
        var binding = Assert.Single(staged.Entities, row => row.Name == "LocalPanel");
        Assert.Contains("\"signature\":\"class LocalPanel\"", binding.MetadataJson);
        Assert.Contains("\"line\":6", binding.MetadataJson);
        Expect(RepoIndexStageEvidence.EdgeKind.Contains, "mjs/measure.mjs", "stabilizePanel");
        var boundMethod = Assert.Single(staged.Entities, row => row.Name == "stabilizePanel");
        Assert.Contains("\"signature\":\"method stabilizePanel\"", boundMethod.MetadataJson);
        Assert.Contains("\"line\":7", boundMethod.MetadataJson);
        Expect(RepoIndexStageEvidence.EdgeKind.Contains, "mjs/measure.mjs", "readPanel");
        var boundField = Assert.Single(staged.Entities, row => row.Name == "readPanel");
        Assert.Contains("\"signature\":\"callable field readPanel\"", boundField.MetadataJson);
        Assert.Contains("\"line\":8", boundField.MetadataJson);
        Assert.DoesNotContain(staged.Entities, row => row.Name == "InternalPanel");
        Expect(RepoIndexStageEvidence.EdgeKind.Contains, "cjs/measure.cjs", "MeasureCjs");
        Expect(RepoIndexStageEvidence.EdgeKind.Contains, "mts/measure.mts", "MeasureMts");
        Expect(RepoIndexStageEvidence.EdgeKind.Contains, "cts/measure.cts", "MeasureCts");
        Expect(RepoIndexStageEvidence.EdgeKind.Contains, "ruby/measure.rb", "measure_ruby");
        Expect(RepoIndexStageEvidence.EdgeKind.Contains, "cpp/measure.cc", "MeasureCc");
        Expect(RepoIndexStageEvidence.EdgeKind.Contains, "cpp/measure.cxx", "MeasureCxx");
        Expect(RepoIndexStageEvidence.EdgeKind.Contains, "cpp/include/MeasureCc.hh", "CcReading");
        Expect(RepoIndexStageEvidence.EdgeKind.Contains, "cpp/include/MeasureCxx.hxx", "CxxReading");
        foreach (var (caller, target, symbol) in new[]
        {
            ("mjs/reader.mjs", "mjs/measure.mjs", "MeasureMjs"),
            ("cjs/reader.cjs", "cjs/measure.cjs", "MeasureCjs"),
            ("mts/reader.mts", "mts/measure.mts", "MeasureMts"),
            ("cts/reader.cts", "cts/measure.cts", "MeasureCts"),
            ("ruby/reader.rb", "ruby/measure.rb", "measure_ruby"),
            ("cpp/reader.cc", "cpp/include/MeasureCc.hh", "MeasureCc"),
            ("cpp/reader.cxx", "cpp/include/MeasureCxx.hxx", "MeasureCxx")
        })
        {
            Expect(RepoIndexStageEvidence.EdgeKind.DependsOn, caller, target);
            Expect(RepoIndexStageEvidence.EdgeKind.Calls, caller, symbol);
        }
        Expect(RepoIndexStageEvidence.EdgeKind.DependsOn, "cpp/include/MeasureCc.hh", "cpp/include/Base.h");
        Expect(RepoIndexStageEvidence.EdgeKind.DependsOn, "cpp/include/MeasureCxx.hxx", "cpp/include/Base.h");

        void Expect(RepoIndexStageEvidence.EdgeKind kind, string from, string to) =>
            Assert.Contains(staged.Edges, edge => edge.Kind == kind &&
                byId[edge.FromStageId].Name == from && byId[edge.ToStageId].Name == to);
    }

    [Fact]
    public void Newly_admitted_module_aliases_do_not_relax_the_snapshot_file_count_cap()
    {
        string repo = _temp.CreateSubdirectory("source").FullName;
        var files = Enumerable.Range(0, RepoIndexStageEvidence.MaxFiles + 1)
            .Select(i => new RepoIndexStageEvidence.InputFile($"module{i}.mjs",
                "export function Fixture() { return 1; }\n"u8.ToArray())).ToArray();
        Assert.Throws<InvalidDataException>(() => RepoIndexStageEvidence.Build(repo, files, default,
            (_, _) => throw new InvalidOperationException("Stage must not start for an over-count capture.")));
        Assert.False(Directory.Exists(State));
    }

    private static string Row(params string?[] cells) => JsonSerializer.Serialize(cells);
    private static string[] Ordered(IEnumerable<string> rows) => rows.Order(StringComparer.Ordinal).ToArray();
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
