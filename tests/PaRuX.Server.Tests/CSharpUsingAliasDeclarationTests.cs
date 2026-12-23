using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpUsingAliasDeclarationTests
{
    [Fact]
    public void Alias_rows_keep_exact_tokens_scope_and_global_distinction_without_target_expressions()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "global using",
            "    Glob = Imaginary.Media.Configuration;",
            "using @event = (int Width, int Height);",
            "using System;",
            "using static System.Math;",
            "namespace Alpha {",
            "    using",
            "        @event = Product.Internal.Option;",
            "    class Worker {}",
            "}",
            "namespace Beta {",
            "    using @event = Product.Internal.Option;",
            "}"
        ])!;
        Assert.Equal(new[] { "Worker", "namespace Alpha", "namespace Beta",
            "global using alias Glob", "using alias event", "using alias Alpha.event", "using alias Beta.event" },
            rows.Select(row => row.Name));
        Assert.Equal(new[] { 9, 6, 11, 2, 3, 8, 12 }, rows.Select(row => row.LineNumber));
        Assert.Equal("using alias Alpha.@event", rows[^2].Signature);
        Assert.DoesNotContain(rows, row => row.Signature.Contains("Configuration") ||
            row.Signature.Contains("Internal") || row.Signature.Contains("Width"));
    }

    [Fact]
    public void File_scoped_alias_is_qualified_and_using_statements_are_not_aliases()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Scope;",
            "using Source = Model.Item;",
            "class Worker { void Run() { using var item = new System.IO.MemoryStream(); } }"
        ])!;
        var alias = Assert.Single(rows, row => row.Name.Contains("using alias"));
        Assert.Equal(("using alias Scope.Source", "using alias Scope.Source", 2), alias);
    }

    [Fact]
    public void Incomplete_aliases_are_not_invented_and_oversize_aliases_are_not_truncated()
    {
        Assert.Null(CSharpDeclarationIndex.TryRead(["using Missing = ;"]));
        string name = new('X', 300);
        var rows = CSharpDeclarationIndex.TryRead([$"using {name} = Test.Name;", "class Worker {}"])!;
        Assert.Equal("Worker", Assert.Single(rows).Name);
    }

    [Fact]
    public void Supplemental_alias_rows_do_not_evict_a_legacy_declaration()
    {
        var source = new[] { "using Optional = Fixture.Member;", "class Worker {" }
            .Concat(Enumerable.Range(0, 1023).Select(n => $"public int Value{n};")).Concat(["}"]).ToArray();
        var rows = CSharpDeclarationIndex.TryRead(source)!;
        Assert.Equal(1024, rows.Count);
        Assert.Equal("Value1022", rows[^1].Name);
        Assert.DoesNotContain(rows, row => row.Name.Contains("Optional"));
    }

    [Fact]
    public void Reopened_repository_adds_using_alias_locations_without_replacing_owner_links()
    {
        var temp = Directory.CreateTempSubdirectory("parux-csharp-alias-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string file = "Fixture.cs";
            const string aliasName = "global using alias PaintOptions";
            File.WriteAllText(Path.Combine(root, file), """
                global using
                    PaintOptions = Product.Paint.Options;
                class Worker {}
                """);
            const string otherFile = "Unchanged.cpp";
            File.WriteAllText(Path.Combine(root, otherFile), "int unaffected() { return 1; }");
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
            var existingOtherFile = Assert.Single(graph.ListEntities("file"), item => item.Name == otherFile);
            var ownerNote = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Fixture note", Source = "owner" });
            var ownerLink = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = ownerNote.Id, ToEntityId = existingType.Id, RelationType = "USES", Source = "owner" });
            Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), row => row.Name == aliasName).Id));
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE semantic_csharp_projection SET epoch=8 WHERE alias='repo'";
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
            Assert.Equal(existingOtherFile.Id, Assert.Single(graph.ListEntities("file"), row => row.Name == otherFile).Id);
            Assert.Contains(graph.GetNeighborhood(ownerNote.Id)!.OutgoingRelations, relation => relation.Id == ownerLink.Id);
            var search = reopened.Search(new SemanticIndexSearchRequest { Query = "PaintOptions", Aliases = new() { "repo" } });
            var location = Assert.Single(search.SymbolLocations, row => row.LineNumber == 2);
            Assert.Equal(file, location.RelativePath);
            Assert.Contains(aliasName, search.RelevantSymbols[location.Rank]);
            projected.Clear();
            reopened.Sync(request);
            Assert.Empty(projected);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }
}
