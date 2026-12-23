using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpConversionDeclarationTests
{
    private static readonly string[] Source =
    [
        "public readonly struct Reading",
        "{",
        "    [MarkerAttribute]",
        "    public static implicit operator",
        "        Fahrenheit(Reading reading) => throw new System.Exception(\"expression_marker\");",
        "    public static explicit operator checked",
        "        Celsius(Reading reading) { throw new System.Exception(\"body_marker\"); }",
        "    public static Reading operator +(Reading first, Reading second) => first;",
        "}",
        "public enum OtherState { Resting }"
    ];

    [Fact]
    public void Reads_implicit_and_checked_explicit_conversion_at_exact_target_token_without_bodies()
    {
        var rows = CSharpDeclarationIndex.TryRead(Source)!;
        Assert.Equal(new[]
        {
            "Reading", "OtherState", "operator +", "OtherState.Resting",
            "implicit operator Fahrenheit", "explicit operator checked Celsius"
        }, rows.Select(row => row.Name));
        Assert.Equal(new[] { 1, 10, 8, 10, 5, 7 }, rows.Select(row => row.LineNumber));
        Assert.Contains("Fahrenheit ( Reading reading )", rows[4].Signature);
        Assert.DoesNotContain("expression_marker", rows[4].Signature);
        Assert.DoesNotContain("MarkerAttribute", rows[4].Signature);
        Assert.DoesNotContain("body_marker", rows[5].Signature);
    }

    [Fact]
    public void Supplemental_conversion_never_evicts_conventional_operator_or_enum_rows()
    {
        var lines = new[] { "enum State { Resting }", "struct Reading {",
            "public static Reading operator +(Reading lhs, Reading rhs) => lhs;",
            "public static implicit operator Celsius(Reading reading) => default;" }
            .Concat(Enumerable.Range(0, 1020).Select(n => $"public int Value{n};")).Append("}").ToArray();
        var rows = CSharpDeclarationIndex.TryRead(lines)!;
        Assert.Equal(1024, rows.Count);
        Assert.Equal("operator +", rows[1022].Name);
        Assert.Equal("State.Resting", rows[1023].Name);
        Assert.DoesNotContain(rows, row => row.Name == "implicit operator Celsius");
    }

    [Fact]
    public void Stale_epoch_adds_conversion_location_without_replacing_ordinary_symbols_or_owner_links()
    {
        var temp = Directory.CreateTempSubdirectory("parux-csharp-conversion-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string file = "Reading.cs";
            File.WriteAllLines(Path.Combine(root, file), Source);
            string state = temp.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var projector = new RepoIndexService(graph);
            var service = new SemanticIndexV2Service(state, projector);
            service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = new() { "fixture" } };
            service.Sync(request);
            service.Sync(request);
            var type = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Reading");
            var note = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Fixture note", Source = "owner" });
            var link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = note.Id, ToEntityId = type.Id, RelationType = "USES", Source = "owner" });
            Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), item => item.Name == "implicit operator Fahrenheit").Id));
            Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), item => item.Name == "explicit operator checked Celsius").Id));
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT epoch FROM semantic_csharp_projection WHERE alias='fixture'";
            long currentEpoch = Assert.IsType<long>(command.ExecuteScalar());
            Assert.True(currentEpoch > 3);
            command.CommandText = "UPDATE semantic_csharp_projection SET epoch=3 WHERE alias='fixture'";
            Assert.Equal(1, command.ExecuteNonQuery());

            var projected = new List<string>();
            projector.AfterFileProjectedForTest = projected.Add;
            var refresh = Assert.Single(new SemanticIndexV2Service(state, projector).Sync(request).Repositories);
            Assert.False(refresh.FullRebuild);
            Assert.Equal(0, refresh.ChangedFiles);
            Assert.Equal(new[] { file }, projected);
            Assert.Equal(type.Id, Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Reading").Id);
            Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, relation => relation.Id == link.Id);
            var result = service.Search(new SemanticIndexSearchRequest { Query = "Fahrenheit", Aliases = new() { "fixture" } });
            Assert.Contains("implicit operator Fahrenheit", Assert.Single(result.RelevantSymbols));
            Assert.Equal(new SemanticIndexSymbolLocation(0, "fixture", file, 5), Assert.Single(result.SymbolLocations));
            command.CommandText = "SELECT epoch FROM semantic_csharp_projection WHERE alias='fixture'";
            Assert.Equal(currentEpoch, command.ExecuteScalar());
            projected.Clear();
            service.Sync(request);
            Assert.Empty(projected);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }
}
