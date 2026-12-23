using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpTypeParameterDeclarationTests
{
    [Fact]
    public void Type_parameters_are_qualified_and_use_the_physical_identifier_line()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Example;",
            "class Worker<TOuter> {",
            "    interface @event<",
            "        [Marker] out",
            "        @value, TKey>",
            "        where TKey : UnrelatedConstraint",
            "    { }",
            "}",
            "#line 800",
            "record Ticket<TItem>(TItem Item);",
            "class Holder { void Method<TMethod>() {} }",
            "delegate void Delegate<TDelegate>();"
        ])!;
        Assert.Equal(new[]
        {
            ("type parameter Example.Worker<>.TOuter", "type parameter Example.Worker<>.TOuter", 2),
            ("type parameter Example.Worker<>.event<,>.value", "type parameter Example.Worker<>.@event<,>.@value", 5),
            ("type parameter Example.Worker<>.event<,>.TKey", "type parameter Example.Worker<>.@event<,>.TKey", 5),
            ("type parameter Example.Ticket<>.TItem", "type parameter Example.Ticket<>.TItem", 10),
        }, Parameters(rows));
    }

    [Fact]
    public void Repeated_partial_locations_do_not_gain_an_arbitrary_alias()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Example;",
            "partial class Worker<T> { }",
            "partial class Worker<@T> { }",
            "class Worker<T, U> { }",
            "struct Box<T> { }"
        ])!;
        Assert.Equal(new[]
        {
            ("type parameter Example.Worker<,>.T", "type parameter Example.Worker<,>.T", 4),
            ("type parameter Example.Worker<,>.U", "type parameter Example.Worker<,>.U", 4),
            ("type parameter Example.Box<>.T", "type parameter Example.Box<>.T", 5)
        }, Parameters(rows));
        Assert.Equal(3, rows.Count(row => row.Name == "Worker"));
    }

    [Fact]
    public void Type_parameter_rows_do_not_spend_prior_declaration_capacity()
    {
        var lines = new[] { "namespace Example;", "class Worker<T> {" }
            .Concat(Enumerable.Range(0, 1022).Select(i => $"int Field{i};")).Append("}").ToArray();
        var rows = CSharpDeclarationIndex.TryRead(lines)!;
        Assert.Equal(1024, rows.Count);
        Assert.Contains(rows, row => row.Name == "namespace Example");
        Assert.Empty(Parameters(rows));
    }

    private static IEnumerable<(string Name, string Signature, int LineNumber)> Parameters(
        IEnumerable<(string Name, string Signature, int LineNumber)> rows) =>
        rows.Where(row => row.Name.StartsWith("type parameter ", StringComparison.Ordinal));

    [Fact]
    public void Reopened_repository_adds_type_parameter_without_replacing_owner_links()
    {
        var temp = Directory.CreateTempSubdirectory("parux-csharp-type-parameter-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string file = "Fixture.cs";
            const string memberName = "type parameter Worker<>.PaintOptions";
            File.WriteAllText(Path.Combine(root, file), """
                class Worker<
                    PaintOptions>
                { }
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
            var currentMember = graph.ListEntities("symbol").SingleOrDefault(row => row.Name == memberName);
            if (currentMember is not null) Assert.True(graph.DeleteEntity(currentMember.Id));
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE semantic_csharp_projection SET epoch=12 WHERE alias='repo'";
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
            var location = Assert.Single(search.SymbolLocations, row => row.LineNumber == 2
                && search.RelevantSymbols[row.Rank].Contains(memberName, StringComparison.Ordinal));
            Assert.Equal(file, location.RelativePath);
            projected.Clear();
            reopened.Sync(request);
            Assert.Empty(projected);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }
}
