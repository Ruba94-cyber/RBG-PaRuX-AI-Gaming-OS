using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RetainedConversationWriteEndpointTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-retained-append-http-");
    private ConversationStore Store => new(_root.FullName);
    private const string PathPrefix = "/api/v1/conversations/";
    private const string Id = "ordinary-a";
    private const string Rich = """{"Id":"ordinary-a","IsIncognito":false,"Title":"Desktop","Branches":[{"note":"keep"}],"Messages":[{"Role":"user","Content":"previous","MessageId":"one","Attachments":[{"Id":"A","Path":"fixture"}],"ComicStory":{"Revision":11}}],"Extension":{"Future":true}}""";

    private async Task<WebApplication> StartAsync(bool legacy = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(Store);
        var app = builder.Build();
        if (!legacy)
        {
            app.MapGet(PathPrefix + "{id}", RetainedConversationWriteEndpoint.Read);
            app.MapPut(PathPrefix + "{id}", RetainedConversationWriteEndpoint.Write);
        }
        else
        {
            app.MapPut(PathPrefix + "{id}", (string id, ConversationUpsertRequest request, ConversationStore store) =>
            {
                try { return Microsoft.AspNetCore.Http.Results.Ok(store.Save(id, request)); }
                catch (InvalidDataException) { return Microsoft.AspNetCore.Http.Results.BadRequest(); }
            });
        }
        await app.StartAsync();
        return app;
    }

    private static string Pin(string json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
    private static object Append(string source = Rich, string mode = "retained-text-v1", string id = Id) =>
        new { mode, observedId = id, expectedDocumentSha256 = Pin(source), userText = "phone café", assistantText = "answer ✓" };
    private void Save(string id = Id, string json = Rich) =>
        Store.Save(id, new ConversationUpsertRequest { Title = "Desktop", DocumentJson = json });

    [Fact]
    public async Task Negotiated_append_preserves_opaque_desktop_content_and_a_competing_append_cannot_replay()
    {
        Save();
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var get = await client.GetAsync(PathPrefix + Id);
        Assert.Equal("retained-text-v1", Assert.Single(get.Headers.GetValues("X-PaRuX-Retained-History-Write")));
        Assert.True(get.Headers.CacheControl!.NoStore);
        var read = (await get.Content.ReadFromJsonAsync<ConversationDocument>())!;
        Assert.Equal(Rich, read.DocumentJson);

        HttpResponseMessage[] results = await Task.WhenAll(
            client.PutAsJsonAsync(PathPrefix + Id, Append()),
            client.PutAsJsonAsync(PathPrefix + Id, Append()));
        try
        {
            var accepted = Assert.Single(results, response => response.StatusCode == HttpStatusCode.OK);
            Assert.Single(results, response => response.StatusCode == HttpStatusCode.Conflict);
            var receipt = await accepted.Content.ReadFromJsonAsync<RetainedConversationAppendReceipt>();
            var saved = Store.Get(Id)!;
            Assert.Equal(Pin(saved.DocumentJson), receipt!.DocumentSha256);
            Assert.Equal(Id, receipt.Id);
            Assert.Equal("retained-text-v1", receipt.Mode);
            Assert.Equal("Desktop", saved.Title);
            Assert.Equal(read.CreatedUtc, saved.CreatedUtc);
            var actual = JsonNode.Parse(saved.DocumentJson)!.AsObject();
            var messages = actual["Messages"]!.AsArray();
            Assert.Equal(3, messages.Count);
            Assert.Equal("phone café", (string?)messages[1]!["Content"]);
            Assert.Equal("answer ✓", (string?)messages[2]!["Content"]);
            messages.RemoveAt(2);
            messages.RemoveAt(1);
            actual.Remove("UpdatedUtc");
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(Rich), actual));
        }
        finally { foreach (var response in results) response.Dispose(); }
    }

    [Fact]
    public async Task Newer_desktop_write_wrong_identity_and_unknown_or_mixed_modes_make_no_change()
    {
        Save();
        Save("ordinary-b"); // Identical bytes under a different store key are not an identity witness.
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        string newer = Rich.Replace("previous", "newer desktop revision", StringComparison.Ordinal);
        Save(json: newer);
        using var race = await client.PutAsJsonAsync(PathPrefix + Id, Append());
        using var another = await client.PutAsJsonAsync(PathPrefix + "ordinary-b", Append(id: "ordinary-b"));
        using var wrong = await client.PutAsJsonAsync(PathPrefix + Id, Append(newer, id: "ordinary-b"));
        using var unsupported = await client.PutAsJsonAsync(PathPrefix + Id, Append(newer, mode: "retained-text-v2"));
        using var mixed = await client.PutAsJsonAsync(PathPrefix + Id, new
        {
            mode = "retained-text-v1", observedId = Id, expectedDocumentSha256 = Pin(newer),
            userText = "phone", assistantText = "answer", documentJson = """{"Id":"ordinary-a"}"""
        });
        Assert.Equal(HttpStatusCode.Conflict, race.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, another.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, mixed.StatusCode);
        Assert.Equal(newer, Store.Get(Id)!.DocumentJson);
        Assert.Equal(Rich, Store.Get("ordinary-b")!.DocumentJson);
    }

    [Fact]
    public async Task Legacy_core_refuses_append_shape_and_legacy_creation_still_works_on_new_core()
    {
        Save();
        await using (var app = await StartAsync(legacy: true))
        {
            using var client = app.GetTestClient();
            using var rejected = await client.PutAsJsonAsync(PathPrefix + Id, Append());
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Equal(Rich, Store.Get(Id)!.DocumentJson);
        }
        await using var next = await StartAsync();
        using var newClient = next.GetTestClient();
        using var created = await newClient.PutAsJsonAsync(PathPrefix + "ordinary-new",
            new ConversationUpsertRequest { Title = "Phone", DocumentJson = """{"Id":"ordinary-new","Messages":[]}""" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Equal("retained-text-v1", Assert.Single(created.Headers.GetValues("X-PaRuX-Retained-History-Write")));
        Assert.Equal("Phone", Store.Get("ordinary-new")!.Title);
    }

    [Fact]
    public async Task An_exact_append_remains_newer_than_an_existing_ahead_of_clock_revision()
    {
        DateTime prior = DateTime.UtcNow.AddMinutes(2);
        Store.Save(Id, new ConversationUpsertRequest { Title = "Desktop", DocumentJson = Rich, UpdatedUtc = prior });
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var accepted = await client.PutAsJsonAsync(PathPrefix + Id, Append());
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var saved = Store.Get(Id)!;
        Assert.Equal(prior.AddTicks(1), saved.UpdatedUtc);
        Assert.Equal(saved.UpdatedUtc, DateTime.Parse((string?)JsonNode.Parse(saved.DocumentJson)!["UpdatedUtc"] ?? "").ToUniversalTime());
    }

    [Fact]
    public async Task Private_and_missing_documents_have_no_capability_and_are_not_modified_or_created()
    {
        Save();
        string hidden = Rich.Replace("IsIncognito\":false", "IsIncognito\":true", StringComparison.Ordinal);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = System.IO.Path.Combine(_root.FullName, "conversations.db"), Pooling = false
        }.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE conversations SET document_json=$json WHERE id=$id;";
        command.Parameters.AddWithValue("$id", Id);
        command.Parameters.AddWithValue("$json", hidden);
        Assert.Equal(1, command.ExecuteNonQuery());
        await using var app = await StartAsync();
        using var client = app.GetTestClient();
        using var hiddenRead = await client.GetAsync(PathPrefix + Id);
        using var hiddenWrite = await client.PutAsJsonAsync(PathPrefix + Id, Append(hidden));
        using var missing = await client.PutAsJsonAsync(PathPrefix + "absent", Append(id: "absent"));
        Assert.Equal(HttpStatusCode.NotFound, hiddenRead.StatusCode);
        Assert.False(hiddenRead.Headers.Contains("X-PaRuX-Retained-History-Write"));
        Assert.Equal(HttpStatusCode.Conflict, hiddenWrite.StatusCode);
        Assert.Equal(hiddenWrite.StatusCode, missing.StatusCode);
        Assert.False(Store.ContainsStoredId("absent"));
        command.CommandText = "SELECT document_json FROM conversations WHERE id=$id;";
        command.Parameters.RemoveAt("$json");
        Assert.Equal(hidden, command.ExecuteScalar());
    }

    public void Dispose()
    {
        SqlitePoolIsolation.ClearDatabasePools(System.IO.Path.Combine(_root.FullName, "conversations.db"));
        _root.Delete(recursive: true);
    }
}
