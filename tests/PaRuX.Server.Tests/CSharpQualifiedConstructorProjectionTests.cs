using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpQualifiedConstructorProjectionTests
{
    [Fact]
    public void Reopened_repository_adds_the_constructor_location_without_replacing_owned_links()
    {
        var temp = Directory.CreateTempSubdirectory("parux-csharp-constructor-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string file = "Fixture.cs";
            const string locationName = "constructor Lighthouse.Lamp/2";
            File.WriteAllText(Path.Combine(root, file), """
                namespace Lighthouse;
                class Lamp {
                    public
                        Lamp(int height, int width) {}
                    public Lamp(int height) {}
                }
                """);
            const string unrelatedFile = "Other.cpp";
            File.WriteAllText(Path.Combine(root, unrelatedFile), "int unaffected() { return 1; }");
            string state = temp.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var projector = new RepoIndexService(graph);
            var index = new SemanticIndexV2Service(state, projector);
            index.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = new() { "repo" } };
            index.Sync(request);
            index.Sync(request);

            var existingFile = Assert.Single(graph.ListEntities("file"), row => row.Name == file);
            var existingType = Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Lamp"
                && row.MetadataJson!.Contains("class Lamp", StringComparison.Ordinal));
            var existingUnrelated = Assert.Single(graph.ListEntities("file"), row => row.Name == unrelatedFile);
            var ownerNote = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Fixture note", Source = "owner" });
            var ownerLink = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = ownerNote.Id, ToEntityId = existingType.Id, RelationType = "USES", Source = "owner" });
            // Recreate the previous epoch by removing only the supplemental
            // locations; keep exact source bytes and the first rows unchanged.
            foreach (var row in graph.ListEntities("symbol").Where(row => row.Name.StartsWith("constructor ", StringComparison.Ordinal)))
                Assert.True(graph.DeleteEntity(row.Id));
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE semantic_csharp_projection SET epoch=23 WHERE alias='repo'";
                Assert.Equal(1, command.ExecuteNonQuery());
            }

            var projected = new List<string>();
            projector.AfterFileProjectedForTest = projected.Add;
            var reopened = new SemanticIndexV2Service(state, projector);
            var result = Assert.Single(reopened.Sync(request).Repositories);
            Assert.False(result.FullRebuild);
            Assert.Equal(0, result.ChangedFiles);
            var saved = graph.BrowseSavedSymbols(SavedRepoSymbolSearchPolicy.RepositoryKey(root)!, "Lighthouse.Lamp/2", default);
            var rowFound = Assert.Single(saved.Symbols);
            Assert.Equal(locationName, rowFound.Name);
            Assert.Equal(file + ":4", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(saved, saved, rowFound));
            Assert.Equal(new[] { file }, projected);
            Assert.Equal(existingFile.Id, Assert.Single(graph.ListEntities("file"), row => row.Name == file).Id);
            Assert.Equal(existingType.Id, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Lamp"
                && row.MetadataJson!.Contains("class Lamp", StringComparison.Ordinal)).Id);
            Assert.Equal(existingUnrelated.Id, Assert.Single(graph.ListEntities("file"), row => row.Name == unrelatedFile).Id);
            Assert.Contains(graph.GetNeighborhood(ownerNote.Id)!.OutgoingRelations, relation => relation.Id == ownerLink.Id);
            projected.Clear();
            reopened.Sync(request);
            Assert.Empty(projected);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }
}
