using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpTopLevelLocalProjectionTests
{
    private const string Fixture = """
        @Bootstrap();
        #line 800
        static void
            @Bootstrap()
        {
            void Inner() {}
            System.Action f = () => { void InLambda() {} InLambda(); };
            Inner();
        }
        { void InBlock() {} InBlock(); }
        class Ordinary { public void Bootstrap() {} }
        """;
    private const string Query = "top-level local Bootstrap";

    [Fact]
    public void Direct_top_level_local_uses_the_physical_token_without_promoting_nested_or_member_functions()
    {
        var rows = CSharpDeclarationIndex.TryRead(Fixture.Split('\n'), default)!;
        var local = Assert.Single(rows, row => row.Name.StartsWith("top-level local ", StringComparison.Ordinal));
        Assert.Equal((Query, "top-level local @Bootstrap", 4), local);
        Assert.Contains(rows, row => row.Name == "Bootstrap" && row.LineNumber == 11);
        Assert.DoesNotContain(rows, row => row.Name is "Program" or "InBlock" or "InLambda" or "Inner");
    }

    [Fact]
    public void Case_aliases_duplicate_declarations_and_false_source_evidence_do_not_get_exact_locations()
    {
        const string text = """"
            System.Console.WriteLine("""
            void Fake() {}
            """);
            void Alias() {}
            void alias() {}
            void Duplicate() {}
            void @Duplicate() {}
            static int Exact(int n) => n;
            """";
        var rows = CSharpDeclarationIndex.TryRead(text.Split('\n'), default)!;
        var only = Assert.Single(rows, row => row.Name.StartsWith("top-level local ", StringComparison.Ordinal));
        Assert.Equal(("top-level local Exact", "top-level local Exact", 8), only);
    }

    [Fact]
    public void Csharp_epoch_reobserves_only_the_same_source_and_preserves_owned_and_manual_identity()
    {
        var scratch = Directory.CreateTempSubdirectory("parux-top-level-local-fixture-");
        try
        {
            string root = scratch.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string relative = "Program.cs";
            File.WriteAllText(Path.Combine(root, relative), Fixture);
            File.WriteAllText(Path.Combine(root, "other.go"), "package fixture\nfunc Unrelated() {}");
            string state = scratch.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var projector = new RepoIndexService(graph);
            var service = new SemanticIndexV2Service(state, projector);
            service.Register(new RegisterSemanticRepositoryRequest { Alias = "fixture", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = ["fixture"] };
            service.Sync(request);
            service.Sync(request);
            string existing = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Bootstrap").Id;
            string file = Assert.Single(graph.ListEntities("file"), item => item.Name == relative).Id;
            var note = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Reviewed fixture", Source = "owner" });
            var link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = note.Id, ToEntityId = existing, RelationType = "USES", Source = "owner" });
            foreach (var removed in graph.ListEntities("symbol").Where(item => item.Name == Query))
                Assert.True(graph.DeleteEntity(removed.Id));
            using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
            {
                sql.Open();
                using var command = sql.CreateCommand();
                command.CommandText = "UPDATE semantic_csharp_projection SET epoch=36 WHERE alias='fixture';";
                Assert.Equal(1, command.ExecuteNonQuery());
            }

            var observed = new List<string>();
            projector.AfterFileProjectedForTest = observed.Add;
            var restarted = new SemanticIndexV2Service(state, projector);
            var repaired = Assert.Single(restarted.Sync(request).Repositories);
            Assert.False(repaired.FullRebuild);
            Assert.Equal(0, repaired.ChangedFiles);
            Assert.Equal(new[] { relative }, observed);
            Assert.Contains(graph.ListEntities("symbol"), item => item.Id == existing);
            Assert.Contains(graph.ListEntities("file"), item => item.Id == file);
            Assert.Contains(graph.GetNeighborhood(note.Id)!.OutgoingRelations, item => item.Id == link.Id);
            var result = SavedRepoSymbolReader.Read(Path.Combine(state, "context-graph.db"),
                SavedRepoSymbolSearchPolicy.RepositoryKey(root)!, Query, default, relative, filterFile: true);
            Assert.Equal(new SavedRepoSymbol(Query, relative, 4), Assert.Single(result.Symbols));

            observed.Clear();
            restarted.Sync(request);
            Assert.Empty(observed);

            // A subsequent real edit introduces a competing folded name. The
            // previously saved exact line must disappear rather than stay stale.
            File.WriteAllText(Path.Combine(root, relative), "void bootstrap() {}\n" + Fixture);
            var changed = Assert.Single(restarted.Sync(new SemanticIndexSyncRequest
                { Aliases = ["fixture"], VerifyAllHashes = true }).Repositories);
            Assert.Equal(1, changed.ChangedFiles);
            var ambiguous = SavedRepoSymbolReader.Read(Path.Combine(state, "context-graph.db"),
                SavedRepoSymbolSearchPolicy.RepositoryKey(root)!, Query, default, relative, filterFile: true);
            Assert.DoesNotContain(ambiguous.Symbols, item => item.Name == Query);
        }
        finally
        {
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(scratch.FullName, "state", "context-graph.db"));
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(scratch.FullName, "state", "semantic-index-v2.db"));
            scratch.Delete(recursive: true);
        }
    }
}
