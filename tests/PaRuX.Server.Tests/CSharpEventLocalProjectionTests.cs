using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpEventLocalProjectionTests
{
    private const string Fixture = """
        namespace Fixture;
        class Signal
        {
        #line 900
            public event System.Action Changed
            {
                add {
                    void @hook() { void Nested() { } Nested(); }
                    System.Action ignored = () => { void InLambda() { } InLambda(); };
                    @hook();
                }
                remove { void hook() { } hook(); }
            }
        }
        """;

    [Fact]
    public void Event_add_and_remove_locals_use_the_exact_owner_accessor_and_physical_token_line()
    {
        var rows = CSharpDeclarationIndex.TryRead(Fixture.Split('\n'), default)!;
        const string prefix = "event local Fixture.Signal.Changed.";
        var hook = Assert.Single(rows, row => row.Name == prefix + "add.hook");
        Assert.Equal(8, hook.LineNumber);
        Assert.Equal(prefix + "add.@hook", hook.Signature);
        Assert.Equal(12, Assert.Single(rows, row => row.Name == prefix + "remove.hook").LineNumber);
        Assert.DoesNotContain(rows, row => row.Name.Contains(".Nested") || row.Name.Contains(".InLambda"));
    }

    [Fact]
    public void Ambiguous_events_accessors_and_locals_are_not_saved_as_exact_locations()
    {
        const string code = """
            namespace Fixture;
            partial class Signal
            {
                event System.Action Changed { add { void Blocked() {} } remove {} }
                event System.Action Other {
                    add {
                        { void Duplicate() {} Duplicate(); }
                        { void Duplicate() {} Duplicate(); }
                        void Observe() {} Observe();
                    }
                    remove {}
                }
            }
            partial class Signal { event System.Action @Changed; }
            class Another {
                event System.Action Changed { add { void Observe() {} Observe(); } remove {} }
                event System.Action Malformed { add { void DuplicateAccessor() {} } add { } remove {} }
            }
            interface ISignal { event System.Action Changed; }
            class Explicit : ISignal {
                event System.Action ISignal.Changed { add { void Excluded() {} } remove {} }
            }
            """;
        var rows = CSharpDeclarationIndex.TryRead(code.Split('\n'), default)!;
        var aliases = rows.Where(row => row.Name.StartsWith("event local ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(new [] {
            "event local Fixture.Signal.Other.add.Observe",
            "event local Fixture.Another.Changed.add.Observe" }, aliases.Select(row => row.Name).ToArray());
    }

    [Fact]
    public void Prior_event_projection_is_upgraded_without_rebuilding_or_replacing_legacy_rows()
    {
        var temp = Directory.CreateTempSubdirectory("parux-event-local-fixture-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string fileName = "Signals.cs";
            const string query = "event local Fixture.Signal.Changed.add.hook";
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
            var legacy = graph.ListEntities("symbol").First(row => row.Name == "Changed");
            var note = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Fixture note", Source = "owner" });
            var link = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = note.Id, ToEntityId = legacy.Id, RelationType = "USES", Source = "owner" });
            var aliases = graph.ListEntities("symbol").Where(row => row.Name.StartsWith("event local ", StringComparison.Ordinal)).ToArray();
            foreach (var alias in aliases) Assert.True(graph.DeleteEntity(alias.Id));

            // Recreate the previous C# projection while keeping the original
            // source, repository witness, legacy symbols and manual links.
            var settings = new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false };
            using var connection = new SqliteConnection(settings.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE semantic_csharp_projection SET epoch=30 WHERE alias='fixture'";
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
            Assert.Equal(2, graph.ListEntities("symbol").Count(row =>
                row.Name.StartsWith("event local ", StringComparison.Ordinal)));
            var saved = graph.BrowseSavedSymbols(key, query, default);
            var exact = Assert.Single(saved.Symbols);
            Assert.Equal("Signals.cs:8", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(saved, saved, exact));

            projected.Clear();
            restarted.Sync(request);
            Assert.Empty(projected);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }
}
