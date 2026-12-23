using System.Text;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;
using static PaRuX.Server.ContextGraph.RepoIndexStageEvidence;

namespace PaRuX.Server.Tests;

[Collection("Fresh repository receipt")]
public sealed class RepoIndexStageManagedTypeScriptTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-ts-stage-");
    private string Repo => Path.Combine(_fixture.FullName, "repo");
    private const string Source = "export interface Packet { channel: string }\n";
    private const string Empty = "// No declaration in this source.\n";

    [Fact]
    public void Detached_stage_matches_live_V2_for_exact_mixed_sources_and_existing_Typescript_topology()
    {
        Directory.CreateDirectory(Repo);
        InputFile[] files = Mixed();
        foreach (var file in files) File.WriteAllBytes(Path.Combine(Repo, file.RelativePath), file.Content.ToArray());
        var graph = new ContextGraphStore(_fixture.CreateSubdirectory("live").FullName);
        var liveParser = new FixtureParser();
        var live = new SemanticIndexV2Service(_fixture.CreateSubdirectory("manifest").FullName, new RepoIndexService(graph))
        { TypeScriptSourceForTests = _ => liveParser };
        live.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = Repo });
        live.Sync(new SemanticIndexSyncRequest { Aliases = ["fixture"], VerifyAllHashes = true });
        var parsed = BuildWithManagedTypeScriptForTests(Repo, files, default, _ => new FixtureParser());
        var detachedParser = new FixtureParser();
        var projection = PreparedRepoProjection.PrepareWithManagedTypeScriptForTests(Repo, files,
            parsed, default, _ => detachedParser);

        Assert.Equal(SyntaxMode.ManagedTypeScriptRequired, projection.Evidence.Syntax);
        Assert.Equal(3, projection.Evidence.TypeScriptAstFiles); // Includes a valid empty result for .cts.
        Assert.Equal(1, projection.Evidence.DependencyRelations);
        Assert.Equal(new[] { ".cts", ".ts", ".tsx" }, detachedParser.Extensions.OrderBy(x => x));
        Assert.True(liveParser.Disposed && detachedParser.Disposed);

        var actual = graph.ExportSnapshot();
        var liveSymbols = actual.Entities.Where(row => row.EntityType == "symbol")
            .Select(row => (row.Source, row.Name, row.MetadataJson)).OrderBy(x => x).ToArray();
        var stagedSymbols = projection.Entities.Where(row => row.Kind == EntityKind.Symbol)
            .Select(row => ((string?)row.Source, row.Name, row.MetadataJson)).OrderBy(x => x).ToArray();
        Assert.Equal(liveSymbols, stagedSymbols);
        Assert.Contains(stagedSymbols, row => row.Name == "channel" && row.MetadataJson!.Contains("typescript-6.0.3", StringComparison.Ordinal));
        var liveFiles = actual.Entities.ToDictionary(row => row.Id, row => row.Name, StringComparer.Ordinal);
        var stagedFiles = projection.Entities.ToDictionary(row => row.StageId, row => row.Name, StringComparer.Ordinal);
        Assert.Equal(actual.Relations.Where(row => row.RelationType == "DEPENDS_ON")
                .Select(row => (liveFiles[row.FromEntityId], liveFiles[row.ToEntityId])).OrderBy(row => row),
            projection.Edges.Where(row => row.Kind == EdgeKind.DependsOn)
                .Select(row => (stagedFiles[row.FromStageId], stagedFiles[row.ToStageId])).OrderBy(row => row));
    }

    [Fact]
    public void Certified_digest_cannot_reserve_publish_or_finalize_a_lexical_stage_for_the_same_bytes()
    {
        Directory.CreateDirectory(Repo);
        InputFile[] files = [new("packet.ts", Encoding.UTF8.GetBytes(Source))];
        var lexical = PrepareLexical(files);
        Assert.Equal(SyntaxMode.LexicalOnly, lexical.Evidence.Syntax);
        Assert.Equal(0, lexical.Evidence.TypeScriptAstFiles);
        Assert.Null(lexical.Evidence.ReviewedSourceSha256);
        Assert.DoesNotContain(lexical.Entities, row => row.MetadataJson?.Contains("syntaxProvider", StringComparison.Ordinal) == true);
        var exact = PrepareManaged(files);
        Assert.NotEqual(lexical.Evidence.SnapshotSha256, exact.Evidence.SnapshotSha256);
        Assert.NotEqual(exact.Evidence.ReviewedSourceSha256, exact.Evidence.SnapshotSha256);
        Assert.Throws<InvalidDataException>(() => PreparedRepoProjection.PrepareWithManagedTypeScriptForTests(
            Repo, files, lexical.Evidence, default, _ => throw new InvalidOperationException("Digest refusal precedes worker creation.")));

        string path = _fixture.CreateSubdirectory("fresh").FullName;
        var graph = new ContextGraphStore(path);
        var semantic = new SemanticIndexV2Service(path, new RepoIndexService(graph));
        semantic.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = Repo });
        var registration = semantic.CaptureFreshRegistration("fixture", default)!;
        var manifest = exact.Sources.Select(row => new SemanticIndexV2Service.FreshManifestEntry(
            row.RelativePath, row.LengthBytes, 800, row.Sha256)).ToArray();
        var intent = semantic.ReserveFreshIntent(registration, exact, manifest, default)!;
        Assert.Null(semantic.ReserveFreshIntent(registration, lexical, manifest, default));
        using var app = BackupResilienceTests.Build(path, _fixture.CreateSubdirectory("client").FullName,
            _fixture.CreateSubdirectory("models").FullName, graph);
        Assert.Null(semantic.TryPublishReservedFreshGraph(app.Backups, intent, lexical, default));
        var receipt = semantic.TryPublishReservedFreshGraph(app.Backups, intent, exact, default);
        Assert.NotNull(receipt);
        Assert.Equal(exact.Evidence.SnapshotSha256, receipt.SnapshotSha256);
        Assert.Equal(intent.PublicationId, receipt.PublicationId);
        Assert.False(semantic.TryFinalizeReservedFreshManifest(app.Backups, intent, lexical, default));
        Assert.True(semantic.TryFinalizeReservedFreshManifest(app.Backups, intent, exact, default));
        Assert.False(semantic.TryFinalizeReservedFreshManifest(app.Backups, intent, exact, default));
        Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "channel");
    }

    [Fact]
    public void Same_source_with_a_changed_successful_AST_cannot_replace_the_reviewed_receipt()
    {
        InputFile[] files = [new("packet.ts", Encoding.UTF8.GetBytes(Source))];
        Result original = BuildWithManagedTypeScriptForTests(Repo, files, default, _ => new FixtureParser());
        Result different = BuildWithManagedTypeScriptForTests(Repo, files, default, _ => new FixtureParser { Fault = "alternate-declaration" });
        Assert.Equal(original.ReviewedSourceSha256, different.ReviewedSourceSha256);
        Assert.NotEqual(original.SnapshotSha256, different.SnapshotSha256);
        Assert.Throws<InvalidDataException>(() => PreparedRepoProjection.PrepareWithManagedTypeScriptForTests(
            Repo, files, original, default, _ => new FixtureParser { Fault = "alternate-declaration" }));
        InputFile[] changed = [new("packet.ts", Encoding.UTF8.GetBytes(Source + "// changed"))];
        Assert.Throws<InvalidDataException>(() => PreparedRepoProjection.PrepareWithManagedTypeScriptForTests(
            Repo, changed, original, default, _ => throw new InvalidOperationException("Changed bytes must not reach a worker.")));
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("malformed-response")]
    [InlineData("retired")]
    [InlineData("mutated-request-copy")]
    [InlineData("replaced-stage-symbol")]
    [InlineData("spoofed-stage-path")]
    public void Certified_stage_does_not_fall_back_to_lexical_or_certify_changed_rows(string fault)
    {
        InputFile[] files = [new("packet.ts", Encoding.UTF8.GetBytes(Source))];
        Result reviewed = BuildWithManagedTypeScriptForTests(Repo, files, default, _ => new FixtureParser());
        var worker = new FixtureParser { Fault = fault };
        Assert.Throws<InvalidDataException>(() => PreparedRepoProjection.PrepareWithManagedTypeScriptForTests(Repo,
            files, reviewed, default, _ => fault == "unavailable" ? null : worker,
            (directory, _) =>
            {
                if (fault is not ("replaced-stage-symbol" or "spoofed-stage-path")) return;
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(directory, "context-graph.db"), Pooling = false }.ToString());
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = fault == "replaced-stage-symbol"
                    ? "UPDATE context_entities SET name='different' WHERE entity_type='symbol' AND name='channel';"
                    : "UPDATE context_entities SET metadata_json=json_set(metadata_json, '$.relativePath', 'another.ts') WHERE entity_type='symbol' AND name='channel';";
                Assert.Equal(1, cmd.ExecuteNonQuery());
            }));
        Assert.Equal(fault != "unavailable", worker.Disposed);
        Assert.Equal(Source, Encoding.UTF8.GetString(files[0].Content.Span));
    }

    [Fact]
    public void Non_Typescript_input_and_cancelled_exact_review_never_start_an_AST_worker()
    {
        InputFile[] unsupported = [new("sample.js", "export class Demo {}"u8.ToArray())];
        Assert.Throws<InvalidDataException>(() => BuildWithManagedTypeScriptForTests(Repo, unsupported, default,
            _ => throw new InvalidOperationException("No TypeScript source.")));
        InputFile[] files = [new("packet.ts", Encoding.UTF8.GetBytes(Source))];
        Result reviewed = BuildWithManagedTypeScriptForTests(Repo, files, default, _ => new FixtureParser());
        using var stop = new CancellationTokenSource();
        var parser = new FixtureParser();
        Assert.ThrowsAny<OperationCanceledException>(() => PreparedRepoProjection.PrepareWithManagedTypeScriptForTests(
            Repo, files, reviewed, stop.Token, _ => parser, (_, _) => stop.Cancel()));
        Assert.True(parser.Disposed);
        Assert.Single(parser.Extensions);
    }

    [SemanticIndexTypeScriptProjectionTests.VerifiedLocalTypeScriptToolchain]
    public void Certified_detached_graph_can_use_the_existing_verified_ordered_compiler_pipe()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        InputFile[] files =
        [
            new("packet.mts", "export interface Packet { channel: string }\nexport const { property: localBinding } = data;\n"u8.ToArray())
        ];
        ITypeScriptDeclarationSource Open(CancellationToken _) => SemanticIndexTypeScriptProjectionTests.OpenVerifiedLocalPipe();
        Result reviewed = BuildWithManagedTypeScriptForTests(Repo, files, limit.Token, Open);
        var exact = PreparedRepoProjection.PrepareWithManagedTypeScriptForTests(Repo, files, reviewed, limit.Token, Open);
        Assert.Equal(1, exact.Evidence.TypeScriptAstFiles);
        Assert.Single(exact.Entities, row => row.Name == "channel" && row.MetadataJson!.Contains("typescript-6.0.3", StringComparison.Ordinal));
        Assert.Single(exact.Entities, row => row.Name == "localBinding");
    }

    private InputFile[] Mixed() =>
    [
        new("packet.ts", Encoding.UTF8.GetBytes(Source)),
        new("example.tsx", "import type { Packet } from './packet.js';\nexport function Preview(): string { return '<view>'; }\n"u8.ToArray()),
        new("empty.cts", Encoding.UTF8.GetBytes(Empty)),
        new("Other.cs", "public class OtherLanguage {}\n"u8.ToArray())
    ];

    private PreparedRepoProjection PrepareLexical(InputFile[] files) =>
        PreparedRepoProjection.Prepare(Repo, files, Build(Repo, files, default).SnapshotSha256, default);

    private PreparedRepoProjection PrepareManaged(InputFile[] files) =>
        PreparedRepoProjection.PrepareWithManagedTypeScriptForTests(Repo, files,
            BuildWithManagedTypeScriptForTests(Repo, files, default, _ => new FixtureParser()),
            default, _ => new FixtureParser());

    private sealed class FixtureParser : ITypeScriptDeclarationSource
    {
        public bool Disposed { get; private set; }
        public string? Fault { get; init; }
        private bool _retired;
        internal List<string> Extensions { get; } = new();
        public bool IsAvailable => !Disposed && !_retired;

        public IReadOnlyList<TypeScriptSyntaxProtocol.Declaration>? TryRead(string extension, byte[] bytes, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Extensions.Add(extension);
            if (Fault == "malformed-response") return null;
            if (Fault == "retired") _retired = true;
            if (Fault == "mutated-request-copy") bytes[0] ^= 1;
            return extension switch
            {
                ".ts" =>
                [
                    new("Packet", "interface Packet", 1, 18),
                    new("channel", Fault == "alternate-declaration" ? "property channel: number" : "property channel: string", 1, 27)
                ],
                ".tsx" => [new("Preview", "function Preview() => string", 2, 17)],
                ".cts" => [],
                _ => throw new InvalidOperationException("The worker must not see unrelated source.")
            };
        }

        public void Dispose() => Disposed = true;
    }

    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _fixture.Delete(recursive: true); }
}
