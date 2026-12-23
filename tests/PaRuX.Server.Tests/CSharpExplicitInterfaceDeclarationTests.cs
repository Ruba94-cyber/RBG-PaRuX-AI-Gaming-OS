using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpExplicitInterfaceDeclarationTests
{
    [Fact]
    public void Same_member_name_on_two_interfaces_has_distinct_locations()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Example;",
            "class Worker<T> : ILeft, IRight {",
            "    void ILeft.Read() { }",
            "    void IRight.",
            "        Read() { }",
            "    void Read() { }",
            "}"
        ])!;
        Assert.Equal(new[]
        {
            ("explicit interface Example.Worker<>.ILeft.Read", "explicit interface Example.Worker<>.ILeft.Read", 3),
            ("explicit interface Example.Worker<>.IRight.Read", "explicit interface Example.Worker<>.IRight.Read", 5),
        }, Explicit(rows));
        Assert.Equal(3, rows.Count(row => row.Name == "Read"));
    }

    [Fact]
    public void All_supported_member_kinds_use_physical_lines_without_body_or_constraint_text()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Outer { namespace Middle {",
            "class OuterType { class @event<T> {",
            "    int Demo.IView<string>.@value => SecretValue;",
            "    event Action IFeed.Changed { add {} remove {} }",
            "#line 800",
            "    int IGrid.this[int index] => HiddenExpression;",
            "}}",
            "}}"
        ])!;
        Assert.Equal(new[]
        {
            ("explicit interface Outer.Middle.OuterType.event<>.Demo.IView<string>.value", "explicit interface Outer.Middle.OuterType.@event<>.Demo.IView<string>.@value", 3),
            ("explicit interface Outer.Middle.OuterType.event<>.IFeed.Changed", "explicit interface Outer.Middle.OuterType.@event<>.IFeed.Changed", 4),
            ("explicit interface Outer.Middle.OuterType.event<>.IGrid.this[]", "explicit interface Outer.Middle.OuterType.@event<>.IGrid.this[]", 6),
        }, Explicit(rows));
    }

    [Fact]
    public void Ambiguous_scope_omits_overloads_instead_of_picking_a_navigation_target()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "class Worker {",
            "    void IRead.Run(int input) { }",
            "    void IRead.@Run(string input) { }",
            "    void IOther.Run(int input) { }",
            "}"
        ])!;
        Assert.Equal(("explicit interface Worker.IOther.Run", "explicit interface Worker.IOther.Run", 4), Assert.Single(Explicit(rows)));
    }

    [Fact]
    public void Aliases_do_not_displace_existing_declarations()
    {
        var lines = new[] { "class Worker {", "void IRead.Read() { }" }
            .Concat(Enumerable.Range(0, 1022).Select(i => $"int Field{i};")).Append("}").ToArray();
        var rows = CSharpDeclarationIndex.TryRead(lines)!;
        Assert.Equal(1024, rows.Count);
        Assert.Empty(Explicit(rows));
    }

    private static IEnumerable<(string Name, string Signature, int LineNumber)> Explicit(
        IEnumerable<(string Name, string Signature, int LineNumber)> rows) =>
        rows.Where(row => row.Name.StartsWith("explicit interface ", StringComparison.Ordinal));

    [Fact]
    public void Reopened_repository_adds_explicit_interface_member_without_replacing_owner_links()
    {
        var temp = Directory.CreateTempSubdirectory("parux-csharp-explicit-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string file = "Fixture.cs";
            const string memberName = "explicit interface Worker.IPainter.PaintOptions";
            File.WriteAllText(Path.Combine(root, file), """
                class Worker : IPainter {
                    void IPainter.
                        PaintOptions() { }
                }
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
            command.CommandText = "UPDATE semantic_csharp_projection SET epoch=10 WHERE alias='repo'";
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
