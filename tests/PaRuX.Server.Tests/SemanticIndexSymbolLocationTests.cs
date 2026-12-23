using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SemanticIndexSymbolLocationTests
{
    [Fact]
    public void Same_relative_symbol_in_different_repositories_keeps_each_alias_and_line()
    {
        WithRepositories((index, _, _, _) =>
        {
            var first = index.Search(new SemanticIndexSearchRequest { Query = "marker", Aliases = new() { "left" }, MaxSymbols = 1 });
            Assert.Equal(new SemanticIndexSymbolLocation(0, "left", "Fixture.cs", 3), Assert.Single(first.SymbolLocations));

            var merged = index.Search(new SemanticIndexSearchRequest { Query = "marker", Aliases = new() { "right", "left" }, MaxSymbols = 2 });
            Assert.Equal(2, merged.RelevantSymbols.Count);
            Assert.Equal(2, merged.SymbolLocations.Count);
            foreach (SemanticIndexSymbolLocation location in merged.SymbolLocations)
            {
                Assert.StartsWith(location.RepositoryAlias + ":Fixture.cs: ", merged.RelevantSymbols[location.Rank]);
                Assert.Equal(location.RepositoryAlias == "left" ? 3 : 5, location.LineNumber);
            }
            Assert.Equal(new[] { "left", "right" }, merged.SymbolLocations.Select(location => location.RepositoryAlias).Order());
        });
    }

    [Fact]
    public void A_missing_hint_never_backfills_from_another_rank_after_the_cutoff()
    {
        WithRepositories((index, graph, left, _) =>
        {
            graph.CreateEntity(new CreateContextEntityRequest
            {
                EntityType = "symbol", Name = "AliasMarker", Source = RepoIndexService.RepoScope(left) + "Legacy.cs"
            });
            var merged = index.Search(new SemanticIndexSearchRequest { Query = "marker", Aliases = new() { "left", "right" }, MaxSymbols = 2 });
            Assert.Contains("left:AliasMarker", merged.RelevantSymbols);
            var hint = Assert.Single(merged.SymbolLocations);
            Assert.Equal("right", hint.RepositoryAlias);
            Assert.StartsWith("right:Fixture.cs: ", merged.RelevantSymbols[hint.Rank]);
            Assert.Equal(5, hint.LineNumber);
        });
    }

    [Fact]
    public void Incremental_sync_of_one_alias_does_not_move_another_repositories_hint()
    {
        WithRepositories((index, _, left, _) =>
        {
            string path = Path.Combine(left, "Fixture.cs");
            File.WriteAllText(path, "\n" + File.ReadAllText(path));
            var changed = Assert.Single(index.Sync(new SemanticIndexSyncRequest
            {
                Aliases = new() { "left" }, VerifyAllHashes = true
            }).Repositories);
            Assert.Equal(1, changed.ChangedFiles);
            var merged = index.Search(new SemanticIndexSearchRequest { Query = "marker", Aliases = new() { "left", "right" }, MaxSymbols = 2 });
            Assert.Equal(4, Assert.Single(merged.SymbolLocations, location => location.RepositoryAlias == "left").LineNumber);
            Assert.Equal(5, Assert.Single(merged.SymbolLocations, location => location.RepositoryAlias == "right").LineNumber);
        });
    }

    private static void WithRepositories(Action<SemanticIndexV2Service, ContextGraphStore, string, string> check)
    {
        var temp = Directory.CreateTempSubdirectory("parux-alias-symbol-location-");
        try
        {
            var taskRoot = temp.CreateSubdirectory(".parux-agents");
            string left = taskRoot.CreateSubdirectory("left").FullName;
            string right = taskRoot.CreateSubdirectory("right").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(left, out _));
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(right, out _));
            const string text = "public class Fixture\n{\n    public void Marker() {}\n}";
            File.WriteAllText(Path.Combine(left, "Fixture.cs"), text);
            File.WriteAllText(Path.Combine(right, "Fixture.cs"), "\n\n" + text);
            string state = temp.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var projector = new RepoIndexService(graph);
            var index = new SemanticIndexV2Service(state, projector);
            index.Register(new RegisterSemanticRepositoryRequest { Alias = "left", RepositoryRoot = left });
            index.Register(new RegisterSemanticRepositoryRequest { Alias = "right", RepositoryRoot = right });
            Assert.Equal(2, index.Sync(new SemanticIndexSyncRequest { Aliases = new() { "left", "right" } }).Repositories.Count);
            check(index, graph, left, right);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }
}
