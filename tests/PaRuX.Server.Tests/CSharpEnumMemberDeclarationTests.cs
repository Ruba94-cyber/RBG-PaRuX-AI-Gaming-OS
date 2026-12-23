using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpEnumMemberDeclarationTests
{
    private static readonly string[] Source =
    [
        "namespace Fixture;",
        "public enum LocalState",
        "{",
        "    [MarkerAttribute]",
        "    Resting = initializerMarker,",
        "    @checked,",
        "}",
        "public enum OtherState { Resting }"
    ];

    [Fact]
    public void Qualified_members_have_their_own_token_line_without_attributes_or_initializers()
    {
        var rows = CSharpDeclarationIndex.TryRead(Source)!;
        Assert.Equal(new[] { "LocalState", "OtherState", "LocalState.Resting", "LocalState.checked", "OtherState.Resting", "namespace Fixture" },
            rows.Select(row => row.Name));
        Assert.Equal(new[] { 2, 8, 5, 6, 8, 1 }, rows.Select(row => row.LineNumber));
        Assert.Equal("LocalState.Resting", rows[2].Signature);
        Assert.Equal("LocalState.@checked", rows[3].Signature);
    }

    [Fact]
    public void Supplemental_enum_members_do_not_evict_existing_declarations_or_operators()
    {
        var source = new[] { "enum State { Initial }", "public struct Counter {",
            "public static Counter operator +(Counter lhs, Counter rhs) => lhs;" }
            .Concat(Enumerable.Range(0, 1020).Select(n => $"public int Value{n};")).Append("}").ToArray();
        var rows = CSharpDeclarationIndex.TryRead(source)!;
        Assert.Equal(1024, rows.Count);
        Assert.Equal("operator +", rows[1022].Name);
        Assert.Equal("State.Initial", rows[1023].Name);
        Assert.Contains(rows, row => row.Name == "Value1019");
    }

    [Fact]
    public void Epoch_refresh_adds_an_unchanged_member_without_replacing_owner_links()
    {
        var temp = Directory.CreateTempSubdirectory("parux-csharp-enum-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string file = "Fixture.cs";
            File.WriteAllText(Path.Combine(root, file), """
                public enum LocalState
                {
                    Resting = 0,
                }
                """);
            string state = temp.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var projector = new RepoIndexService(graph);
            var index = new SemanticIndexV2Service(state, projector);
            index.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = new() { "repo" } };
            index.Sync(request);
            index.Sync(request);
            var type = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "LocalState");
            var note = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Fixture note", Source = "owner" });
            var link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = note.Id, ToEntityId = type.Id, RelationType = "USES", Source = "owner" });
            Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), row => row.Name == "LocalState.Resting").Id));
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT epoch FROM semantic_csharp_projection WHERE alias='repo'";
            long currentEpoch = Assert.IsType<long>(command.ExecuteScalar());
            Assert.True(currentEpoch > 2);
            command.CommandText = "UPDATE semantic_csharp_projection SET epoch=2 WHERE alias='repo'";
            Assert.Equal(1, command.ExecuteNonQuery());
            var projected = new List<string>();
            projector.AfterFileProjectedForTest = projected.Add;
            var refresh = Assert.Single(new SemanticIndexV2Service(state, projector).Sync(request).Repositories);
            Assert.False(refresh.FullRebuild);
            Assert.Equal(0, refresh.ChangedFiles);
            Assert.Equal(new[] { file }, projected);
            Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, relation => relation.Id == link.Id);
            Assert.Equal(type.Id, Assert.Single(graph.ListEntities("symbol"), item => item.Name == "LocalState").Id);
            var result = index.Search(new SemanticIndexSearchRequest { Query = "resting", Aliases = new() { "repo" } });
            Assert.Contains("LocalState.Resting", Assert.Single(result.RelevantSymbols));
            Assert.Equal(new SemanticIndexSymbolLocation(0, "repo", file, 3), Assert.Single(result.SymbolLocations));
            command.CommandText = "SELECT epoch FROM semantic_csharp_projection WHERE alias='repo'";
            Assert.Equal(currentEpoch, command.ExecuteScalar());
            projected.Clear();
            index.Sync(request);
            Assert.Empty(projected);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }
}
