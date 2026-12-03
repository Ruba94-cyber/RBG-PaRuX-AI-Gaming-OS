using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ContextBuildRepositoryGamingBoundaryTests
{
    [Fact]
    public async Task Gaming_refuses_explicit_repository_context_but_keeps_memory_only_requests()
    {
        string root = Directory.CreateTempSubdirectory("parux-context-repo-gaming-").FullName;
        try
        {
            string repo = Directory.CreateDirectory(Path.Combine(root, "repo")).FullName;
            await File.WriteAllTextAsync(Path.Combine(repo, "CalendarCatalog.cs"), "public sealed class CalendarCatalog { }");
            var graph = new ContextGraphStore(Path.Combine(root, "graph"));
            var index = new RepoIndexService(graph);
            Assert.Equal(1, index.IndexRepository(repo).FilesIndexed);
            var memory = new MemoryStore(new EmbeddingService(Path.Combine(root, "no-model")), Path.Combine(root, "memory"));
            memory.Add(new MemoryAddRequest { Content = "Calendar catalog appointment reminder." });

            using var factory = new ApiSecurityTests.PaRuXFactory();
            using var scoped = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ContextGraphStore>();
                services.RemoveAll<RepoIndexService>();
                services.RemoveAll<MemoryStore>();
                services.AddSingleton(graph);
                services.AddSingleton(index);
                services.AddSingleton(memory);
            }));
            using HttpClient client = scoped.CreateClient();
            client.DefaultRequestHeaders.Add("X-PaRuX-Token", scoped.Services.GetRequiredService<ServerState>().Token);
            LocalRuntimeService runtime = scoped.Services.GetRequiredService<LocalRuntimeService>();
            runtime.SetGamingState(true);
            try
            {
                using var blocked = await client.PostAsJsonAsync("/api/v1/context/build", Request(repo, true));
                using var invalidButBlocked = await client.PostAsJsonAsync("/api/v1/context/build", Request(Path.Combine(root, "missing"), true));
                await AssertGamingConflict(blocked);
                await AssertGamingConflict(invalidButBlocked);

                // Setting a path by itself is not opt-in to repository retrieval.
                using var memoryOnly = await client.PostAsJsonAsync("/api/v1/context/build", Request(repo, false));
                Assert.Equal(HttpStatusCode.OK, memoryOnly.StatusCode);
                var pack = await memoryOnly.Content.ReadFromJsonAsync<ContextPackDto>();
                Assert.NotNull(pack);
                Assert.Contains(pack.Items, item => item.Kind == "memory" && item.Content.Contains("appointment reminder", StringComparison.Ordinal));
                Assert.DoesNotContain(pack.Items, item => item.Kind.StartsWith("repository_", StringComparison.Ordinal));
            }
            finally { runtime.SetGamingState(false); }

            using var retry = await client.PostAsJsonAsync("/api/v1/context/build", Request(repo, true));
            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
            var restored = await retry.Content.ReadFromJsonAsync<ContextPackDto>();
            Assert.NotNull(restored);
            Assert.Contains(restored.Items, item => item.Kind == "repository_file" && item.Content.Contains("CalendarCatalog.cs", StringComparison.Ordinal));
            Assert.Contains(restored.Items, item => item.Kind == "repository_symbol");
        }
        finally
        {
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(root, "graph", "context-graph.db"));
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(root, "memory", "memory.db"));
            Directory.Delete(root, recursive: true);
        }
    }

    private static ContextBuildRequest Request(string repo, bool includeRepository) => new()
    {
        Query = "calendar catalog appointment",
        IncludeMemory = true, IncludeRag = false, IncludeGraph = false, IncludeArtifacts = false,
        IncludeWeb = false, IncludeConversationHistory = false, IncludeRepository = includeRepository,
        RepositoryPath = repo
    };

    private static async Task AssertGamingConflict(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("gaming_active", json.RootElement.GetProperty("code").GetString());
    }
}
