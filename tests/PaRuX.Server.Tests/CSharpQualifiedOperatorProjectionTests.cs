using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpQualifiedOperatorProjectionTests
{
    internal const string Fixture = """
        namespace Measurements;
        public readonly struct Distance
        {
        #line 500
            public static Distance operator +(Distance value) => value;
            public static Distance operator +(Distance left, Distance right) => left;
            public static Distance operator checked +(Distance left, Distance right) => left;
        }
        public readonly struct Duration
        {
            public static Duration operator +(Duration left, Duration right) => left;
            public static Duration operator +(Duration left, int right) => left;
            public static Duration operator checked +(Duration left, Duration right) => left;
            public static Duration operator -(Duration value) => value;
        }
        """;

    [Fact]
    public void Operator_locations_distinguish_owners_arity_and_checked_tokens_but_not_operand_types()
    {
        var rows = CSharpDeclarationIndex.TryRead(Fixture.Split('\n'), default)!;
        Assert.Equal(4, rows.Count(row => row.Name == "operator +"));
        Assert.Equal(5, Assert.Single(rows, row => row.Name == "operator Measurements.Distance.+/1").LineNumber);
        Assert.Equal(6, Assert.Single(rows, row => row.Name == "operator Measurements.Distance.+/2").LineNumber);
        Assert.Equal(7, Assert.Single(rows, row => row.Name == "operator checked Measurements.Distance.+/2").LineNumber);
        Assert.Equal(13, Assert.Single(rows, row => row.Name == "operator checked Measurements.Duration.+/2").LineNumber);
        Assert.DoesNotContain(rows, row => row.Name == "operator Measurements.Duration.-/1");
        Assert.DoesNotContain(rows, row => row.Name == "operator Measurements.Duration.+/2");
        Assert.All(rows.SkipWhile(row => row.Name != "operator Measurements.Distance.+/1"),
            row => Assert.StartsWith("operator ", row.Name));
    }

    [Fact]
    public void Prior_projection_adds_operator_navigation_without_replacing_existing_ids_or_owner_links()
    {
        var temp = Directory.CreateTempSubdirectory("parux-qualified-operator-epoch-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string fileName = "Measurements.cs";
            const string qualifiedName = "operator Measurements.Distance.+/1";
            File.WriteAllText(Path.Combine(root, fileName), Fixture);
            File.WriteAllText(Path.Combine(root, "independent.js"), "export function independent() { return 7; }");
            string state = temp.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var projector = new RepoIndexService(graph);
            var service = new SemanticIndexV2Service(state, projector);
            service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = new() { "fixture" } };
            service.Sync(request);
            service.Sync(request);
            string key = SavedRepoSymbolSearchPolicy.RepositoryKey(root)!;
            var file = Assert.Single(graph.ListEntities("file"), row => row.Name == fileName);
            var originalType = Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Distance");
            var originalOperator = graph.ListEntities("symbol").First(row => row.Name == "operator +");
            var ownerNote = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Fixture", Source = "owner" });
            var ownerLink = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = ownerNote.Id, ToEntityId = originalOperator.Id, RelationType = "USES", Source = "owner" });

            // Recreate exactly the v28 delta: remove only the newly appended rows
            // and keep the original file bytes, manifest, and prior symbol IDs.
            var qualified = graph.ListEntities("symbol")
                .Where(row => row.Name.StartsWith("operator Measurements.", StringComparison.Ordinal)
                    || row.Name.StartsWith("operator checked Measurements.", StringComparison.Ordinal))
                .ToArray();
            Assert.Equal(4, qualified.Length);
            foreach (var row in qualified) Assert.True(graph.DeleteEntity(row.Id));

            var settings = new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false };
            using var connection = new SqliteConnection(settings.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE semantic_csharp_projection SET epoch=28 WHERE alias='fixture'";
            Assert.Equal(1, command.ExecuteNonQuery());
            Assert.Empty(graph.BrowseSavedSymbols(key, qualifiedName, default).Symbols);

            var projected = new List<string>();
            projector.AfterFileProjectedForTest = projected.Add;
            var restarted = new SemanticIndexV2Service(state, projector);
            var refreshed = Assert.Single(restarted.Sync(request).Repositories);
            Assert.False(refreshed.FullRebuild);
            Assert.Equal(0, refreshed.ChangedFiles);
            Assert.Equal(new[] { fileName }, projected);
            Assert.Contains(graph.ListEntities("file"), row => row.Id == file.Id && row.Name == fileName);
            Assert.Contains(graph.ListEntities("symbol"), row => row.Id == originalType.Id && row.Name == "Distance");
            Assert.Contains(graph.ListEntities("symbol"), row => row.Id == originalOperator.Id && row.Name == "operator +");
            Assert.Contains(graph.GetNeighborhood(ownerNote.Id)!.OutgoingRelations, row => row.Id == ownerLink.Id);
            var result = graph.BrowseSavedSymbols(key, qualifiedName, default);
            var exact = Assert.Single(result.Symbols);
            Assert.Equal(qualifiedName, exact.Name);
            Assert.Equal("Measurements.cs:5", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(result, result, exact));

            projected.Clear();
            restarted.Sync(request);
            Assert.Empty(projected);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }
}
