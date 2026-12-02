using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ConversationMediaReferenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-conversation-ref-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Reopened_database_preserves_distinct_ordered_refs_after_a_document_update()
    {
        var store = new ConversationStore(_root);
        Guid conversation = Guid.NewGuid(), device = Guid.NewGuid(), first = Guid.NewGuid(), latest = Guid.NewGuid();
        Save(store, conversation);
        Assert.Equal(ConversationMediaAttachResult.Attached, store.AddMediaReference(conversation, device, first));
        Assert.Equal(ConversationMediaAttachResult.Attached, store.AddMediaReference(conversation, device, latest));
        Assert.Equal(ConversationMediaAttachResult.AlreadyAttached, store.AddMediaReference(conversation, device, first));
        Save(store, conversation);

        var reopened = new ConversationStore(_root);
        Assert.Equal(new[] { latest, first }, reopened.ListMediaReferences(conversation, device));
        Assert.Empty(reopened.ListMediaReferences(conversation, Guid.NewGuid()));
        Assert.Empty(reopened.ListMediaReferences(Guid.NewGuid(), device));
    }

    [Fact]
    public void Delete_removes_all_refs_without_allowing_orphans_or_resurrection()
    {
        var store = new ConversationStore(_root);
        Guid conversation = Guid.NewGuid(), firstDevice = Guid.NewGuid(), secondDevice = Guid.NewGuid(), job = Guid.NewGuid();
        Assert.Equal(ConversationMediaAttachResult.ConversationMissing, store.AddMediaReference(conversation, firstDevice, job));
        Save(store, conversation);
        Assert.Equal(ConversationMediaAttachResult.Attached, store.AddMediaReference(conversation, firstDevice, job));
        Assert.Equal(ConversationMediaAttachResult.Attached, store.AddMediaReference(conversation, secondDevice, job));
        Assert.True(store.Delete(conversation.ToString("D")));
        Save(store, conversation);
        Assert.Empty(store.ListMediaReferences(conversation, firstDevice));
        Assert.Empty(store.ListMediaReferences(conversation, secondDevice));
    }

    [Fact]
    public void Cap_is_explicit_and_never_evicts_the_previous_reference()
    {
        var store = new ConversationStore(_root);
        Guid conversation = Guid.NewGuid(), device = Guid.NewGuid();
        Save(store, conversation);
        var ids = Enumerable.Range(0, ConversationStore.MaximumMediaReferencesPerDeviceConversation).Select(_ => Guid.NewGuid()).ToArray();
        foreach (Guid id in ids)
            Assert.Equal(ConversationMediaAttachResult.Attached, store.AddMediaReference(conversation, device, id));
        Assert.Equal(ConversationMediaAttachResult.AlreadyAttached, store.AddMediaReference(conversation, device, ids[0]));
        Assert.Equal(ConversationMediaAttachResult.LimitReached, store.AddMediaReference(conversation, device, Guid.NewGuid()));
        Assert.Equal(ids.Reverse(), store.ListMediaReferences(conversation, device));
    }

    [Fact]
    public void Legacy_database_without_reference_table_is_migrated_without_losing_conversations()
    {
        Directory.CreateDirectory(_root);
        using (var connection = new SqliteConnection($"Data Source={Path.Combine(_root, "conversations.db")}"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = @"CREATE TABLE conversations (
id TEXT PRIMARY KEY, title TEXT NOT NULL, created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL, document_json TEXT NOT NULL);";
            command.ExecuteNonQuery();
            command.CommandText = "INSERT INTO conversations VALUES($id, 'Existing', '2026-12-01T10:00:00Z', '2026-12-01T10:00:00Z', '{}');";
            Guid existing = Guid.NewGuid();
            command.Parameters.AddWithValue("$id", existing.ToString("D"));
            command.ExecuteNonQuery();
            var store = new ConversationStore(_root);
            Assert.Equal("Existing", store.Get(existing.ToString("D"))!.Title);
            Assert.Equal(ConversationMediaAttachResult.Attached, store.AddMediaReference(existing, Guid.NewGuid(), Guid.NewGuid()));
        }
    }

    [Fact]
    public void Accepted_job_is_bound_to_the_authenticated_pairing_without_echoing_payload()
    {
        var store = new ConversationStore(_root);
        Guid conversation = Guid.NewGuid(), device = Guid.NewGuid(), job = Guid.NewGuid();
        Save(store, conversation);
        var context = new DefaultHttpContext();
        context.Items["PaRuXOwner"] = "device:" + device.ToString("N");
        int accepted = 0;
        IResult response = ConversationMediaEndpoints.AcceptJob(context, new MediaJobRequest
        {
            ConversationId = conversation.ToString("D"),
        }, store, () => { accepted++; return new MediaJobStatus { Id = job.ToString("N") }; });
        Assert.Equal(1, accepted);
        Assert.Equal(StatusCodes.Status202Accepted, Assert.IsAssignableFrom<IStatusCodeHttpResult>(response).StatusCode);
        Assert.Equal("attached", Assert.IsType<MediaJobStatus>(Assert.IsAssignableFrom<IValueHttpResult>(response).Value).ConversationLink);

        IResult visible = ConversationMediaEndpoints.List(conversation, context, store);
        Assert.Equal(new[] { job.ToString("N") }, Assert.IsType<string[]>(Assert.IsAssignableFrom<IValueHttpResult>(visible).Value));
        context.Items["PaRuXOwner"] = "device:" + Guid.NewGuid().ToString("N");
        IResult separate = ConversationMediaEndpoints.List(conversation, context, store);
        Assert.Empty(Assert.IsType<string[]>(Assert.IsAssignableFrom<IValueHttpResult>(separate).Value));
    }

    [Fact]
    public void Explicit_media_only_admission_creates_a_metadata_only_history_entry()
    {
        Guid conversation = Guid.NewGuid(), device = Guid.NewGuid(), job = Guid.NewGuid();
        var store = new ConversationStore(_root);
        var context = new DefaultHttpContext();
        context.Items["PaRuXOwner"] = "device:" + device.ToString("N");
        IResult result = ConversationMediaEndpoints.AcceptJob(context, new MediaJobRequest
        {
            ConversationId = conversation.ToString("D"),
            CreateMediaConversationAnchor = true,
            Prompt = "sample draft not to be saved as a message",
        }, store, () => new MediaJobStatus { Id = job.ToString("N") });
        Assert.Equal("attached", Assert.IsType<MediaJobStatus>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value).ConversationLink);

        var reopened = new ConversationStore(_root);
        Assert.Equal(new[] { job }, reopened.ListMediaReferences(conversation, device));
        var stored = Assert.Single(reopened.List());
        Assert.Equal("Media", stored.Title);
        var body = reopened.Get(conversation.ToString("D"))!.DocumentJson;
        using var normalized = System.Text.Json.JsonDocument.Parse(body);
        Assert.Equal(conversation.ToString("D"), normalized.RootElement.GetProperty("Id").GetString());
        Assert.Equal(0, normalized.RootElement.GetProperty("Messages").GetArrayLength());
        Assert.DoesNotContain("sample draft", body, StringComparison.Ordinal);

        Save(reopened, conversation);
        Assert.Equal(ConversationMediaAttachResult.Attached,
            reopened.AddMediaReference(conversation, device, Guid.NewGuid(), createAnchor: true));
        Assert.Equal("Test conversation", reopened.Get(conversation.ToString("D"))!.Title);
    }

    [Fact]
    public void Rejected_or_malformed_media_request_leaves_no_empty_history_entry()
    {
        var store = new ConversationStore(_root);
        var context = new DefaultHttpContext();
        context.Items["PaRuXOwner"] = "device:" + Guid.NewGuid().ToString("N");
        var request = new MediaJobRequest { CreateMediaConversationAnchor = true };
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
            ConversationMediaEndpoints.AcceptJob(context, request, store, () => throw new InvalidOperationException())).StatusCode);
        request.ConversationId = Guid.NewGuid().ToString("D");
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(
            ConversationMediaEndpoints.AcceptJob(context, request, store, () => throw new InvalidDataException("fixture rejected"))).StatusCode);
        Assert.Empty(store.List());
    }

    [Fact]
    public void Legacy_admission_does_not_open_history_or_add_link_metadata()
    {
        var store = new ConversationStore(_root);
        var context = new DefaultHttpContext();
        context.Items["PaRuXOwner"] = "desktop";
        var receipt = new MediaJobStatus { Id = Guid.NewGuid().ToString("N") };
        IResult result = ConversationMediaEndpoints.AcceptJob(context, new MediaJobRequest(), store, () => receipt);
        Assert.Equal(StatusCodes.Status202Accepted, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Same(receipt, Assert.IsAssignableFrom<IValueHttpResult>(result).Value);
        Assert.Null(receipt.ConversationLink);
        Assert.False(Directory.Exists(_root));
    }

    [Fact]
    public void Invalid_or_non_pairing_explicit_link_is_refused_before_queueing()
    {
        var store = new ConversationStore(_root);
        var context = new DefaultHttpContext();
        context.Items["PaRuXOwner"] = "desktop";
        var request = new MediaJobRequest { ConversationId = Guid.NewGuid().ToString("D") };
        MediaJobStatus Unexpected() => throw new InvalidOperationException("Request should not reach the queue.");
        IResult denied = ConversationMediaEndpoints.AcceptJob(context, request, store, Unexpected);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsAssignableFrom<IStatusCodeHttpResult>(denied).StatusCode);
        context.Items["PaRuXOwner"] = "device:" + Guid.NewGuid().ToString("N");
        request.ConversationId = "not-a-conversation-uuid";
        IResult malformed = ConversationMediaEndpoints.AcceptJob(context, request, store, Unexpected);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(malformed).StatusCode);
    }

    [Fact]
    public void History_failure_does_not_change_successful_queue_admission()
    {
        Directory.CreateDirectory(_root);
        string unavailable = Path.Combine(_root, "not-directory");
        File.WriteAllText(unavailable, "fixture");
        var store = new ConversationStore(unavailable);
        var context = new DefaultHttpContext();
        context.Items["PaRuXOwner"] = "device:" + Guid.NewGuid().ToString("N");
        int accepted = 0;
        IResult result = ConversationMediaEndpoints.AcceptJob(context, new MediaJobRequest
        {
            ConversationId = Guid.NewGuid().ToString("D"),
        }, store, () => { accepted++; return new MediaJobStatus { Id = Guid.NewGuid().ToString("N") }; });
        Assert.Equal(1, accepted);
        Assert.Equal(StatusCodes.Status202Accepted, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Equal("unconfirmed", Assert.IsType<MediaJobStatus>(Assert.IsAssignableFrom<IValueHttpResult>(result).Value).ConversationLink);
    }

    [Fact]
    public void History_reference_list_is_read_only_for_a_well_formed_conversation_key()
    {
        string route = $"/api/v2/mobile/conversations/{Guid.NewGuid():D}/media-refs";
        Assert.True(PairedDeviceEndpointPolicy.IsAllowed("GET", route));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("POST", route));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("GET", "/api/v2/mobile/conversations/invalid/media-refs"));
        Assert.False(PrincipalRoleStore.AllowsCorporate(PrincipalRoles.Viewer, "GET", route));
    }

    public void Dispose()
    {
        // Release only this fixture's database pool before removing its directory.
        using (var source = new SqliteConnection($"Data Source={Path.Combine(_root, "conversations.db")};Mode=ReadWriteCreate;Cache=Shared"))
            SqliteConnection.ClearPool(source);
        using (var legacy = new SqliteConnection($"Data Source={Path.Combine(_root, "conversations.db")}"))
            SqliteConnection.ClearPool(legacy);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static void Save(ConversationStore store, Guid conversation) =>
        store.Save(conversation.ToString("D"), new ConversationUpsertRequest { Title = "Test conversation", DocumentJson = "{}" });
}
