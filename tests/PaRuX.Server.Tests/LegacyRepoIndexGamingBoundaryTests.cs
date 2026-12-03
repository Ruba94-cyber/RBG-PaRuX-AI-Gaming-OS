using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LegacyRepoIndexGamingBoundaryTests
{
    [Fact]
    public async Task Gaming_refuses_legacy_index_and_search_without_replacing_the_previous_graph()
    {
        string root = Directory.CreateTempSubdirectory("parux-v1-repo-gaming-").FullName;
        try
        {
            string repo = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            string database = Path.Combine(root, "graph");
            string file = Path.Combine(repo, "ProjectBook.cs");
            const string original = "public sealed class OldCatalog { }";
            const string revised = "public sealed class NewCatalog { }";
            await File.WriteAllTextAsync(file, original);
            var store = new ContextGraphStore(database);
            var index = new RepoIndexService(store);
            Assert.Equal(1, index.IndexRepository(repo).FilesIndexed);
            string[] oldGraph = SnapshotGraph(database);
            Assert.NotEmpty(oldGraph);
            int beforeProbes = index.GitHistoryProbeCountForTest;
            await File.WriteAllTextAsync(file, revised);

            using var factory = new ApiSecurityTests.PaRuXFactory();
            using var scoped = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ContextGraphStore>();
                services.RemoveAll<RepoIndexService>();
                services.AddSingleton(store);
                services.AddSingleton(index);
            }));
            using HttpClient client = scoped.CreateClient();
            client.DefaultRequestHeaders.Add("X-PaRuX-Token", scoped.Services.GetRequiredService<ServerState>().Token);
            LocalRuntimeService runtime = scoped.Services.GetRequiredService<LocalRuntimeService>();
            // Testing ignores the live Gaming marker. Only this fixture's runtime epoch is canceled.
            runtime.SetGamingState(true);
            try
            {
                using var blockedIndex = await client.PostAsJsonAsync("/api/v1/repo-index", new IndexRepositoryRequest { RepositoryPath = repo });
                using var blockedSearch = await client.PostAsJsonAsync("/api/v1/repo-index/search", Search(repo));
                using var blockedBeforePath = await client.PostAsJsonAsync("/api/v1/repo-index",
                    new IndexRepositoryRequest { RepositoryPath = Path.Combine(root, "not-a-repository") });
                await AssertGamingConflict(blockedIndex);
                await AssertGamingConflict(blockedSearch);
                await AssertGamingConflict(blockedBeforePath);
                Assert.Equal(oldGraph, SnapshotGraph(database));
                Assert.Equal(beforeProbes, index.GitHistoryProbeCountForTest);
                Assert.Equal(revised, await File.ReadAllTextAsync(file));
            }
            finally { runtime.SetGamingState(false); }

            // Returning to AI does not queue or rebuild this index; the user must retry.
            using var oldResult = await client.PostAsJsonAsync("/api/v1/repo-index/search", Search(repo));
            Assert.Equal(HttpStatusCode.OK, oldResult.StatusCode);
            Assert.Contains("OldCatalog", await oldResult.Content.ReadAsStringAsync());
            Assert.Equal(oldGraph, SnapshotGraph(database));
            Assert.Equal(beforeProbes, index.GitHistoryProbeCountForTest);

            using var retry = await client.PostAsJsonAsync("/api/v1/repo-index", new IndexRepositoryRequest { RepositoryPath = repo });
            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
            Assert.Equal(beforeProbes + 1, index.GitHistoryProbeCountForTest);
            using var newResult = await client.PostAsJsonAsync("/api/v1/repo-index/search", Search(repo));
            Assert.Equal(HttpStatusCode.OK, newResult.StatusCode);
            Assert.Contains("NewCatalog", await newResult.Content.ReadAsStringAsync());
            Assert.DoesNotContain(SnapshotGraph(database), row => row.Contains("OldCatalog", StringComparison.Ordinal));
            Assert.Equal(revised, await File.ReadAllTextAsync(file));
        }
        finally
        {
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(root, "graph", "context-graph.db"));
            Directory.Delete(root, recursive: true);
        }
    }

    private static RepoContextSearchRequest Search(string repo) => new() { RepositoryPath = repo, GoalText = "catalog" };

    private static async Task AssertGamingConflict(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("gaming_active", json.RootElement.GetProperty("code").GetString());
    }

    private static string[] SnapshotGraph(string database)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(database, "context-graph.db"), Pooling = false
        }.ToString());
        db.Open();
        var rows = new List<string>();
        foreach (string select in new[]
        {
            "SELECT id, entity_type, name, metadata_json, source FROM context_entities ORDER BY id;",
            "SELECT id, from_entity_id, relation_type, to_entity_id, source FROM context_relations ORDER BY id;",
            "SELECT source, entity_id, imports_json, calls_json FROM repo_topology_inputs ORDER BY source;"
        })
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = select;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                rows.Add(JsonSerializer.Serialize(Enumerable.Range(0, reader.FieldCount)
                    .Select(column => reader.IsDBNull(column) ? null : reader.GetString(column))));
        }
        return rows.ToArray();
    }
}
