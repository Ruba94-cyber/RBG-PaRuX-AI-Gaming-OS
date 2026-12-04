using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Server.ContextGraph;
using Xunit;
using Evidence = PaRuX.Server.ContextGraph.RepoIndexStageEvidence;

namespace PaRuX.Server.Tests;

public sealed class RepoIndexStageTypedHistoryTests : IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("parux-stage-history-v2-");
    private string State => Path.Combine(_temp.FullName, "state");
    private const long FreshUnix = 1_720_000_000;
    private const long OlderUnix = 1_610_000_000;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Explicit_neutral_and_authored_history_match_actual_legacy_rows_without_reusing_v1_identity(bool authored)
    {
        string root = _temp.CreateSubdirectory("repo").FullName;
        var files = Sources();
        foreach (var file in files)
            File.WriteAllBytes(Path.Combine(root, file.RelativePath), file.Content.ToArray());

        Evidence.HistoryEntry[] historyRows = authored ? AuthoredRows() : [];
        var mode = authored ? Evidence.HistoryProvenance.Authored : Evidence.HistoryProvenance.Neutral;
        var plan = new Evidence.SuppliedHistoryPlan(mode, historyRows);
        var historyForLegacy = historyRows.Where(row => row.Observation.HasValue)
            .ToDictionary(row => row.RelativePath,
                row => (row.Observation!.Value.CommitCount, row.Observation.Value.LastCommitUnix), StringComparer.Ordinal);
        int historyReads = 0;
        var graph = new ContextGraphStore(State);
        var legacy = new RepoIndexService(graph) { GitHistoryEvidenceProviderForTest = _ =>
        {
            historyReads++;
            return historyForLegacy;
        }};
        legacy.ReindexFiles(root, files.Select(file => file.RelativePath));
        Assert.Equal(1, historyReads); // actual legacy method, no filesystem history or Git process.

        var v1 = Evidence.Build(root, files, default);
        Assert.Equal(Evidence.HistoryProvenance.LegacyUnspecified, v1.History);
        Assert.Equal(IndependentV1Digest(root, files), v1.SnapshotSha256);
        var v2 = Evidence.BuildWithHistory(root, files, plan, default);
        Assert.Equal(mode, v2.History);
        Assert.Equal(authored ? 2 : 0, v2.FilesWithSuppliedHistory);
        Assert.NotEqual(v1.SnapshotSha256, v2.SnapshotSha256);
        Assert.Equal(v2, Evidence.BuildWithHistory(root, files.Reverse().ToArray(),
            new(mode, historyRows.Reverse().ToArray()), default));

        var detached = Evidence.PreparedRepoProjection.PrepareWithHistory(root, files, plan, v2.SnapshotSha256, default);
        Assert.Equal(v2, detached.Evidence);
        var snapshot = graph.ExportSnapshot();
        var liveIds = snapshot.Entities.ToDictionary(row => row.Id,
            row => Row(row.Source, row.EntityType, row.Name, row.MetadataJson), StringComparer.Ordinal);
        var stagedIds = detached.Entities.ToDictionary(row => row.StageId,
            row => Row(row.Source, row.Kind == Evidence.EntityKind.File ? "file" : "symbol", row.Name, row.MetadataJson),
            StringComparer.Ordinal);
        Assert.Equal(Ordered(liveIds.Values), Ordered(stagedIds.Values));
        Assert.Equal(Ordered(snapshot.Relations.Select(edge => Row(edge.RelationType, edge.Source,
                liveIds[edge.FromEntityId], liveIds[edge.ToEntityId], edge.MetadataJson))),
            Ordered(detached.Edges.Select(edge => Row(LegacyKind(edge.Kind), edge.Source,
                stagedIds[edge.FromStageId], stagedIds[edge.ToStageId], edge.MetadataJson))));
        Assert.Equal(Ordered(graph.EnumerateTopologyInputs(RepoIndexService.RepoScope(root))
            .Select(row => Row(row.Source, liveIds[row.EntityId], row.ImportsJson, row.CallsJson))),
            Ordered(detached.Topology.Select(row =>
                Row(row.Source, stagedIds[row.FileStageId], row.ImportsJson, row.CallsJson))));

        Assert.Equal(3, detached.Sources.Count);
        Assert.Equal(3, detached.Entities.Count(row => row.Kind == Evidence.EntityKind.File));
        Assert.Equal(3, detached.Entities.Count(row => row.Kind == Evidence.EntityKind.Symbol));
        Assert.Contains(detached.Edges, edge => edge.Kind == Evidence.EdgeKind.DependsOn);
        Assert.Contains(detached.Edges, edge => edge.Kind == Evidence.EdgeKind.Calls);
        foreach (var entity in detached.Entities)
        {
            string relative = entity.Source[RepoIndexService.RepoScope(root).Length..];
            using var metadata = JsonDocument.Parse(entity.MetadataJson!);
            if (historyForLegacy.TryGetValue(relative, out var expected))
            {
                Assert.Equal(expected.CommitCount, metadata.RootElement.GetProperty("gitCommitCount").GetInt32());
                Assert.Equal(expected.LastCommitUnix, metadata.RootElement.GetProperty("gitLastCommitUnix").GetInt64());
            }
            else
            {
                Assert.False(metadata.RootElement.TryGetProperty("gitCommitCount", out _));
                Assert.False(metadata.RootElement.TryGetProperty("gitLastCommitUnix", out _));
            }
        }
    }

    [Fact]
    public void Ordered_v2_identity_uses_owned_bytes_and_history_instead_of_mutable_caller_buffers()
    {
        string root = _temp.CreateSubdirectory("repo").FullName;
        var files = Sources();
        byte[] mutable = files[0].Content.ToArray();
        files[0] = files[0] with { Content = mutable };
        var rows = AuthoredRows();
        var plan = new Evidence.SuppliedHistoryPlan(Evidence.HistoryProvenance.Authored, rows);
        var digest = Evidence.BuildWithHistory(root, files, plan, default).SnapshotSha256;
        var detached = Evidence.PreparedRepoProjection.PrepareWithHistoryForTests(root, files, plan, digest, default,
            (_, index) =>
            {
                if (index != 1) return;
                Array.Fill(mutable, (byte)' ');
                rows[0] = new("A.ts", new(19, 1_900_000_000));
            });
        Assert.Equal(digest, detached.Evidence.SnapshotSha256);
        var source = Assert.Single(detached.Sources, file => file.RelativePath == "A.ts");
        Assert.Equal<Evidence.HistoryObservation?>(new(3, FreshUnix), source.SuppliedHistory);
        Assert.Contains(detached.Entities, row => row.Name == "WriteTotal" &&
            row.MetadataJson!.Contains("\"gitCommitCount\":3", StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => Evidence.PreparedRepoProjection.PrepareWithHistoryForTests(
            root, files, plan, digest, default, (_, _) => throw new InvalidOperationException("Digest check must precede staging.")));
    }

    [Theory]
    [InlineData("new-count")]
    [InlineData("new-timestamp")]
    [InlineData("neutral-mode")]
    [InlineData("legacy-digest")]
    public void An_old_admitted_digest_cannot_authorize_changed_history_or_provenance(string change)
    {
        string root = _temp.CreateSubdirectory("repo").FullName;
        var files = Sources();
        var rows = AuthoredRows();
        var plan = new Evidence.SuppliedHistoryPlan(Evidence.HistoryProvenance.Authored, rows);
        string digest = Evidence.BuildWithHistory(root, files, plan, default).SnapshotSha256;
        switch (change)
        {
            case "new-count": rows[0] = new("A.ts", new(8, FreshUnix)); break;
            case "new-timestamp": rows[0] = new("A.ts", new(3, OlderUnix)); break;
            case "neutral-mode": plan = new(Evidence.HistoryProvenance.Neutral, []); break;
            default: digest = Evidence.Build(root, files, default).SnapshotSha256; break;
        }
        Assert.Throws<InvalidDataException>(() => Evidence.PreparedRepoProjection.PrepareWithHistoryForTests(
            root, files, plan, digest, default, (_, _) => throw new InvalidOperationException("Do not stage a mismatched digest.")));
    }

    [Theory]
    [InlineData("zero-count")]
    [InlineData("oversize-count")]
    [InlineData("zero-time")]
    [InlineData("oversize-time")]
    [InlineData("case-alias")]
    [InlineData("duplicate")]
    [InlineData("missing")]
    [InlineData("neutral-with-rows")]
    [InlineData("authored-without-observations")]
    public void Invalid_history_snapshot_is_refused_before_staging(string problem)
    {
        string root = _temp.CreateSubdirectory("repo").FullName;
        var rows = AuthoredRows();
        var provenance = Evidence.HistoryProvenance.Authored;
        switch (problem)
        {
            case "zero-count": rows[0] = new("A.ts", new(0, FreshUnix)); break;
            case "oversize-count": rows[0] = new("A.ts", new(RepoIndexService.MaximumGitCommitsToInspect + 1, FreshUnix)); break;
            case "zero-time": rows[0] = new("A.ts", new(3, 0)); break;
            case "oversize-time": rows[0] = new("A.ts", new(3, long.MaxValue)); break;
            case "case-alias": rows[0] = new("a.ts", new(3, FreshUnix)); break;
            case "duplicate": rows[1] = rows[0]; break;
            case "missing": rows = rows[..2]; break;
            case "neutral-with-rows": provenance = Evidence.HistoryProvenance.Neutral; break;
            case "authored-without-observations": rows = [new("A.ts", null), new("A.test.ts", null), new("B.ts", null)]; break;
        }
        Assert.Throws<InvalidDataException>(() => Evidence.PreparedRepoProjection.PrepareWithHistoryForTests(
            root, Sources(), new(provenance, rows), new string('A', 64), default,
            (_, _) => throw new InvalidOperationException("Invalid history must refuse before staging.")));
    }

    [Theory]
    [InlineData("file")]
    [InlineData("symbol")]
    public void Detached_receipt_refuses_a_staged_row_with_mismatched_history_metadata(string entityKind)
    {
        string root = _temp.CreateSubdirectory("repo").FullName;
        var plan = new Evidence.SuppliedHistoryPlan(Evidence.HistoryProvenance.Authored, AuthoredRows());
        var files = Sources();
        string digest = Evidence.BuildWithHistory(root, files, plan, default).SnapshotSha256;
        string? stageDirectory = null;
        var error = Assert.Throws<InvalidDataException>(() => Evidence.PreparedRepoProjection.PrepareWithHistoryForTests(
            root, files, plan, digest, default, (folder, index) =>
            {
                if (index != files.Length) return;
                stageDirectory = folder;
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = Path.Combine(folder, "context-graph.db"), Mode = SqliteOpenMode.ReadWrite, Pooling = false
                }.ToString());
                db.Open();
                using var update = db.CreateCommand();
                update.CommandText = @"UPDATE context_entities SET metadata_json=json_set(metadata_json,'$.gitCommitCount',99)
WHERE source=$source AND entity_type=$type;";
                update.Parameters.AddWithValue("$source", RepoIndexService.RepoScope(root) + "A.ts");
                update.Parameters.AddWithValue("$type", entityKind);
                Assert.Equal(1, update.ExecuteNonQuery());
            }));
        Assert.Contains("history disagrees", error.Message, StringComparison.Ordinal);
        Assert.NotNull(stageDirectory);
        Assert.False(Directory.Exists(stageDirectory));
    }

    private static Evidence.InputFile[] Sources() =>
    [
        new("A.ts", "export function WriteTotal() { return 5; }\n"u8.ToArray()),
        new("A.test.ts", "import { WriteTotal } from './A';\nexport function TestTotal() { return WriteTotal(); }\n"u8.ToArray()),
        new("B.ts", "export function Unrelated() { return 3; }\n"u8.ToArray())
    ];

    private static Evidence.HistoryEntry[] AuthoredRows() =>
        [new("A.ts", new(3, FreshUnix)), new("A.test.ts", new(1, OlderUnix)), new("B.ts", null)];

    private static string IndependentV1Digest(string root, IEnumerable<Evidence.InputFile> inputs)
    {
        using var bytes = new MemoryStream();
        bytes.Write("parux-repo-stage-v1"u8);
        Write(Encoding.UTF8.GetBytes(root));
        foreach (var file in inputs.OrderBy(input => input.RelativePath, StringComparer.Ordinal))
        {
            Write(Encoding.UTF8.GetBytes(file.RelativePath));
            Write(file.Content.Span);
        }
        return Convert.ToHexString(SHA256.HashData(bytes.ToArray()));

        void Write(ReadOnlySpan<byte> content)
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, content.Length);
            bytes.Write(length);
            bytes.Write(content);
        }
    }

    private static string Row(params string?[] values) => JsonSerializer.Serialize(values);
    private static string[] Ordered(IEnumerable<string> values) => values.Order(StringComparer.Ordinal).ToArray();
    private static string LegacyKind(Evidence.EdgeKind kind) => kind switch
    {
        Evidence.EdgeKind.Contains => "CONTAINS",
        Evidence.EdgeKind.Tests => "TESTS",
        Evidence.EdgeKind.DependsOn => "DEPENDS_ON",
        Evidence.EdgeKind.Calls => "CALLS",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, "context-graph.db"));
        _temp.Delete(recursive: true);
    }
}
