using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpLocalFunctionDeclarationTests
{
    [Fact]
    public void Local_declarations_keep_qualified_exact_lines_without_returning_code()
    {
        string[] source =
        [
            "namespace Demo.Tools;",
            "class Outer { class Worker {",
            "    public int Read()",
            "    {",
            "        [Marker] static int",
            "        @event(int id = DefaultMarker) {",
            "            int Nested() => NestedBody;",
            "            return LocalBody;",
            "        }",
            "        Func<int> lambda = () => { int LambdaLocal() => LambdaBody; return 0; };",
            "        if (false) { int Other() => BlockBody; }",
            "        return 0;",
            "    }",
            "    int Expression() => 0;",
            "} }"
        ];
        var rows = CSharpDeclarationIndex.TryRead(source)!;
        Assert.Equal(new[] { "Outer", "Worker", "Read", "Expression", "Demo.Tools.Outer.Worker.Read.event",
            "Demo.Tools.Outer.Worker.Read.Other", "namespace Demo.Tools", "Demo.Tools.Outer.Worker.Read.event.Nested" },
            rows.Select(row => row.Name));
        Assert.Equal(6, rows[4].LineNumber);
        Assert.Equal(11, rows[5].LineNumber);
        Assert.Equal("Demo.Tools.Outer.Worker.Read.@event", rows[4].Signature);
        Assert.Equal(("Demo.Tools.Outer.Worker.Read.event.Nested", "Demo.Tools.Outer.Worker.Read.@event.Nested", 7), rows[^1]);
        Assert.DoesNotContain(rows.Skip(4), row => row.Signature.Contains("Body")
            || row.Signature.Contains("Marker") || row.Name.Contains("LambdaLocal"));
    }

    [Fact]
    public void Ambiguous_method_local_names_are_not_reported_as_navigable_symbols()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Demo; class Worker {",
            "    int Read() { int Helper() => 1; int Solo() => 3; return 0; }",
            "    int Read(int n) { int Helper() => 2; return 0; }",
            "}"
        ])!;
        Assert.Contains(rows, row => row.Name == "Demo.Worker.Read.Solo");
        Assert.DoesNotContain(rows, row => row.Name.EndsWith(".Helper", StringComparison.Ordinal));
    }

    [Fact]
    public void Local_rows_cannot_displace_legacy_declaration_priority()
    {
        string[] source = new[] { "enum State { First }", "class Worker {", "void Read() { void Local() {} }" }
            .Concat(Enumerable.Range(0, 1020).Select(n => $"public int Value{n};")).Append("}").ToArray();
        var rows = CSharpDeclarationIndex.TryRead(source)!;
        Assert.Equal(1024, rows.Count);
        Assert.Equal("State.First", rows[^1].Name);
        Assert.DoesNotContain(rows, row => row.Name.EndsWith(".Local", StringComparison.Ordinal));
    }

    [Fact]
    public void Overflow_refuses_all_local_rows_rather_than_assuming_a_bounded_prefix_is_unique()
    {
        string[] source = new[] { "class Worker { void Read() {" }
            .Concat(Enumerable.Range(0, 1025).Select(n => $"void Local{n}() {{}}")).Append("} }").ToArray();
        var rows = CSharpDeclarationIndex.TryRead(source)!;
        Assert.Equal(new[] { "Worker", "Read" }, rows.Select(row => row.Name));
        Assert.Throws<OperationCanceledException>(() => CSharpDeclarationIndex.TryRead(source, new(canceled: true)));
    }

    [Theory]
    [InlineData(false, 5)]
    [InlineData(true, 24)]
    public void Existing_index_updates_unchanged_source_and_preserves_owned_links(bool nested, int previousEpoch)
    {
        var temp = Directory.CreateTempSubdirectory("parux-csharp-local-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string file = "Fixture.cs";
            string local = nested ? "Worker.Read.Translate.Normalize" : "Worker.Read.Translate";
            File.WriteAllText(Path.Combine(root, file), nested ? """
                class Worker {
                    void Read() {
                        void Translate() {
                            void Normalize() {}
                        }
                    }
                }
                """ : """
                class Worker {
                    void Read() {
                        void Translate() {}
                    }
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
            var existingFile = Assert.Single(graph.ListEntities("file"), item => item.Name == file);
            var existingMethod = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Read");
            var user = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Fixture note", Source = "owner" });
            var link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = user.Id, ToEntityId = existingMethod.Id, RelationType = "USES", Source = "owner" });
            Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), row => row.Name == local).Id));
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE semantic_csharp_projection SET epoch=$epoch WHERE alias='repo'";
            command.Parameters.AddWithValue("$epoch", previousEpoch);
            Assert.Equal(1, command.ExecuteNonQuery());

            var projected = new List<string>();
            projector.AfterFileProjectedForTest = projected.Add;
            var result = Assert.Single(new SemanticIndexV2Service(state, projector).Sync(request).Repositories);
            Assert.False(result.FullRebuild);
            Assert.Equal(0, result.ChangedFiles);
            Assert.Equal(new[] { file }, projected);
            Assert.Equal(existingFile.Id, Assert.Single(graph.ListEntities("file"), row => row.Name == file).Id);
            Assert.Equal(existingMethod.Id, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Read").Id);
            Assert.Contains(graph.GetNeighborhood(user.Id)!.OutgoingRelations, relation => relation.Id == link.Id);
            var search = index.Search(new SemanticIndexSearchRequest
                { Query = nested ? "normalize" : "translate", Aliases = new() { "repo" } });
            Assert.Contains(local, Assert.Single(search.RelevantSymbols));
            Assert.Equal(new SemanticIndexSymbolLocation(0, "repo", file, nested ? 4 : 3), Assert.Single(search.SymbolLocations));
            projected.Clear();
            index.Sync(request);
            Assert.Empty(projected);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }
}
