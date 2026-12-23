using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpRecordParameterDeclarationTests
{
    [Fact]
    public void Positional_records_index_qualified_parameters_at_their_exact_identifier_line()
    {
        string[] source =
        [
            "public record class Invoice(",
            "    [MarkerAttribute] string",
            "    CustomerId = defaultMarker,",
            "    int @event = 0);",
            "public readonly record struct Receipt(int CustomerId);",
            "public class Ordinary(string noRecordParameter) { }",
            "public record Explicit { public int Property { get; init; } }",
            "public delegate int Counter(int noDelegateParameter);"
        ];
        var rows = CSharpDeclarationIndex.TryRead(source)!;
        Assert.Equal(new[] { "Invoice", "Receipt", "Ordinary", "Explicit", "Property", "Counter",
                "Invoice.CustomerId", "Invoice.event", "Receipt.CustomerId", "primary parameter Ordinary.noRecordParameter" },
            rows.Select(row => row.Name));
        Assert.Equal(new[] { 3, 4, 5 }, rows.Skip(6).Take(3).Select(row => row.LineNumber));
        Assert.Equal(new[] { "Invoice.CustomerId", "Invoice.@event", "Receipt.CustomerId" },
            rows.Skip(6).Take(3).Select(row => row.Signature));
    }

    [Fact]
    public void Record_parameters_cannot_evict_legacy_declarations_or_enum_members()
    {
        var source = new[] { "record Order(int CustomerId);", "enum State { Initial }", "public class Counter {" }
            .Concat(Enumerable.Range(0, 1020).Select(n => $"public int Value{n};")).Append("}").ToArray();
        var rows = CSharpDeclarationIndex.TryRead(source)!;
        Assert.Equal(1024, rows.Count);
        Assert.Equal("State.Initial", rows[^1].Name);
        Assert.DoesNotContain(rows, row => row.Name == "Order.CustomerId");
    }

    [Fact]
    public void Prior_csharp_epoch_reconciles_exact_record_parameter_location_without_recreating_owner_edges()
    {
        var temp = Directory.CreateTempSubdirectory("parux-csharp-record-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string file = "Fixture.cs";
            File.WriteAllText(Path.Combine(root, file), """
                public record Parcel(
                    int
                    TrackingTicket);
                """);
            string state = temp.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var projector = new RepoIndexService(graph);
            var index = new SemanticIndexV2Service(state, projector);
            index.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = new() { "repo" } };
            index.Sync(request);
            index.Sync(request);
            var record = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Parcel");
            var note = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Fixture note", Source = "owner" });
            var link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = note.Id, ToEntityId = record.Id, RelationType = "USES", Source = "owner" });
            Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Parcel.TrackingTicket").Id));
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT epoch FROM semantic_csharp_projection WHERE alias='repo'";
            long currentEpoch = Assert.IsType<long>(command.ExecuteScalar());
            Assert.True(currentEpoch > 4);
            command.CommandText = "UPDATE semantic_csharp_projection SET epoch=4 WHERE alias='repo'";
            Assert.Equal(1, command.ExecuteNonQuery());
            var projected = new List<string>();
            projector.AfterFileProjectedForTest = projected.Add;
            var refresh = Assert.Single(new SemanticIndexV2Service(state, projector).Sync(request).Repositories);
            Assert.False(refresh.FullRebuild);
            Assert.Equal(0, refresh.ChangedFiles);
            Assert.Equal(new[] { file }, projected);
            Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, relation => relation.Id == link.Id);
            Assert.Equal(record.Id, Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Parcel").Id);
            var result = index.Search(new SemanticIndexSearchRequest { Query = "trackingticket", Aliases = new() { "repo" } });
            Assert.Contains("Parcel.TrackingTicket", Assert.Single(result.RelevantSymbols));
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
