using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpMethodTypeParameterDeclarationTests
{
    [Fact]
    public void Method_parameters_are_qualified_and_use_exact_physical_lines()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Example;",
            "class Worker<TOuter> {",
            "    void @event<",
            "        [Marker] @value, TKey>",
            "        () where TKey : UnrelatedConstraint { }",
            "    void Other<T>() { void Hidden<TLocal>() {} }",
            "#line 800",
            "    void Mapped<TMapped>() {}",
            "}",
        ])!;
        Assert.Equal(new[]
        {
            ("method type parameter Example.Worker<>.event<,>.value", "method type parameter Example.Worker<>.@event<,>.@value", 4),
            ("method type parameter Example.Worker<>.event<,>.TKey", "method type parameter Example.Worker<>.@event<,>.TKey", 4),
            ("method type parameter Example.Worker<>.Other<>.T", "method type parameter Example.Worker<>.Other<>.T", 6),
            ("method type parameter Example.Worker<>.Mapped<>.TMapped", "method type parameter Example.Worker<>.Mapped<>.TMapped", 8)
        }, Parameters(rows));
        Assert.Contains(rows, row => row.Name == "type parameter Example.Worker<>.TOuter");
    }

    [Fact]
    public void Overloads_and_partial_pairs_are_ambiguous_even_with_different_parameter_names()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "namespace Example;",
            "partial class Worker {",
            "    void Pick<T>(int p) {}",
            "    void @Pick<U>(string p) {}",
            "    void Pick<T, U>() {}",
            "    partial void Trace<T>();",
            "    void Repeat<T, @T, U>() {}",
            "    void IContract.Visit<T>() {}",
            "}",
            "partial class Worker { partial void Trace<T>() {} }",
            "class Other { void Pick<T>() {} }",
        ])!;
        Assert.Equal(new[]
        {
            ("method type parameter Example.Worker.Pick<,>.T", "method type parameter Example.Worker.Pick<,>.T", 5),
            ("method type parameter Example.Worker.Pick<,>.U", "method type parameter Example.Worker.Pick<,>.U", 5),
            ("method type parameter Example.Worker.Repeat<,,>.U", "method type parameter Example.Worker.Repeat<,,>.U", 7),
            ("method type parameter Example.Other.Pick<>.T", "method type parameter Example.Other.Pick<>.T", 11)
        }, Parameters(rows));
        Assert.Equal(4, rows.Count(row => row.Name == "Pick"));
    }

    [Fact]
    public void Overlong_display_spelling_cannot_hide_a_duplicate_method()
    {
        // The escaped token is longer than a displayed alias, but has the same C# value.
        string method = new('A', 50);
        string escaped = string.Concat(Enumerable.Repeat(@"\u0041", 50));
        var rows = CSharpDeclarationIndex.TryRead([
            "class Host {",
            $"  void {method}<T>(int p) {{}}",
            $"  void {escaped}<U>(string p) {{}}",
            "  void Independent<X>() {}",
            "}",
        ])!;
        Assert.Equal("method type parameter Host.Independent<>.X", Assert.Single(Parameters(rows)).Name);
    }

    [Fact]
    public void Method_parameter_rows_do_not_spend_prior_declaration_capacity()
    {
        var lines = new[] { "namespace Example;", "class Worker<T> {", "void Exact<M>() {}" }
            .Concat(Enumerable.Range(0, 1020).Select(i => $"int Field{i};")).Append("}").ToArray();
        var rows = CSharpDeclarationIndex.TryRead(lines)!;
        Assert.Equal(1024, rows.Count);
        Assert.Contains(rows, row => row.Name == "type parameter Example.Worker<>.T");
        Assert.Empty(Parameters(rows));
    }

    private static IEnumerable<(string Name, string Signature, int LineNumber)> Parameters(
        IEnumerable<(string Name, string Signature, int LineNumber)> rows) =>
        rows.Where(row => row.Name.StartsWith("method type parameter ", StringComparison.Ordinal));

    [Fact]
    public void Reopened_repository_adds_method_type_parameter_without_replacing_owner_links()
    {
        var temp = Directory.CreateTempSubdirectory("parux-csharp-method-type-parameter-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string file = "Fixture.cs";
            const string memberName = "method type parameter Worker.Paint<>.PaintOptions";
            File.WriteAllText(Path.Combine(root, file), """
                class Worker {
                    void Paint<
                        PaintOptions>() {}
                }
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
            var existingType = Assert.Single(graph.ListEntities("symbol"), item => item.Name == "Paint");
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
            command.CommandText = "UPDATE semantic_csharp_projection SET epoch=13 WHERE alias='repo'";
            Assert.Equal(1, command.ExecuteNonQuery());

            var projected = new List<string>();
            projector.AfterFileProjectedForTest = projected.Add;
            var reopened = new SemanticIndexV2Service(state, projector);
            var result = Assert.Single(reopened.Sync(request).Repositories);
            Assert.False(result.FullRebuild);
            Assert.Equal(0, result.ChangedFiles);
            Assert.Equal(new[] { file }, projected);
            Assert.Equal(existingFile.Id, Assert.Single(graph.ListEntities("file"), row => row.Name == file).Id);
            Assert.Equal(existingType.Id, Assert.Single(graph.ListEntities("symbol"), row => row.Name == "Paint").Id);
            Assert.Equal(existingOtherFile.Id, Assert.Single(graph.ListEntities("file"), row => row.Name == otherFile).Id);
            Assert.Contains(graph.GetNeighborhood(ownerNote.Id)!.OutgoingRelations, relation => relation.Id == ownerLink.Id);
            var search = reopened.Search(new SemanticIndexSearchRequest { Query = "PaintOptions", Aliases = new() { "repo" } });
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
