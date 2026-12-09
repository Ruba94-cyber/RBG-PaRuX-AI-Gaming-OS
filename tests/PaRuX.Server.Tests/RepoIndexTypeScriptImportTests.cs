using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RepoIndexTypeScriptImportTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-ts-import-test-");
    private readonly string _root;
    private readonly ContextGraphStore _graph;
    private readonly SemanticIndexV2Service _service;
    private readonly SemanticIndexSyncRequest _request = new() { Aliases = new() { "fixture" }, VerifyAllHashes = true };

    public RepoIndexTypeScriptImportTests()
    {
        _root = _fixture.CreateSubdirectory("project").FullName;
        string state = _fixture.CreateSubdirectory("state").FullName;
        _graph = new ContextGraphStore(state);
        _service = new SemanticIndexV2Service(state, new RepoIndexService(_graph));
        _service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = _root });
    }

    [Theory]
    [InlineData(".mts", ".mjs", ".mts")]
    [InlineData(".cts", ".cjs", ".cts")]
    [InlineData(".ts", ".js", ".ts")]
    [InlineData(".tsx", ".jsx", ".tsx")]
    public void Emitted_extension_links_to_the_single_local_source_when_it_appears(
        string importerExtension, string emittedExtension, string sourceExtension)
    {
        string importer = "index" + importerExtension;
        const string stem = "util";
        string typedFile = stem + sourceExtension;
        Write(importer, "import { value } from './" + stem + emittedExtension + "';\nexport function start() { return value(); }");
        _service.Sync(_request);
        Assert.Empty(Dependencies(importer));

        Write(typedFile, "export function value() { return 7; }");
        SemanticRepositorySyncResult added = Assert.Single(_service.Sync(_request).Repositories);
        Assert.False(added.FullRebuild);
        Assert.Equal(0, added.ChangedFiles);
        Assert.Equal(typedFile, Assert.Single(Dependencies(importer)));

        File.Delete(Path.Combine(_root, typedFile));
        _service.Sync(_request);
        Assert.Empty(Dependencies(importer));
    }

    [Fact]
    public void Exact_emitted_target_wins_and_ambiguous_source_aliases_do_not_guess()
    {
        const string importer = "index.ts";
        Write(importer, "import { value } from './util.js';");
        Write("util.ts", "export function value() { return 1; }");
        _service.Sync(_request);
        Assert.Equal("util.ts", Assert.Single(Dependencies(importer)));

        Write("util.tsx", "export function value() { return <div />; }");
        _service.Sync(_request);
        Assert.Empty(Dependencies(importer));

        Write("util.js", "export function value() { return 2; }");
        _service.Sync(_request);
        Assert.Equal("util.js", Assert.Single(Dependencies(importer)));

        File.Delete(Path.Combine(_root, "util.js"));
        File.Delete(Path.Combine(_root, "util.ts"));
        _service.Sync(_request);
        Assert.Equal("util.tsx", Assert.Single(Dependencies(importer)));
    }

    [Fact]
    public void Detached_stage_uses_the_same_unambiguous_file_dependency()
    {
        var input = new[]
        {
            new RepoIndexStageEvidence.InputFile("main.mts",
                "import { value } from './util.mjs';\nexport function run() { return value(); }"u8.ToArray()),
            new RepoIndexStageEvidence.InputFile("util.mts",
                "export function value() { return 7; }"u8.ToArray())
        };
        var evidence = RepoIndexStageEvidence.Build(_root, input, default);
        Assert.Equal(1, evidence.DependencyRelations);
        var stage = RepoIndexStageEvidence.PreparedRepoProjection.Prepare(_root, input, evidence.SnapshotSha256, default);
        var edge = Assert.Single(stage.Edges, item => item.Kind == RepoIndexStageEvidence.EdgeKind.DependsOn);
        Assert.Equal("main.mts", Assert.Single(stage.Entities, item => item.StageId == edge.FromStageId).Name);
        Assert.Equal("util.mts", Assert.Single(stage.Entities, item => item.StageId == edge.ToStageId).Name);
    }

    [Fact]
    public void Non_typescript_or_non_explicit_relative_imports_do_not_get_source_aliases()
    {
        var index = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "util.mts", "util.cts", "util.ts", "package.json"
        };
        Assert.Empty(RepoIndexService.ResolveImportSpecs(_root, "index.js", new[] { "./util.mjs" }, index));
        Assert.Empty(RepoIndexService.ResolveImportSpecs(_root, "index.ts", new[] { "util.mjs", "./util.mjs?mode=1", "../util.js" }, index));
    }

    private string[] Dependencies(string relative)
    {
        var files = _graph.ListEntities("file");
        string source = Assert.Single(files, row => row.Name == relative).Id;
        return _graph.GetNeighborhood(source)!.OutgoingRelations
            .Where(item => item.RelationType == "DEPENDS_ON")
            .Select(item => Assert.Single(files, row => row.Id == item.ToEntityId).Name)
            .ToArray();
    }

    private void Write(string relative, string source) => File.WriteAllText(Path.Combine(_root, relative), source);

    public void Dispose()
    {
        try { _fixture.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
