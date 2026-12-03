using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.ContextGraph;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SemanticIndexV2PublicationOwnershipTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-semantic-owner-" + Guid.NewGuid().ToString("N"));
    private string State => Path.Combine(_root, "state");
    private string Original => Path.Combine(_root, "repo");
    private string Sibling => Path.Combine(_root, "repo-extra");

    [Theory]
    [InlineData("delete")]
    [InlineData("same-root")]
    [InlineData("rebind")]
    public async Task Prepared_sync_cannot_resurrect_or_publish_against_a_replaced_registration(string operation)
    {
        Write(Original, "OriginalToken");
        Write(Sibling, "SiblingToken");
        var graph = new ContextGraphStore(State);
        var index = new RepoIndexService(graph);
        var owner = new SemanticIndexV2Service(State, index);
        Register(owner, "repo", Original);
        Register(owner, "sibling", Sibling);
        Sync(owner, "repo");
        Sync(owner, "sibling");
        Write(Original, "UnpublishedToken");

        using var continueStale = new ManualResetEventSlim();
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale = new SemanticIndexV2Service(State, new RepoIndexService(new ContextGraphStore(State)))
        {
            BeforePublishForTests = () =>
            {
                prepared.TrySetResult();
                if (!continueStale.Wait(Deadline)) throw new TimeoutException("Fixture did not release the scan.");
            }
        };
        Task staleTask = Task.Run(() => Sync(stale, "repo"));
        try
        {
            await prepared.Task.WaitAsync(Deadline);
            if (operation != "rebind") Assert.True(owner.Unregister("repo"));
            if (operation == "same-root") Register(owner, "repo", Original);
            if (operation == "rebind")
            {
                string replacement = Path.Combine(_root, "replacement");
                Write(replacement, "ReplacementToken");
                Register(owner, "repo", replacement);
                Sync(owner, "repo");
            }
        }
        finally { continueStale.Set(); }

        Exception? staleFailure = await Record.ExceptionAsync(() => staleTask);
        Assert.DoesNotContain(graph.ListEntities("symbol"), token => token.Name is "OriginalToken" or "UnpublishedToken");
        Assert.Contains(graph.ListEntities("symbol"), token => token.Name == "SiblingToken");
        Assert.Equal(operation == "rebind" ? 1 : 0, CountRows("semantic_files", "repo"));
        Assert.Equal(0, CountRows("semantic_pending", "repo"));
        Assert.IsType<SemanticIndexV2Service.SyncSupersededException>(staleFailure);
        if (operation == "same-root")
        {
            Assert.Null(owner.ListRepositories().Single(repo => repo.Alias == "repo").LastSyncedUtc);
            Assert.True(Sync(owner, "repo").FullRebuild);
            Assert.Contains(graph.ListEntities("symbol"), token => token.Name == "UnpublishedToken");
        }
        if (operation == "rebind")
        {
            Assert.Contains(graph.ListEntities("symbol"), token => token.Name == "ReplacementToken");
            SemanticRepositorySyncResult result = Sync(owner, "repo");
            Assert.False(result.FullRebuild);
            Assert.Equal(0, result.ChangedFiles + result.AddedFiles + result.RemovedFiles);
        }
    }

    [Fact]
    public async Task Another_sync_cannot_clear_the_newer_projection_with_an_older_snapshot()
    {
        Write(Original, "InitialToken");
        var graph = new ContextGraphStore(State);
        var owner = new SemanticIndexV2Service(State, new RepoIndexService(graph));
        Register(owner, "repo", Original);
        Sync(owner, "repo");
        Write(Original, "OlderToken");

        using var continueStale = new ManualResetEventSlim();
        var prepared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stale = new SemanticIndexV2Service(State, new RepoIndexService(new ContextGraphStore(State)))
        {
            BeforePublishForTests = () =>
            {
                prepared.TrySetResult();
                if (!continueStale.Wait(Deadline)) throw new TimeoutException("Fixture did not release the scan.");
            }
        };
        Task staleTask = Task.Run(() => Sync(stale, "repo"));
        try
        {
            await prepared.Task.WaitAsync(Deadline);
            Write(Original, "NewerToken");
            Assert.Equal(1, Sync(owner, "repo").ChangedFiles);
        }
        finally { continueStale.Set(); }

        Exception? staleFailure = await Record.ExceptionAsync(() => staleTask);
        Assert.Contains(graph.ListEntities("symbol"), token => token.Name == "NewerToken");
        Assert.DoesNotContain(graph.ListEntities("symbol"), token => token.Name == "OlderToken");
        Assert.Equal(0, Sync(owner, "repo").ChangedFiles);
        Assert.Equal(0, CountRows("semantic_pending", "repo"));
        Assert.IsType<SemanticIndexV2Service.SyncSupersededException>(staleFailure);
    }

    private static void Register(SemanticIndexV2Service service, string alias, string root) =>
        service.Register(new RegisterSemanticRepositoryRequest { Alias = alias, RepositoryRoot = root });

    private static SemanticRepositorySyncResult Sync(SemanticIndexV2Service service, string alias) =>
        Assert.Single(service.Sync(new SemanticIndexSyncRequest { Aliases = [alias], VerifyAllHashes = true }).Repositories);

    private static void Write(string root, string symbol)
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "Source.cs"), "public sealed class TestSource\n{\n    public void " + symbol + "() {}\n}\n");
    }

    private long CountRows(string table, string alias)
    {
        using var connection = new SqliteConnection(SqlitePoolIsolation.BuildConnectionString(
            Path.Combine(State, "semantic-index-v2.db"), SqliteOpenMode.ReadOnly));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM " + table + " WHERE alias=$alias;";
        command.Parameters.AddWithValue("$alias", alias);
        return (long)command.ExecuteScalar()!;
    }

    public void Dispose()
    {
        foreach (string db in new[] { "context-graph.db", "semantic-index-v2.db" })
            SqlitePoolIsolation.ClearDatabasePools(Path.Combine(State, db));
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
