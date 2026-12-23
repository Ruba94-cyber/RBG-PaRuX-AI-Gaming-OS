using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using PaRuX.Intelligence;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpOperatorLocalProjectionTests
{
    internal const string Fixture = """
        namespace Fixture;
        public struct Amount {
        #line 500
            public static Amount operator +(Amount x) {
                void @Visit() { void Nested() {} Nested(); }
                System.Action a = () => { void InLambda() {} InLambda(); };
                @Visit();
                return x;
            }
            public static Amount operator +(Amount x, Amount y) {
                void Visit() {} Visit(); return x;
            }
            public static Amount operator checked +(Amount x, Amount y) {
                void Visit() {} Visit(); return x;
            }
            public static Amount operator -(Amount x) {
                { void Observe() {} Observe(); }
                { void @Observe() {} @Observe(); }
                void Unique() {} Unique(); return x;
            }
        }
        """;

    [Fact]
    public void Operator_locals_distinguish_arity_and_checked_kind_at_exact_physical_lines()
    {
        var rows = CSharpDeclarationIndex.TryRead(Fixture.Split('\n'), default)!;
        var unary = Assert.Single(rows, row => row.Name == "operator local Fixture.Amount.+/1.Visit");
        Assert.Equal(5, unary.LineNumber);
        Assert.Equal("operator local Fixture.Amount.+/1.@Visit", unary.Signature);
        Assert.Equal(11, Assert.Single(rows, row => row.Name == "operator local Fixture.Amount.+/2.Visit").LineNumber);
        Assert.Equal(14, Assert.Single(rows, row => row.Name == "operator local checked Fixture.Amount.+/2.Visit").LineNumber);
        Assert.Equal(19, Assert.Single(rows, row => row.Name == "operator local Fixture.Amount.-/1.Unique").LineNumber);
        Assert.DoesNotContain(rows, row => row.Name.EndsWith(".Observe") || row.Name.EndsWith(".Nested")
            || row.Name.EndsWith(".InLambda"));

        var firstNew = rows.FindIndex(row => row.Name.StartsWith("operator local ", StringComparison.Ordinal));
        Assert.True(firstNew > rows.FindLastIndex(row => row.Name == "operator +"));
        Assert.All(rows.Skip(firstNew), row => Assert.StartsWith("operator local ", row.Name));
    }

    [Fact]
    public void Bodyless_competing_operator_blocks_a_local_alias_but_not_other_owners()
    {
        const string text = """
            namespace Fixture;
            partial struct Amount {
                public static Amount operator +(Amount x, Amount y) { void Ambiguous() {} Ambiguous(); return x; }
            }
            partial struct @Amount {
                public static Amount operator +(Amount x, int y) => x;
            }
            struct Other {
                public static Other operator +(Other x, int y) { void Exact() {} Exact(); return x; }
            }
            """;
        var rows = CSharpDeclarationIndex.TryRead(text.Split('\n'), default)!;
        var alias = Assert.Single(rows, row => row.Name.StartsWith("operator local ", StringComparison.Ordinal));
        Assert.Equal("operator local Fixture.Other.+/2.Exact", alias.Name);
        Assert.Equal(9, alias.LineNumber);
    }

    [Fact]
    public void Prior_operator_projection_is_upgraded_without_rebuilding_or_replacing_legacy_rows()
    {
        var temp = Directory.CreateTempSubdirectory("parux-operator-local-fixture-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string fileName = "Amounts.cs";
            const string query = "operator local Fixture.Amount.+/1.Visit";
            File.WriteAllText(Path.Combine(root, fileName), Fixture);
            File.WriteAllText(Path.Combine(root, "unrelated.js"), "export function unrelated() { return 7; }");
            string state = temp.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var projector = new RepoIndexService(graph);
            var service = new SemanticIndexV2Service(state, projector);
            service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = new() { "fixture" } };
            service.Sync(request);
            service.Sync(request);

            var file = Assert.Single(graph.ListEntities("file"), row => row.Name == fileName);
            var legacy = graph.ListEntities("symbol").First(row => row.Name == "operator +");
            var note = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Fixture note", Source = "owner" });
            var link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = note.Id, ToEntityId = legacy.Id, RelationType = "USES", Source = "owner" });
            var aliases = graph.ListEntities("symbol").Where(row => row.Name.StartsWith("operator local ", StringComparison.Ordinal)).ToArray();
            foreach (var alias in aliases) Assert.True(graph.DeleteEntity(alias.Id));

            // Recreate the previous C# projection while keeping the original
            // source, repository witness, legacy symbols and manual links.
            var settings = new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false };
            using var connection = new SqliteConnection(settings.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE semantic_csharp_projection SET epoch=31 WHERE alias='fixture'";
            Assert.Equal(1, command.ExecuteNonQuery());
            string key = SavedRepoSymbolSearchPolicy.RepositoryKey(root)!;
            Assert.Empty(graph.BrowseSavedSymbols(key, query, default).Symbols);

            var projected = new List<string>();
            projector.AfterFileProjectedForTest = projected.Add;
            var restarted = new SemanticIndexV2Service(state, projector);
            var summary = Assert.Single(restarted.Sync(request).Repositories);
            Assert.False(summary.FullRebuild);
            Assert.Equal(0, summary.ChangedFiles);
            Assert.Equal(new [] { fileName }, projected);
            Assert.Contains(graph.ListEntities("file"), row => row.Id == file.Id);
            Assert.Contains(graph.ListEntities("symbol"), row => row.Id == legacy.Id);
            Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, row => row.Id == link.Id);
            Assert.Equal(4, graph.ListEntities("symbol").Count(row =>
                row.Name.StartsWith("operator local ", StringComparison.Ordinal)));
            var saved = graph.BrowseSavedSymbols(key, query, default);
            var exact = Assert.Single(saved.Symbols);
            Assert.Equal("Amounts.cs:5", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(saved, saved, exact));

            projected.Clear();
            restarted.Sync(request);
            Assert.Empty(projected);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }
}
