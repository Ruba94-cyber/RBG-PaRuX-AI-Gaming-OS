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
        Assert.False(reopened.RenameRetained(id, "new"));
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Metadata_only_rename_keeps_the_latest_full_document_and_media_after_reopen(bool hasTitle)
    {
        var store = Store;
        Guid conversation = Guid.NewGuid(), device = Guid.NewGuid(), job = Guid.NewGuid();
        string id = conversation.ToString("D");
        store.Save(id, Request("""{"Title":"Previous","Messages":[]}"""));
        Assert.Equal(ConversationMediaAttachResult.Attached, store.AddMediaReference(conversation, device, job));
        // A second client saves a newer revision before the title-only request arrives.
        string json = """{"Title":"Newer","IsIncognito":false,"IsFavorite":true,"Messages":[{"Content":"newer revision","ComicStory":{"Revision":9},"Attachments":[{"Id":"test","Digest":"synthetic"}]}],"FutureField":{"Keep":42}}""";
        if (!hasTitle) json = json.Replace(@"""Title"":""Newer"",", "", StringComparison.Ordinal);
        store.Save(id, Request(json));
        var newest = store.Get(id)!;

        Assert.True(Store.RenameRetained(id, "  New \"fixture\" title  "));
        var result = Store.Get(id)!;
        Assert.Equal("New \"fixture\" title", result.Title);
        Assert.Equal(result.Title, Assert.Single(Store.List()).Title);
        Assert.Equal(newest.CreatedUtc, result.CreatedUtc);
        Assert.Equal(newest.UpdatedUtc, result.UpdatedUtc);
        Assert.Equal(job, Assert.Single(Store.ListMediaReferences(conversation, device)));
        var expected = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        expected["Title"] = result.Title;
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(expected,
            System.Text.Json.Nodes.JsonNode.Parse(result.DocumentJson)));
    }

    [Theory]
    [InlineData("""{"Title":"A","Title":"B"}""")]
    [InlineData("""{"Title":"A","title":"B"}""")]
    [InlineData("""{"title":"B"}""")]
    [InlineData("""{"Title":{"value":"B"}}""")]
    public void Ambiguous_existing_titles_are_not_rewritten(string json)
    {
        var store = Store;
        string id = Guid.NewGuid().ToString("D");
        store.Save(id, Request(json));
        Assert.False(store.RenameRetained(id, "new"));
        Assert.Equal(json, Store.Get(id)!.DocumentJson);
    }

    [Fact]
    public void Escaped_existing_title_is_not_duplicated_when_renamed()
    {
        var store = Store;
        string id = Guid.NewGuid().ToString("D");
        const string json = """{"\u0054itle":"previous"}""";
        store.Save(id, Request(json));
        if (store.RenameRetained(id, "new"))
        {
            using var renamed = System.Text.Json.JsonDocument.Parse(Store.Get(id)!.DocumentJson);
            Assert.Equal("new", Assert.Single(renamed.RootElement.EnumerateObject()).Value.GetString());
        }
        else
            Assert.Equal(json, Store.Get(id)!.DocumentJson);
    }

    [Fact]
    public void Rename_cannot_create_a_missing_or_restore_a_deleted_conversation()
    {
        var store = Store;
        string id = Guid.NewGuid().ToString("D");
        Assert.False(store.RenameRetained(id, "new"));
        store.Save(id, Request("{}"));
        Assert.True(store.Delete(id));
        Assert.False(store.RenameRetained(id, "new"));
        Assert.Empty(Store.List());
        Assert.Throws<InvalidDataException>(() => Store.RenameRetained(id, "  "));
        Assert.Throws<InvalidDataException>(() => Store.RenameRetained(id, new string('A', 121)));
    }

    private static ConversationUpsertRequest Request(string json) => new() { Title = "Fixture", DocumentJson = json };
    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _root.Delete(recursive: true); }
}
