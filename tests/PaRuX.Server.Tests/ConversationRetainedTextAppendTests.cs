using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ConversationRetainedTextAppendTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-shared-append-fixture-");
    private ConversationStore Store => new(_root.FullName);
    private static string Pin(string json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Appending_changes_only_timestamp_and_new_messages_in_exact_retained_row(bool hadMessages)
    {
        Guid conversation = Guid.NewGuid(), device = Guid.NewGuid(), job = Guid.NewGuid();
        var id = conversation.ToString("D");
        const string prefix = """{"Title":"Fixture","IsIncognito":false,"IsFavorite":true,"CodingRunPermissionMode":"ask","Branches":[{"Previous":1}],"Unknown":{"Future":42}""";
        string json = prefix + (hadMessages ?
            ""","Messages":[{"Role":"assistant","Content":"older à","ComicStory":{"Revision":9},"Attachments":[{"Id":"test","Digest":"synthetic"}]}]}"""
            : "}");
        var saved = Store.Save(id, Request(json));
        Assert.Equal(ConversationMediaAttachResult.Attached, Store.AddMediaReference(conversation, device, job));

        string? receipt = Store.AppendRetainedTextTurn(id, Pin(saved.DocumentJson), "question Ω", "answer ✓");
        var observed = Store.Get(id)!;
        Assert.Equal(Pin(observed.DocumentJson), receipt);
        Assert.Equal(saved.Title, observed.Title);
        Assert.Equal(saved.CreatedUtc, observed.CreatedUtc);
        Assert.Equal(job, Assert.Single(Store.ListMediaReferences(conversation, device)));
        var actual = JsonNode.Parse(observed.DocumentJson)!.AsObject();
        var messages = actual["Messages"]!.AsArray();
        Assert.Equal(hadMessages ? 3 : 2, messages.Count);
        Assert.Equal("assistant", (string?)messages[^1]!["Role"]);
        Assert.Equal("answer ✓", (string?)messages[^1]!["Content"]);
        Assert.Equal("user", (string?)messages[^2]!["Role"]);
        Assert.Equal("question Ω", (string?)messages[^2]!["Content"]);
        Assert.True(Guid.TryParseExact((string?)messages[^2]!["MessageId"], "N", out _));
        Assert.NotEqual((string?)messages[^2]!["MessageId"], (string?)messages[^1]!["MessageId"]);
        Assert.True(actual.Remove("UpdatedUtc"));
        messages.RemoveAt(messages.Count - 1);
        messages.RemoveAt(messages.Count - 1);
        if (!hadMessages) Assert.True(actual.Remove("Messages"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(json), actual));
    }

    [Fact]
    public void A_title_or_transcript_change_rejects_stale_appends_and_retry_after_success_is_not_duplicated()
    {
        string id = Guid.NewGuid().ToString("D");
        Store.Save(id, Request("""{"Title":"A","Messages":[]}"""));
        string first = Pin(Store.Get(id)!.DocumentJson);
        Assert.True(Store.RenameRetained(id, "B"));
        Assert.Null(Store.AppendRetainedTextTurn(id, first, "first", "answer"));
        string second = Pin(Store.Get(id)!.DocumentJson);
        string? accepted = Store.AppendRetainedTextTurn(id, second, "from another client", "answer");
        Assert.NotNull(accepted);
        Assert.Null(Store.AppendRetainedTextTurn(id, second, "stale", "should not appear"));
        Assert.NotNull(Store.AppendRetainedTextTurn(id, accepted, "next", "safe"));
        Assert.DoesNotContain("should not appear", Store.Get(id)!.DocumentJson, StringComparison.Ordinal);
        Assert.Equal(4, JsonNode.Parse(Store.Get(id)!.DocumentJson)!["Messages"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("""{"messages":[]}""")]
    [InlineData("""{"Messages":[],"Messages":[]}""")]
    [InlineData("""{"Messages":{}}""")]
    [InlineData("""{"UpdatedUtc":true}""")]
    [InlineData("""{"updatedUtc":"alias"}""")]
    public void Stored_shapes_that_cannot_be_extended_unambiguously_are_unchanged(string json)
    {
        string id = Guid.NewGuid().ToString("D");
        Store.Save(id, Request(json));
        Assert.Null(Store.AppendRetainedTextTurn(id, Pin(json), "question", "answer"));
        Assert.Equal(json, Store.Get(id)!.DocumentJson);
    }

    [Fact]
    public void Missing_hidden_or_retired_rows_cannot_be_created_or_extended()
    {
        string id = Guid.NewGuid().ToString("D");
        const string ordinary = """{"Messages":[]}""";
        const string hidden = """{"IsIncognito":true,"Messages":[]}""";
        Assert.Null(Store.AppendRetainedTextTurn(id, Pin(ordinary), "question", "answer"));
        Store.Save(id, Request(ordinary));
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root.FullName, "conversations.db"), Pooling = false
        }.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE conversations SET document_json=$json WHERE id=$id;";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$json", hidden);
        Assert.Equal(1, command.ExecuteNonQuery());
        Assert.Null(Store.AppendRetainedTextTurn(id, Pin(hidden), "question", "answer"));
        Assert.Null(Store.Get(id));
        command.CommandText = "SELECT document_json FROM conversations WHERE id=$id;";
        Assert.Equal(hidden, command.ExecuteScalar());
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Incomplete_or_invalid_pairs_never_commit(string text)
    {
        const string json = """{"Messages":[]}""";
        string id = Guid.NewGuid().ToString("D");
        Store.Save(id, Request(json));
        Assert.Null(Store.AppendRetainedTextTurn(id, Pin(json), text, "answer"));
        Assert.Null(Store.AppendRetainedTextTurn(id, Pin(json), "question", text));
        Assert.Equal(json, Store.Get(id)!.DocumentJson);
    }

    [Fact]
    public void Ill_formed_unicode_and_overlength_turns_never_commit()
    {
        const string json = """{"Messages":[]}""";
        string id = Guid.NewGuid().ToString("D");
        Store.Save(id, Request(json));
        Assert.Null(Store.AppendRetainedTextTurn(id, Pin(json), new string((char)0xD800, 1), "answer"));
        Assert.Null(Store.AppendRetainedTextTurn(id, Pin(json), "question", new string('é', 16_385)));
        Assert.Equal(json, Store.Get(id)!.DocumentJson);
    }

    [Fact]
    public void Escaped_existing_fields_cannot_produce_duplicate_message_or_timestamp_keys()
    {
        const string json = """{"\u004dessages":[],"\u0055pdatedUtc":"previous"}""";
        string id = Guid.NewGuid().ToString("D");
        Store.Save(id, Request(json));
        string? receipt = Store.AppendRetainedTextTurn(id, Pin(json), "question", "answer");
        string observed = Store.Get(id)!.DocumentJson;
        if (receipt is null) Assert.Equal(json, observed);
        else
        {
            using var parsed = JsonDocument.Parse(observed);
            Assert.Equal(2, parsed.RootElement.EnumerateObject().Count());
            Assert.Equal(2, parsed.RootElement.GetProperty("Messages").GetArrayLength());
        }
    }

    private static ConversationUpsertRequest Request(string json) => new() { Title = "Fixture", DocumentJson = json };
    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); _root.Delete(recursive: true); }
}
