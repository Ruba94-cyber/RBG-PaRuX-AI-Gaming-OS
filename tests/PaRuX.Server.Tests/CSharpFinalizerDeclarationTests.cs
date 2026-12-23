using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CSharpFinalizerDeclarationTests
{
    [Fact]
    public void Finalizers_have_distinct_identifiers_without_body_or_attribute_text()
    {
        var rows = CSharpDeclarationIndex.TryRead([
            "class Worker {",
            "    Worker() {}",
            "    [MarkerAttribute]",
            "    ~",
            "        Worker() { Trace(\"body_marker\"); }",
            "    class Inner { ~Inner() => Trace(\"inner_marker\"); }",
            "}"
        ])!;
        // Qualified navigation aliases follow the declarations; they are asserted separately.
        var declared = rows.Where(row => !row.Name.StartsWith("constructor ", StringComparison.Ordinal)
            && !row.Name.StartsWith("finalizer ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(new[] { "Worker", "Worker", "Inner", "~Worker", "~Inner" }, declared.Select(row => row.Name));
        Assert.Equal(new[] { 1, 2, 6, 5, 6 }, declared.Select(row => row.LineNumber));
        Assert.Equal(("constructor Worker/0", "constructor Worker/0", 2),
            Assert.Single(rows, row => row.Name.StartsWith("constructor ", StringComparison.Ordinal)));
        Assert.Equal(new[] { ("finalizer Worker", "finalizer Worker", 5), ("finalizer Worker.Inner", "finalizer Worker.Inner", 6) },
            rows.Where(row => row.Name.StartsWith("finalizer ", StringComparison.Ordinal))
                .Select(row => (row.Name, row.Signature, row.LineNumber)));
        Assert.All(rows.Where(row => row.Name.StartsWith('~')), row =>
        {
            Assert.DoesNotContain("marker", row.Signature, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("~", row.Signature);
        });
    }

    [Fact]
    public void Finalizers_do_not_displace_earlier_declarations()
    {
        string[] source = new[] { "class Worker {", "~Worker() {}" }
            .Concat(Enumerable.Range(0, 1024).Select(n => $"public int Value{n};")).Append("}").ToArray();
        var rows = CSharpDeclarationIndex.TryRead(source)!;
        Assert.Equal(1024, rows.Count);
        Assert.Equal("Value1022", rows[^1].Name);
        Assert.DoesNotContain(rows, row => row.Name == "~Worker");
        Assert.Throws<OperationCanceledException>(() => CSharpDeclarationIndex.TryRead(source, new(canceled: true)));
    }

    [Fact]
    public void Existing_index_updates_unchanged_source_and_preserves_owned_links()
    {
        var temp = Directory.CreateTempSubdirectory("parux-csharp-finalizer-");
        try
        {
            string root = temp.CreateSubdirectory(".parux-agents").CreateSubdirectory("repo").FullName;
            Assert.False(AgentWorktreeGitTrust.IsTrustedGitWorkingDirectory(root, out _));
            const string file = "Fixture.cs";
            const string finalizer = "~Worker";
            File.WriteAllText(Path.Combine(root, file), """
                class Worker {
                    void Read() {}
                    ~Worker() {}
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
            Assert.True(graph.DeleteEntity(Assert.Single(graph.ListEntities("symbol"), row => row.Name == finalizer).Id));
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(state, "semantic-index-v2.db"), Pooling = false }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE semantic_csharp_projection SET epoch=6 WHERE alias='repo'";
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
            var search = index.Search(new SemanticIndexSearchRequest { Query = "worker", Aliases = new() { "repo" } });
            var declared = search.SymbolLocations.Where(location => location.LineNumber == 3).ToArray();
            Assert.All(declared, location => Assert.Equal(file, location.RelativePath));
            // The declaration and its qualified navigation alias, and nothing else.
            Assert.Equal(2, declared.Length);
            var saved = Assert.Single(declared, location => search.RelevantSymbols[location.Rank].Contains(finalizer));
            Assert.Single(declared, location => search.RelevantSymbols[location.Rank].Contains("finalizer Worker"));
            projected.Clear();
            index.Sync(request);
            Assert.Empty(projected);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); temp.Delete(true); }
    }
}
