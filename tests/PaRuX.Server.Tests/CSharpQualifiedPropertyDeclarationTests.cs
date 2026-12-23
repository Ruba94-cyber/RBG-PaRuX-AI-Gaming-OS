using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpQualifiedPropertyDeclarationTests
{
    [Fact]
    public void Same_property_on_distinct_types_has_a_qualified_exact_location()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Example;",
            "class Worker<T> { class @event {",
            "    int",
            "        @read { get { return HiddenBody(); } }",
            "}}",
            "#line 800",
            "class Other { int read { get; set; } }"
        ])!;
        Assert.Equal(new[]
        {
            ("property Example.Worker<>.event.read", "property Example.Worker<>.@event.@read", 4),
            ("property Example.Other.read", "property Example.Other.read", 7),
        }, Qualified(rows));
        Assert.Equal(2, rows.Count(row => row.Name == "read"));
    }

    [Fact]
    public void Repeated_owner_locations_are_not_aliased_but_explicit_ones_do_not_steal_an_alias()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "partial class Worker {",
            "    int Read { get; set; }",
            "    int IReader.Single => 1;",
            "    int Single => 1;",
            "    int Unique => 1;",
            "}",
            "partial class Worker { int @Read => 2; }",
            "class Other { int Read => 1; int Single => 2; }"
        ])!;
        Assert.Equal(new[]
        {
            ("property Worker.Single", "property Worker.Single", 4),
            ("property Other.Read", "property Other.Read", 8),
            ("property Other.Single", "property Other.Single", 8)
        }, Qualified(rows));
        Assert.Contains(rows, row => row.Name == "Unique");
    }

    [Fact]
    public void Qualified_properties_never_displace_legacy_rows_at_the_limit()
    {
        var lines = new[] { "class Other { int Read => 1; }", "class Worker {", "int Read => 2;" }
            .Concat(Enumerable.Range(0, 1020).Select(i => $"int Field{i};")).Append("}").ToArray();
        var rows = CSharpDeclarationIndex.TryRead(lines)!;
        Assert.Equal(1024, rows.Count);
        Assert.Empty(Qualified(rows));
    }

    private static IEnumerable<(string Name, string Signature, int LineNumber)> Qualified(
        IEnumerable<(string Name, string Signature, int LineNumber)> rows) =>
        rows.Where(row => row.Name.StartsWith("property ", StringComparison.Ordinal));

    [Fact]
    public void Reopened_repository_adds_qualified_property_without_replacing_owner_links()
    {
        var temp = Directory.CreateTempSubdirectory("parux-csharp-property-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string file = "Fixture.cs";
            const string memberName = "property Worker.PaintOptions";
            File.WriteAllText(Path.Combine(root, file), """
                class Worker {
                    int
                        PaintOptions { get; set; }
                }
                class Other { int PaintOptions => 1; }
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
            command.CommandText = "UPDATE semantic_csharp_projection SET epoch=15 WHERE alias='repo'";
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
            var search = reopened.Search(new SemanticIndexSearchRequest { Query = "Worker.PaintOptions", Aliases = new() { "repo" } });
            var location = Assert.Single(search.SymbolLocations, row => row.LineNumber == 3
                && search.RelevantSymbols[row.Rank].Contains(memberName, StringComparison.Ordinal));
            Assert.Equal(file, location.RelativePath);
            Assert.Contains(memberName, search.RelevantSymbols[location.Rank]);
            projected.Clear();
            reopened.Sync(request);
            Assert.Empty(projected);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }
}
