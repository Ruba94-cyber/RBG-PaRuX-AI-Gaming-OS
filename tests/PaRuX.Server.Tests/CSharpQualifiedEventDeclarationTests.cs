using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpQualifiedEventDeclarationTests
{
    [Fact]
    public void Mixed_event_syntax_uses_qualified_physical_identifier_lines()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Example;",
            "class Worker<T> { class @event {",
            "    event System.Action Extra,",
            "        @change;",
            "}}",
            "#line 800",
            "class Other { event System.Action change { add { HiddenBody(); } remove {} } }",
            "class MerelyField { int change; }"
        ])!;
        Assert.Equal(new[]
        {
            ("event Example.Worker<>.event.change", "event Example.Worker<>.@event.@change", 4),
            ("event Example.Other.change", "event Example.Other.change", 7)
        }, Qualified(rows));
        Assert.Contains(rows, row => row.Name == "Extra" && row.LineNumber == 3);
    }

    [Fact]
    public void Partial_duplicates_are_ambiguous_across_syntaxes_but_explicit_events_are_separate()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "partial class Worker {",
            "    event System.Action Change;",
            "    event System.Action IReader.Single { add {} remove {} }",
            "    event System.Action Single;",
            "}",
            "partial class Worker { event System.Action @Change { add {} remove {} } }",
            "class Other { event System.Action Change, Single; }"
        ])!;
        Assert.Equal(new[]
        {
            ("event Worker.Single", "event Worker.Single", 4),
            ("event Other.Change", "event Other.Change", 7),
            ("event Other.Single", "event Other.Single", 7)
        }, Qualified(rows));
    }

    private static IEnumerable<(string Name, string Signature, int LineNumber)> Qualified(
        IEnumerable<(string Name, string Signature, int LineNumber)> rows) =>
        rows.Where(row => row.Name.StartsWith("event ", StringComparison.Ordinal));

    [Fact]
    public void Reopened_repository_adds_qualified_event_without_replacing_owner_links()
    {
        var temp = Directory.CreateTempSubdirectory("parux-csharp-event-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string file = "Fixture.cs";
            const string memberName = "event Worker.Changed";
            File.WriteAllText(Path.Combine(root, file), """
                class Worker {
                    event System.Action
                        Changed;
                }
                class Other { event System.Action Changed { add {} remove {} } }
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
            command.CommandText = "UPDATE semantic_csharp_projection SET epoch=16 WHERE alias='repo'";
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
            var search = reopened.Search(new SemanticIndexSearchRequest { Query = "Worker.Changed", Aliases = new() { "repo" } });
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
