using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CoreSqliteLiteralPathTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-literal-db-" + Guid.NewGuid().ToString("N"));

    private string State => Path.Combine(_root, "Historique; été");
    private string Snapshot(string name) => Path.Combine(_root, "Copia; " + name + ".db");

    [Fact]
    public void Conversations_and_media_refs_survive_exact_online_backup_and_restore()
    {
        var history = new ConversationStore(State);
        Guid first = Guid.NewGuid(), second = Guid.NewGuid(), pair = Guid.NewGuid(), media = Guid.NewGuid();
        Save(history, first, "Saved conversation");
        Assert.Equal(ConversationMediaAttachResult.Attached, history.AddMediaReference(first, pair, media));
        string snapshot = Snapshot("conversazioni");
        history.BackupDatabaseTo(snapshot);
        Save(history, second, "Later conversation");

        history.ReplaceDatabaseFile(snapshot);

        Assert.Equal("Saved conversation", Assert.Single(history.List()).Title);
        Assert.Equal(media, Assert.Single(history.ListMediaReferences(first, pair)));
        Assert.True(File.Exists(Path.Combine(State, "conversations.db")));
        Assert.True(File.Exists(snapshot));
    }

    [Fact]
    public void Memory_backup_and_restore_work_without_an_embedding_runtime()
    {
        using var embeddings = new EmbeddingService(Path.Combine(_root, "no model downloaded"));
        var memory = new MemoryStore(embeddings, State);
        memory.Add(new MemoryAddRequest { Content = "Saved memory." });
        string snapshot = Snapshot("memoria");
        memory.BackupDatabaseTo(snapshot);
        memory.Add(new MemoryAddRequest { Content = "Later memory." });

        memory.ReplaceDatabaseFile(snapshot);

        Assert.Equal("Saved memory.", Assert.Single(memory.List()).Content);
        Assert.True(File.Exists(Path.Combine(State, "memory.db")));
        Assert.True(File.Exists(snapshot));
    }

    private static void Save(ConversationStore history, Guid id, string title) =>
        history.Save(id.ToString("D"), new ConversationUpsertRequest
        {
            Title = title, CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow, DocumentJson = "{}"
        });

    public void Dispose()
    {
        foreach (string file in new[] { Path.Combine(State, "conversations.db"), Path.Combine(State, "memory.db") })
            SqlitePoolIsolation.ClearDatabasePools(file);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
