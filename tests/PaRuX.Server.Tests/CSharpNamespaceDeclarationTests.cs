using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpNamespaceDeclarationTests
{
    [Fact]
    public void Block_and_file_scoped_namespace_rows_preserve_exact_name_line_and_parent_scope()
    {
        var block = CSharpDeclarationIndex.TryRead([
            "namespace",
            "    Top . @event {",
            "    namespace",
            "        Nested.Tools { class Worker {} }",
            "}"
        ])!;
        Assert.Equal(new[] { "Worker", "namespace Top.event", "namespace Top.event.Nested.Tools" },
            block.Select(row => row.Name));
        Assert.Equal(new[] { 4, 2, 4 }, block.Select(row => row.LineNumber));
        Assert.Equal("namespace Top.@event.Nested.Tools", block[^1].Signature);

        var file = CSharpDeclarationIndex.TryRead([
            "namespace",
            "    FileScoped;",
            "class Worker {}"
        ])!;
        Assert.Equal(("namespace FileScoped", "namespace FileScoped", 2), file[1]);
    }

    [Fact]
    public void Oversize_qualified_names_do_not_emit_a_truncated_symbol()
    {
        string outer = new('Q', 220);
        string nested = new('R', 100);
        var rows = CSharpDeclarationIndex.TryRead([
            $"namespace {outer} {{",
            $"    namespace {nested} {{ class Worker {{}} }}",
            "}"
        ])!;
        Assert.Equal(new[] { "Worker", "namespace " + outer }, rows.Select(row => row.Name));
    }

    [Fact]
    public void Incomplete_qualified_namespace_does_not_invent_navigable_symbols()
    {
        Assert.Null(CSharpDeclarationIndex.TryRead([
            "namespace Broken. { namespace Child { class Worker {} } }"
        ]));
    }

    [Fact]
    public void Supplemental_namespace_rows_do_not_evict_a_legacy_declaration()
    {
        var source = new[] { "namespace Fixture {", "class Worker {" }
            .Concat(Enumerable.Range(0, 1023).Select(n => $"public int Value{n};")).Concat(["}", "}"]).ToArray();
        var rows = CSharpDeclarationIndex.TryRead(source)!;
        Assert.Equal(1024, rows.Count);
        Assert.Equal("Value1022", rows[^1].Name);
        Assert.DoesNotContain(rows, row => row.Name == "namespace Fixture");
    }

    [Fact]
    public void Reopened_repository_adds_namespace_locations_without_replacing_owner_links()
    {
        var temp = Directory.CreateTempSubdirectory("parux-csharp-namespace-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string file = "Fixture.cs";
            const string namespaceName = "namespace Product.Paint";
            File.WriteAllText(Path.Combine(root, file), """
                namespace
                    Product.Paint;
                class Worker {}
                """);
            string state = temp.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var projector = new RepoIndexService(graph);
            var index = new SemanticIndexV2Service(state, projector);
            index.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = new() { "repo" } };
            index.Sync(request);
            index.Sync(request);

            var existingFile = Assert.Single(graph.ListEntities("file"), item => item.Name == file);
            var existingType = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Worker");
            var ownerNote = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Fixture note", Source = "owner" });
            var ownerLink = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = ownerNote.Id, ToEntityId = existingType.Id, RelationType = "USES", Source = "owner" });
            Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), row => row.Name == namespaceName).Id));
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE semantic_csharp_projection SET epoch=7 WHERE alias='repo'";
            Assert.Equal(1, command.ExecuteNonQuery());

            var projected = new List<string>();
            projector.AfterFileProjectedForTest = projected.Add;
            var reopened = new SemanticIndexV2Service(state, projector);
            var result = Assert.Single(reopened.Sync(request).Repositories);
            Assert.False(result.FullRebuild);
            Assert.Equal(0, result.ChangedFiles);
            Assert.Equal(new[] { file }, projected);
            Assert.Equal(existingFile.Id, Assert.Single(graph.ListEntities("file"), row => row.Name == file).Id);
            Assert.Equal(existingType.Id, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Worker").Id);
            Assert.Contains(graph.GetNeighborhood(ownerNote.Id)!.OutgoingRelations, relation => relation.Id == ownerLink.Id);
            var search = reopened.Search(new SemanticIndexSearchRequest { Query = "Product.Paint", Aliases = new() { "repo" } });
            var location = Assert.Single(search.SymbolLocations, row => row.LineNumber == 2);
            Assert.Equal(file, location.RelativePath);
            Assert.Contains(namespaceName, search.RelevantSymbols[location.Rank]);
            projected.Clear();
            reopened.Sync(request);
            Assert.Empty(projected);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }
}
