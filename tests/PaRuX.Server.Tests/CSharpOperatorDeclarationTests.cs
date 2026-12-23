using Microsoft.Data.Sqlite;
using PaRuX.Intelligence;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpOperatorDeclarationTests
{
    [Fact]
    public void Finds_checked_and_unchecked_operator_tokens_on_exact_lines_without_bodies()
    {
        string[] source =
        [
            "public readonly struct Measure",
            "{",
            "    public static Measure operator +(Measure lhs, Measure rhs) => throw new System.Exception(\"expression_marker\");",
            "    [MarkerAttribute]",
            "    public static Measure operator checked",
            "        +(Measure lhs, Measure rhs) { throw new System.Exception(\"body_marker\"); }",
            "    public static bool operator true(Measure value) => true;",
            "}"
        ];
        var rows = CSharpDeclarationIndex.TryRead(source)!;
        Assert.Equal(new[] { "Measure", "operator +", "operator checked +", "operator true" }, rows.Select(row => row.Name));
        Assert.Equal(new[] { 1, 3, 6, 7 }, rows.Select(row => row.LineNumber));
        Assert.Contains("Measure lhs", rows[1].Signature);
        Assert.DoesNotContain("expression_marker", rows[1].Signature);
        Assert.DoesNotContain("body_marker", rows[2].Signature);
        Assert.DoesNotContain("MarkerAttribute", rows[2].Signature);
    }

    [Fact]
    public void Retains_conventional_declarations_at_the_existing_cap()
    {
        var source = new[] { "public struct Measure {", "public static Measure operator +(Measure a, Measure b) => a;" }
            .Concat(Enumerable.Range(0, 1024).Select(n => $"public int Value{n};")).Append("}").ToArray();
        var rows = CSharpDeclarationIndex.TryRead(source)!;
        Assert.Equal(1024, rows.Count);
        Assert.Equal("Value1022", rows[^1].Name);
        Assert.DoesNotContain(rows, row => row.Name == "operator +");
    }

    [Fact]
    public void Does_not_guess_an_operator_in_invalid_source_or_admit_a_cancelled_scan()
    {
        Assert.Null(CSharpDeclarationIndex.TryRead(["struct Measure { public static Measure operator (Measure a) => a; }"]));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => CSharpDeclarationIndex.TryRead(["struct Measure {}"], cancel.Token));
    }

    [Fact]
    public void Repository_search_can_find_a_projected_operator_at_its_source_line()
    {
        var temp = Directory.CreateTempSubdirectory("parux-operator-index-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            File.WriteAllText(Path.Combine(root, "Measure.cs"), """
                public readonly struct Measure
                {
                    public static Measure operator +(Measure lhs, Measure rhs) => lhs;
                }
                """);
            var graph = new ContextGraphStore(Path.Combine(temp.FullName, "db"));
            var index = new RepoIndexService(graph);
            Assert.Equal(2, index.IndexRepository(root).SymbolsIndexed);
            string row = Assert.Single(index.SearchContext(root, "operator").RelevantSymbols);
            Assert.StartsWith("Measure.cs: ", row);
            Assert.Contains("operator +", row);
            var entity = Assert.Single(graph.ListEntities("symbol"), symbol => symbol.Name == "operator +");
            using var metadata = System.Text.Json.JsonDocument.Parse(entity.MetadataJson!);
            Assert.Equal(3, metadata.RootElement.GetProperty("line").GetInt32());
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }

    [Fact]
    public void Stale_csharp_epoch_appends_operators_without_replacing_owner_links()
    {
        var temp = Directory.CreateTempSubdirectory("parux-csharp-operator-epoch-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            File.WriteAllText(Path.Combine(root, "Measure.cs"), "struct Measure { public static Measure operator +(Measure lhs, Measure rhs) => lhs; }");
            File.WriteAllText(Path.Combine(root, "helper.js"), "export function fixtureHelper() { return 7; }");
            string db = temp.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(db);
            var index = new RepoIndexService(graph) { GitHistoryEvidenceProviderForTest = _ => new Dictionary<string, (int, long)>() };
            var service = new SemanticIndexV2Service(db, index);
            service.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = new() { "repo" } };
            service.Sync(request);
            service.Sync(request);
            var oldSymbol = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Measure");
            var oldFile = Assert.Single(graph.ListEntities("file"), item => item.Name == "Measure.cs");
            var note = graph.CreateEntity(new CreateContextEntityRequest { EntityType = "note", Name = "Fixture note", Source = "owner" });
            var owned = graph.CreateRelation(new CreateContextRelationRequest { FromEntityId = note.Id, ToEntityId = oldSymbol.Id, RelationType = "USES", Source = "owner" });
            // Recreate exactly the epoch-1 delta without changing source or manifest fingerprints.
            Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), item => item.Name == "operator +").Id));
            var cs = new SqliteConnectionStringBuilder { DataSource = Path.Combine(db, "semantic-index-v2.db"), Pooling = false };
            using var connection = new SqliteConnection(cs.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT epoch FROM semantic_csharp_projection WHERE alias='repo'";
            long currentEpoch = Assert.IsType<long>(command.ExecuteScalar());
            Assert.True(currentEpoch > 1);
            command.CommandText = "UPDATE semantic_csharp_projection SET epoch=1 WHERE alias='repo'";
            Assert.Equal(1, command.ExecuteNonQuery());
            var projected = new List<string>();
            index.AfterFileProjectedForTest = projected.Add;
            var reopened = new SemanticIndexV2Service(db, index);
            var refresh = Assert.Single(reopened.Sync(request).Repositories);
            Assert.False(refresh.FullRebuild);
            Assert.Equal(0, refresh.ChangedFiles);
            Assert.Equal(new[] { "Measure.cs" }, projected);
            Assert.Single(graph.ListEntities("symbol"), item => item.Name == "operator +");
            Assert.Equal(oldSymbol.Id, Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Measure").Id);
            Assert.Equal(oldFile.Id, Assert.Single(graph.ListEntities("file"), item => item.Name == "Measure.cs").Id);
            Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, relation => relation.Id == owned.Id);
            command.CommandText = "SELECT epoch FROM semantic_csharp_projection WHERE alias='repo'";
            Assert.Equal(currentEpoch, command.ExecuteScalar());
            projected.Clear();
            reopened.Sync(request);
            Assert.Empty(projected);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }
}
