using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpStaticConstructorLocationTests
{
    [Fact]
    public void Distinct_owners_and_an_instance_constructor_keep_their_separate_physical_locations()
    {
        var rows = CSharpDeclarationIndex.TryRead(
        [
            "namespace Lighthouse;",
            "class Bay<T> {",
            "    public class @Lamp {",
            "        public Lamp() {}",
            "        static",
            "#line 700",
            "            @Lamp() => WarmUp();",
            "#line default",
            "    }",
            "}",
            "record struct Pair(int X, int Y) {",
            "    static",
            "        Pair() {}",
            "}"
        ])!;

        var lamp = Assert.Single(rows, row => row.Name == "static constructor Lighthouse.Bay<>.Lamp");
        Assert.Equal(7, lamp.LineNumber);
        Assert.Equal("static constructor Lighthouse.Bay<>.@Lamp", lamp.Signature);
        Assert.DoesNotContain("WarmUp", lamp.Signature);
        Assert.Equal(4, Assert.Single(rows, row => row.Name == "constructor Lighthouse.Bay<>.Lamp/0").LineNumber);
        Assert.Equal(13, Assert.Single(rows, row => row.Name == "static constructor Lighthouse.Pair").LineNumber);
        Assert.DoesNotContain(rows, row => row.Name == "constructor Lighthouse.Pair/0");
    }

    [Theory]
    [InlineData("partial class Lamp { static Lamp() {} }")]
    [InlineData("partial class Lamp { static Lamp(int invalid) {} }")]
    [InlineData("partial class Lamp { static Lamp() : this(1) {} }")]
    [InlineData("partial class Lamp { extern static Lamp(); }")]
    [InlineData("partial class lamp { static lamp() {} }")]
    public void A_competing_exact_or_normalized_identity_cannot_select_one_initializer(string competing)
    {
        var rows = CSharpDeclarationIndex.TryRead(
        [
            "namespace Lighthouse;",
            "partial class Lamp { static Lamp() {} }",
            competing,
            "class Room { static Room() {} }"
        ])!;
        Assert.DoesNotContain(rows, row => row.Name.Equals("static constructor Lighthouse.Lamp", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(4, Assert.Single(rows, row => row.Name == "static constructor Lighthouse.Room").LineNumber);
    }

    [Theory]
    [InlineData("class Odd { static Odd(int value) {} }")]
    [InlineData("class Odd { extern static Odd(); }")]
    [InlineData("class Odd { private static Odd() {} }")]
    [InlineData("class Odd { static Odd() : base() {} }")]
    public void Nonordinary_static_shapes_remain_without_exact_alias(string source)
    {
        var rows = CSharpDeclarationIndex.TryRead([source])!;
        Assert.DoesNotContain(rows, row => row.Name == "static constructor Odd");
    }

    [Fact]
    public void Static_constructor_locals_follow_the_exact_initializer_and_include_one_named_nested_scope_but_skip_anonymous_and_ambiguous_scopes()
    {
        var rows = CSharpDeclarationIndex.TryRead(
        [
            "namespace Lighthouse;",
            "class Bay<T> {",
            "    public Bay() { void Warm() {} }",
            "    static Bay() {",
            "#line 700",
            "        void @Warm() { void @Prepare() { void StillHidden() {} } }",
            "        System.Action callback = () => { void LambdaLocal() {} };",
            "        if (true) { void Repeat() { void One() {} } } else { void repeat() { void Two() {} } }",
            "#line default",
            "    }",
            "}",
            "partial class Lamp { static Lamp() { void Ambiguous() {} } }",
            "partial class lamp { static lamp() {} }"
        ])!;

        var locals = rows.Where(row => row.Name.StartsWith("static constructor local ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(new[]
        {
            ("static constructor local Lighthouse.Bay<>.Warm", "static constructor local Lighthouse.Bay<>.@Warm", 6),
            ("static constructor local Lighthouse.Bay<>.Warm.Prepare", "static constructor local Lighthouse.Bay<>.@Warm.@Prepare", 6)
        }, locals);
        Assert.Contains(rows, row => row.Name == "constructor local Lighthouse.Bay<>/0.Warm" && row.LineNumber == 3);
    }

    [Fact]
    public void Nested_static_locals_use_explicit_unique_parents_and_their_own_physical_identifier_lines()
    {
        var rows = CSharpDeclarationIndex.TryRead(
        [
            "class Bay {",
            "    static Bay() {",
            "        void Warm() {",
            "#line 700",
            "            void",
            "                Setup() {}",
            "#line default",
            "            if (true) { void Repeat() {} } else { void repeat() {} }",
            "        }",
            "        void Cool() { void Setup() {} }",
            "    }",
            "}"
        ])!;
        Assert.Equal(6, Assert.Single(rows, row => row.Name == "static constructor local Bay.Warm.Setup").LineNumber);
        Assert.Equal(10, Assert.Single(rows, row => row.Name == "static constructor local Bay.Cool.Setup").LineNumber);
        Assert.DoesNotContain(rows, row => row.Name.Contains(".Warm.Repeat", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Static_constructor_local_epoch_backfills_only_the_new_saved_location()
    {
        var temp = Directory.CreateTempSubdirectory("parux-static-local-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            const string file = "Fixture.cs";
            const string name = "static constructor local Lighthouse.Lamp.Warm";
            File.WriteAllText(Path.Combine(root, file),
                "namespace Lighthouse;\nclass Lamp {\n    static Lamp() {\n        void Warm() {}\n    }\n}\n");
            File.WriteAllText(Path.Combine(root, "Sibling.cpp"), "int unrelated() { return 1; }");
            string state = temp.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var projector = new RepoIndexService(graph) { GitHistoryEvidenceProviderForTest = _ =>
                new Dictionary<string, (int CommitCount, long LastCommitUnix)>() };
            var index = new SemanticIndexV2Service(state, projector);
            index.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = ["repo"], VerifyAllHashes = true };
            index.Sync(request);
            index.Sync(request);
            var existing = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "static constructor Lighthouse.Lamp");
            foreach (var item in graph.ListEntities("symbol").Where(item => item.Name == name))
                Assert.True(graph.DeleteEntity(item.Id));
            using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
            {
                sql.Open();
                using var command = sql.CreateCommand();
                command.CommandText = "UPDATE semantic_csharp_projection SET epoch=37 WHERE alias='repo'";
                Assert.Equal(1, command.ExecuteNonQuery());
            }

            var projected = new List<string>();
            projector.AfterFileProjectedForTest = projected.Add;
            var reopened = new SemanticIndexV2Service(state, projector);
            var refresh = Assert.Single(reopened.Sync(request).Repositories);
            Assert.False(refresh.FullRebuild);
            Assert.Equal(0, refresh.ChangedFiles);
            Assert.Equal(new[] { file }, projected);
            string key = SavedRepoSymbolSearchPolicy.RepositoryKey(root)!;
            var page = graph.BrowseSavedSymbols(key, name, default);
            var found = Assert.Single(page.Symbols);
            Assert.Equal(file + ":4", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(page, page, found));
            Assert.Contains(graph.ListEntities("symbol"), row => row.Id == existing.Id);

            File.WriteAllText(Path.Combine(root, file), "namespace Lighthouse; class Lamp { static Lamp() {} }");
            Assert.Equal(1, Assert.Single(reopened.Sync(request).Repositories).ChangedFiles);
            Assert.Empty(graph.BrowseSavedSymbols(key, name, default).Symbols);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void Nested_static_epoch_refresh_keeps_the_direct_parent_and_withdraws_stale_nested_navigation()
    {
        var temp = Directory.CreateTempSubdirectory("parux-static-local-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            const string file = "Fixture.cs";
            const string name = "static constructor local Lighthouse.Lamp.Warm.Prepare";
            File.WriteAllText(Path.Combine(root, file),
                "namespace Lighthouse;\nclass Lamp {\n    static Lamp() {\n        void Warm() {\n            void Prepare() {}\n        }\n    }\n}\n");
            File.WriteAllText(Path.Combine(root, "Sibling.cpp"), "int unrelated() { return 1; }");
            string state = temp.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var projector = new RepoIndexService(graph) { GitHistoryEvidenceProviderForTest = _ =>
                new Dictionary<string, (int CommitCount, long LastCommitUnix)>() };
            var index = new SemanticIndexV2Service(state, projector);
            index.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = ["repo"], VerifyAllHashes = true };
            index.Sync(request);
            index.Sync(request);
            var existing = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "static constructor local Lighthouse.Lamp.Warm");
            foreach (var item in graph.ListEntities("symbol").Where(item => item.Name == name))
                Assert.True(graph.DeleteEntity(item.Id));
            using (var sql = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
            {
                sql.Open();
                using var command = sql.CreateCommand();
                command.CommandText = "UPDATE semantic_csharp_projection SET epoch=38 WHERE alias='repo'";
                Assert.Equal(1, command.ExecuteNonQuery());
            }

            var projected = new List<string>();
            projector.AfterFileProjectedForTest = projected.Add;
            var reopened = new SemanticIndexV2Service(state, projector);
            var refresh = Assert.Single(reopened.Sync(request).Repositories);
            Assert.False(refresh.FullRebuild);
            Assert.Equal(0, refresh.ChangedFiles);
            Assert.Equal(new[] { file }, projected);
            string key = SavedRepoSymbolSearchPolicy.RepositoryKey(root)!;
            var page = graph.BrowseSavedSymbols(key, name, default);
            var found = Assert.Single(page.Symbols);
            Assert.Equal(file + ":5", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(page, page, found));
            Assert.Contains(graph.ListEntities("symbol"), row => row.Id == existing.Id);

            File.WriteAllText(Path.Combine(root, file), "namespace Lighthouse; class Lamp { static Lamp() { void Warm() {} } }");
            Assert.Equal(1, Assert.Single(reopened.Sync(request).Repositories).ChangedFiles);
            Assert.Empty(graph.BrowseSavedSymbols(key, name, default).Symbols);
            Assert.Single(graph.ListEntities("symbol"), row => row.Name == existing.Name);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void Warm_graph_appends_only_the_new_location_without_resetting_existing_related_symbols()
    {
        var temp = Directory.CreateTempSubdirectory("parux-static-constructor-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            const string file = "Fixture.cs";
            File.WriteAllText(Path.Combine(root, file), """
                namespace Lighthouse;
                class Lamp {
                    public Lamp() {}
                    static
                        Lamp() {}
                }
                """);
            const string unrelatedFile = "Other.cpp";
            File.WriteAllText(Path.Combine(root, unrelatedFile), "int unrelated() { return 1; }");
            string state = temp.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var projector = new RepoIndexService(graph);
            var index = new SemanticIndexV2Service(state, projector);
            index.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = new() { "repo" } };
            index.Sync(request);
            index.Sync(request);

            var existingFile = Assert.Single(graph.ListEntities("file"), row => row.Name == file);
            var existingInstance = Assert.Single(graph.ListEntities("symbol"), row => row.Name == "constructor Lighthouse.Lamp/0");
            var existingUnrelated = Assert.Single(graph.ListEntities("file"), row => row.Name == unrelatedFile);
            var ownerNote = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Synthetic rationale", Source = "owner" });
            var ownerLink = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = ownerNote.Id, ToEntityId = existingInstance.Id, RelationType = "USES", Source = "owner" });

            // Retain a real preexisting C# index and manifest; remove only
            // the new alias to reproduce the prior declaration epoch.
            foreach (var row in graph.ListEntities("symbol").Where(row => row.Name == "static constructor Lighthouse.Lamp"))
                Assert.True(graph.DeleteEntity(row.Id));
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE semantic_csharp_projection SET epoch=35 WHERE alias='repo'";
                Assert.Equal(1, command.ExecuteNonQuery());
            }

            var projected = new List<string>();
            projector.AfterFileProjectedForTest = projected.Add;
            var reopened = new SemanticIndexV2Service(state, projector);
            var result = Assert.Single(reopened.Sync(request).Repositories);
            Assert.False(result.FullRebuild);
            Assert.Equal(0, result.ChangedFiles);
            var page = graph.BrowseSavedSymbols(SavedRepoSymbolSearchPolicy.RepositoryKey(root)!, "static constructor Lighthouse.Lamp", default);
            var located = Assert.Single(page.Symbols);
            Assert.Equal("static constructor Lighthouse.Lamp", located.Name);
            Assert.Equal(file + ":5", SavedRepoSymbolSearchPolicy.IndexedLocationForCopy(page, page, located));
            Assert.Equal(new[] { file }, projected);
            Assert.Equal(existingFile.Id, Assert.Single(graph.ListEntities("file"), row => row.Name == file).Id);
            Assert.Equal(existingInstance.Id, Assert.Single(graph.ListEntities("symbol"), row => row.Name == existingInstance.Name).Id);
            Assert.Equal(existingUnrelated.Id, Assert.Single(graph.ListEntities("file"), row => row.Name == unrelatedFile).Id);
            Assert.Contains(graph.GetNeighborhood(ownerNote.Id)!.OutgoingRelations, relation => relation.Id == ownerLink.Id);
            projected.Clear();
            reopened.Sync(request);
            Assert.Empty(projected);

            // A genuinely edited file must remove the old saved position.
            File.WriteAllText(Path.Combine(root, file), "namespace Lighthouse; class Lamp { public Lamp() {} }");
            Assert.Equal(1, Assert.Single(reopened.Sync(request).Repositories).ChangedFiles);
            Assert.Empty(graph.BrowseSavedSymbols(SavedRepoSymbolSearchPolicy.RepositoryKey(root)!, "static constructor Lighthouse.Lamp", default).Symbols);
            Assert.Equal(existingUnrelated.Id, Assert.Single(graph.ListEntities("file"), row => row.Name == unrelatedFile).Id);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            temp.Delete(recursive: true);
        }
    }
}
