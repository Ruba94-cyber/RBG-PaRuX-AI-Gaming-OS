using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpExternAliasDeclarationTests
{
    [Fact]
    public void Extern_aliases_use_physical_lines_and_qualified_syntax_scope()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "#line 900",
            "extern alias",
            "    @event;",
            "namespace Example.Inner {",
            "    extern alias Provider;",
            "    using Import = Provider::External.Type;",
            "    class Worker {}",
            "}",
            "namespace Other { extern alias Provider; }"
        ])!;
        Assert.Equal(new[]
        {
            ("extern alias event", "extern alias @event", 3),
            ("extern alias Example.Inner.Provider", "extern alias Example.Inner.Provider", 5),
            ("extern alias Other.Provider", "extern alias Other.Provider", 9)
        }, rows.Where(row => row.Name.StartsWith("extern alias ", StringComparison.Ordinal)));
        Assert.DoesNotContain(rows, row => row.Name == "Provider" || row.Name == "event");
    }

    [Fact]
    public void Reopened_namespace_conflicts_do_not_choose_a_location()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Example.Inner { extern alias @Provider; }",
            "namespace Example { namespace Inner { extern alias Provider; } }",
            "namespace Independent { extern alias Provider; }"
        ])!;
        var alias = Assert.Single(rows, row => row.Name.StartsWith("extern alias ", StringComparison.Ordinal));
        Assert.Equal(("extern alias Independent.Provider", "extern alias Independent.Provider", 3), alias);
    }

    [Fact]
    public void Overlong_display_spelling_does_not_hide_a_conflicting_alias()
    {
        string canonical = new('A', 60);
        string escaped = string.Concat(Enumerable.Repeat(@"\u0041", canonical.Length));
        var rows = CSharpDeclarationIndex.TryRead([
            $"namespace Example {{ extern alias {escaped}; }}",
            $"namespace Example {{ extern alias {canonical}; }}",
            $"namespace Independent {{ extern alias {canonical}; }}"
        ])!;
        var alias = Assert.Single(rows, row => row.Name.StartsWith("extern alias ", StringComparison.Ordinal));
        Assert.Equal($"extern alias Independent.{canonical}", alias.Name);
    }

    [Fact]
    public void Crowded_files_keep_prior_declaration_budget_and_order()
    {
        string[] lines = ["extern alias Provider;", ..Enumerable.Range(0, 1024).Select(i => $"class C{i} {{}}")];
        var rows = CSharpDeclarationIndex.TryRead(lines)!;
        Assert.Equal(1024, rows.Count);
        Assert.Equal("C1023", rows[^1].Name);
        Assert.DoesNotContain(rows, row => row.Name.StartsWith("extern alias ", StringComparison.Ordinal));
    }

    [Fact]
    public void Reopened_index_adds_alias_without_replacing_owner_links()
    {
        var temp = Directory.CreateTempSubdirectory("parux-csharp-extern-alias-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string file = "Fixture.cs";
            const string memberName = "extern alias LegacyFramework";
            File.WriteAllText(Path.Combine(root, file), """
                #line 900
                extern alias
                    LegacyFramework;
                class Worker {}
                """);
            const string otherFile = "Unchanged.cpp";
            File.WriteAllText(Path.Combine(root, otherFile), "int unaffected() { return 1; }");
            string state = temp.CreateSubdirectory("state").FullName;
            var graph = new ContextGraphStore(state);
            var projector = new RepoIndexService(graph);
            var index = new SemanticIndexV2Service(state, projector);
            index.Register(new RegisterSemanticRepositoryRequest { Alias = "repo", RepositoryRoot = root });
            var request = new SemanticIndexSyncRequest { Aliases = new() { "repo" } };
            index.Sync(request);
            index.Sync(request);

            var existingFile = Assert.Single(graph.ListEntities("file"), item => item.Name == file);
            var existingType = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Worker");
            var existingOtherFile = Assert.Single(graph.ListEntities("file"), item => item.Name == otherFile);
            var ownerNote = graph.CreateEntity(new CreateContextEntityRequest
                { EntityType = "note", Name = "Fixture note", Source = "owner" });
            var ownerLink = graph.CreateRelation(new CreateContextRelationRequest
                { FromEntityId = ownerNote.Id, ToEntityId = existingType.Id, RelationType = "USES", Source = "owner" });
            var currentMember = graph.ListEntities("symbol").SingleOrDefault(row => row.Name == memberName);
            if (currentMember is not null) Assert.True(graph.DeleteEntity(currentMember.Id));
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE semantic_csharp_projection SET epoch=14 WHERE alias='repo'";
            Assert.Equal(1, command.ExecuteNonQuery());

            var projected = new List<string>();
            projector.AfterFileProjectedForTest = projected.Add;
            var reopened = new SemanticIndexV2Service(state, projector);
            var result = Assert.Single(reopened.Sync(request).Repositories);
            Assert.False(result.FullRebuild);
            Assert.Equal(0, result.ChangedFiles);
            Assert.Equal(new[] { file }, projected);
            Assert.Equal(existingFile.Id, Assert.Single(graph.ListEntities("file"), row => row.Name == file).Id);
            Assert.Equal(existingType.Id, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Worker").Id);
            Assert.Equal(existingOtherFile.Id, Assert.Single(graph.ListEntities("file"), row => row.Name == otherFile).Id);
            Assert.Contains(graph.GetNeighborhood(ownerNote.Id)!.OutgoingRelations, relation => relation.Id == ownerLink.Id);
            var search = reopened.Search(new SemanticIndexSearchRequest { Query = "LegacyFramework", Aliases = new() { "repo" } });
            var location = Assert.Single(search.SymbolLocations, row => row.LineNumber == 3
                && search.RelevantSymbols[row.Rank].Contains(memberName, StringComparison.Ordinal));
            Assert.Equal(file, location.RelativePath);
            projected.Clear();
            reopened.Sync(request);
            Assert.Empty(projected);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }
}
