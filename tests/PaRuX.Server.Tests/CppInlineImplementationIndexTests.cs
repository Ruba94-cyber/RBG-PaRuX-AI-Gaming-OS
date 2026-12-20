using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CppInlineImplementationIndexTests
{
    [Theory]
    [InlineData(".ipp")]
    [InlineData(".tpp")]
    [InlineData(".INL")]
    public void Full_and_incremental_index_expose_inline_symbols_and_reconcile_unchanged_include_edges(string extension)
    {
        var fixture = Directory.CreateTempSubdirectory("parux-cpp-inline-");
        string root = fixture.CreateSubdirectory("sources").FullName;
        string state = fixture.CreateSubdirectory("state").FullName;
        string freshState = fixture.CreateSubdirectory("fresh-state").FullName;
        try
        {
            const string driver = "src/Driver.cpp", helper = "Support.hpp", unsupported = "include/Template.inc";
            string implementation = "include/Template" + extension;
            Write(root, driver, "#include \"" + implementation + "\"\n"
                + "#include \"" + unsupported + "\"\nint Drive() { return 1; }");
            Write(root, helper, "int Support();");
            Write(root, unsupported, "inline int ShouldStayOut() { return 0; }");

            var graph = new ContextGraphStore(state);
            var service = Register(root, state, graph);
            Sync(service);
            string driverId = FileId(graph, driver);
            Assert.Empty(Imports(graph, root, driverId));
            Assert.DoesNotContain(graph.ListEntities("file"), file => file.Name == unsupported);

            Write(root, implementation, "#include \"Support.hpp\"\ninline int EvaluateTemplate() { return 1; }");
            Assert.False(Sync(service).FullRebuild);
            Assert.Equal(driverId, FileId(graph, driver));
            string implementationId = FileId(graph, implementation);
            Assert.Equal(implementationId, Assert.Single(Imports(graph, root, driverId)).ToEntityId);
            Assert.Equal(FileId(graph, helper), Assert.Single(Imports(graph, root, implementationId)).ToEntityId);
            Assert.Equal(new SavedRepoSymbol("EvaluateTemplate", implementation, 2),
                Assert.Single(Symbols(state, root, implementation, "EvaluateTemplate")));

            Write(root, implementation, "// line shifted\n#include \"Support.hpp\"\n"
                + "inline int EvaluateTemplate() { return 2; }");
            Assert.False(Sync(service).FullRebuild);
            Assert.Equal(new SavedRepoSymbol("EvaluateTemplate", implementation, 3),
                Assert.Single(Symbols(state, root, implementation, "EvaluateTemplate")));
            Assert.Equal(driverId, FileId(graph, driver));

            var freshGraph = new ContextGraphStore(freshState);
            var freshService = Register(root, freshState, freshGraph);
            Assert.True(Sync(freshService).FullRebuild);
            Assert.Equal(Symbols(state, root, implementation, "EvaluateTemplate"),
                Symbols(freshState, root, implementation, "EvaluateTemplate"));
            Assert.Equal(FileId(freshGraph, implementation),
                Assert.Single(Imports(freshGraph, root, FileId(freshGraph, driver))).ToEntityId);
            Assert.Equal(FileId(freshGraph, helper),
                Assert.Single(Imports(freshGraph, root, FileId(freshGraph, implementation))).ToEntityId);

            File.Delete(Path.Combine(root, implementation));
            Assert.False(Sync(service).FullRebuild);
            Assert.Equal(driverId, FileId(graph, driver));
            Assert.Empty(Imports(graph, root, driverId));
            Assert.Empty(Symbols(state, root, implementation, "EvaluateTemplate"));
        }
        finally
        {
            foreach (string folder in new[] { state, freshState })
                foreach (string database in new[] { "context-graph.db", "semantic-index-v2.db" })
                    SqlitePoolIsolation.ClearDatabasePools(Path.Combine(folder, database));
            fixture.Delete(recursive: true);
        }
    }

    [Fact]
    public void Legacy_index_uses_the_same_extension_for_symbols_and_existing_quoted_includes()
    {
        var fixture = Directory.CreateTempSubdirectory("parux-cpp-inline-legacy-");
        string root = fixture.CreateSubdirectory("sources").FullName;
        string state = fixture.CreateSubdirectory("state").FullName;
        try
        {
            const string implementation = "include/Definitions.ipp", driver = "src/Driver.cpp";
            Write(root, implementation, "inline int ParseSample() { return 0; }");
            Write(root, driver, "#include \"" + implementation + "\"\nint Drive() { return ParseSample(); }");
            var graph = new ContextGraphStore(state);
            new RepoIndexService(graph).IndexRepository(root);

            Assert.Equal(FileId(graph, implementation), Assert.Single(Imports(graph, root, FileId(graph, driver))).ToEntityId);
            Assert.Equal(new SavedRepoSymbol("ParseSample", implementation, 1),
                Assert.Single(Symbols(state, root, implementation, "ParseSample")));
        }
        finally
        {
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(state, "context-graph.db"));
            fixture.Delete(recursive: true);
        }
    }

    private static void Write(string root, string relative, string text)
    {
        string full = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private static SemanticIndexV2Service Register(string root, string state, ContextGraphStore graph)
    {
        var service = new SemanticIndexV2Service(state, new RepoIndexService(graph));
        service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = root });
        return service;
    }

    private static SemanticRepositorySyncResult Sync(SemanticIndexV2Service service) =>
        Assert.Single(service.Sync(new SemanticIndexSyncRequest { Aliases = new() { "fixture" } }).Repositories);

    private static string FileId(ContextGraphStore graph, string path) =>
        Assert.Single(graph.ListEntities("file"), file => file.Name == path).Id;

    private static IReadOnlyList<ContextRelationDto> Imports(ContextGraphStore graph, string root, string entityId) =>
        graph.GetNeighborhood(entityId)!.OutgoingRelations
            .Where(item => item.RelationType == "DEPENDS_ON" && item.Source == RepoIndexService.RepoScope(root)).ToArray();

    private static IReadOnlyList<SavedRepoSymbol> Symbols(string state, string root, string path, string query) =>
        SavedRepoSymbolReader.Read(Path.Combine(state, "context-graph.db"), SavedRepoSymbolSearchPolicy.RepositoryKey(root)!,
            query, default, path, filterFile: true).Symbols;
}
