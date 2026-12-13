using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ConversationPrivacyStoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-shared-chat-fixture-");
    private ConversationStore Store => new(_root.FullName);

    [Theory]
    [InlineData("""{"IsIncognito":true}""")]
    [InlineData("""{"isIncognito":false}""")]
    [InlineData("""{"IsIncognito":false,"IsIncognito":true}""")]
    [InlineData("""{"IsIncognito":false,"isIncognito":true}""")]
    [InlineData("""{"IsIncognito":null}""")]
    [InlineData("""{"IsIncognito":"false"}""")]
    [InlineData("""{"\u0049sIncognito":true}""")]
    [InlineData("[]")]
    [InlineData("{")]
    public void Private_or_ambiguous_documents_cannot_enter_shared_history(string json)
    {
        var store = Store;
        string id = Guid.NewGuid().ToString("D");
        Assert.Throws<InvalidDataException>(() => store.Save(id, Request(json)));
        Assert.Empty(store.List());
        Assert.Null(store.Get(id));
    }

    [Theory]
    [InlineData("""{"IsIncognito":true}""")]
    [InlineData("""{"IsIncognito":false,"isIncognito":true}""")]
    [InlineData("{")]
    public void Old_private_rows_hide_metadata_content_and_media_without_deletion(string json)
    {
        var store = Store;
        Guid conversation = Guid.NewGuid();
        Guid device = Guid.NewGuid();
        Guid firstJob = Guid.NewGuid();
        string id = conversation.ToString("D");
        store.Save(id, Request("""{"IsIncognito":false}"""));
        Assert.Equal(ConversationMediaAttachResult.Attached, store.AddMediaReference(conversation, device, firstJob));

        // Simulate a row persisted by an earlier release or restored from a backup.
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root.FullName, "conversations.db"),
            Pooling = false
        }.ConnectionString);
        db.Open();
        using var raw = db.CreateCommand();
        raw.CommandText = "UPDATE conversations SET document_json = $json WHERE id = $id;";
        raw.Parameters.AddWithValue("$json", json);
        raw.Parameters.AddWithValue("$id", id);
        Assert.Equal(1, raw.ExecuteNonQuery());

        var reopened = Store;
        Assert.Empty(reopened.List());
        Assert.Null(reopened.Get(id));
        Assert.False(reopened.Delete(id));
        Assert.Empty(reopened.ListMediaReferences(conversation, device));
        Assert.Equal(ConversationMediaAttachResult.ConversationMissing,
            reopened.AddMediaReference(conversation, device, Guid.NewGuid(), createAnchor: true));
        Assert.Throws<InvalidDataException>(() => reopened.Save(id, Request("{}")));

        raw.CommandText = "SELECT document_json FROM conversations WHERE id = $id;";
        Assert.Equal(json, raw.ExecuteScalar());
        raw.CommandText = "SELECT count(*) FROM conversation_media_refs WHERE conversation_id = $id;";
        Assert.Equal(1L, raw.ExecuteScalar());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"IsIncognito":false}""")]
    [InlineData("""{"Messages":[{"IsIncognito":true}]}""")]
    public void Retained_legacy_and_current_history_remains_shared(string json)
    {
        var store = Store;
        Guid conversation = Guid.NewGuid();
        Guid device = Guid.NewGuid();
        Guid job = Guid.NewGuid();
        string id = conversation.ToString("D");
        store.Save(id, Request(json));
        Assert.Equal(ConversationMediaAttachResult.Attached, store.AddMediaReference(conversation, device, job));
        var reopened = Store;
        Assert.Equal(id, Assert.Single(reopened.List()).Id);
        Assert.Equal(json, reopened.Get(id)!.DocumentJson);
        Assert.Equal(job, Assert.Single(reopened.ListMediaReferences(conversation, device)));
        Assert.True(reopened.Delete(id));
        Assert.Empty(reopened.List());
        Assert.Empty(reopened.ListMediaReferences(conversation, device));
    }

    private static ConversationUpsertRequest Request(string json) => new() { Title = "Fixture", DocumentJson = json };
    public void Dispose() => _root.Delete(recursive: true);
}
