using Microsoft.Data.Sqlite;
using PaRuX.Models;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalChatComputerUseArchiveTests
{
    [Fact]
    public void LocalArchiveUsesTheExactConversationAndMessagePairAndCannotOverwrite()
    {
        using SqliteConnection connection = Open();
        string message = Guid.NewGuid().ToString("N");
        string owner = AddConversation(connection, message), other = AddConversation(connection, message);
        var first = new LocalChatComputerUseOutcome(Guid.NewGuid(), """{"scope":"synthetic"}""");
        var duplicate = new LocalChatComputerUseOutcome(Guid.NewGuid(), """{"scope":"other"}""");
        Assert.True(LocalChatComputerUseArchive.TryRecord(connection, null, owner, message, first));
        Assert.False(LocalChatComputerUseArchive.TryRecord(connection, null, owner, message, duplicate));
        Assert.False(LocalChatComputerUseArchive.TryRecord(connection, null, owner, Guid.NewGuid().ToString("N"), duplicate));
        Assert.Equal(first, LocalChatComputerUseArchive.Read(connection, owner, message));
        Assert.Null(LocalChatComputerUseArchive.Read(connection, other, message));
        Assert.Null(LocalChatComputerUseArchive.Read(connection, owner, Guid.NewGuid().ToString("N")));
        Assert.False(LocalChatComputerUseArchive.TryRecord(connection, null, Guid.NewGuid().ToString("N"), message, duplicate));
    }

    [Fact]
    public void LocalArchiveDeletesTransactionallyAndDoesNotMutateSyncedDocument()
    {
        using SqliteConnection connection = Open();
        string message = Guid.NewGuid().ToString("N");
        string owner = AddConversation(connection, message);
        var receipt = new LocalChatComputerUseOutcome(Guid.NewGuid(), """{"proof":"local-only"}""");
        Assert.True(LocalChatComputerUseArchive.TryRecord(connection, null, owner, message, receipt));

        using (SqliteCommand doc = connection.CreateCommand())
        {
            doc.CommandText = "SELECT document_json FROM conversations WHERE id=$id;";
            doc.Parameters.AddWithValue("$id", owner);
            Assert.Equal(MessageDocument(message), doc.ExecuteScalar());
        }

        using (SqliteTransaction transaction = connection.BeginTransaction())
        {
            LocalChatComputerUseArchive.DeleteConversation(connection, transaction, owner);
            transaction.Rollback();
        }
        Assert.Equal(receipt, LocalChatComputerUseArchive.Read(connection, owner, message));

        using (SqliteTransaction transaction = connection.BeginTransaction())
        {
            LocalChatComputerUseArchive.DeleteConversation(connection, transaction, owner);
            transaction.Commit();
        }
        Assert.Null(LocalChatComputerUseArchive.Read(connection, owner, message));
    }

    [Fact]
    public void NoncanonicalScopeOrUnboundedOutcomeCannotReachTheArchive()
    {
        using SqliteConnection connection = Open();
        string message = Guid.NewGuid().ToString("N");
        string owner = AddConversation(connection, message);
        Assert.Null(ChatComputerUseReceipt.BoundTaskId("unbound", message));
        string scope = Assert.IsType<string>(ChatComputerUseReceipt.BoundTaskId(owner, message));
        Assert.Matches("^[a-f0-9]{32}$", scope);
        Assert.NotEqual(scope, ChatComputerUseReceipt.BoundTaskId(message, owner));
        Assert.NotEqual(scope, ChatComputerUseReceipt.BoundTaskId(owner, Guid.NewGuid().ToString("N")));
        Assert.False(LocalChatComputerUseArchive.TryRecord(connection, null, owner, message, new(Guid.Empty, "{}")));
        Assert.False(LocalChatComputerUseArchive.TryRecord(connection, null, owner, message,
            new(Guid.NewGuid(), new string('x', LocalChatComputerUseArchive.MaximumResultChars + 1))));
        Assert.Null(LocalChatComputerUseArchive.Read(connection, owner, message));
    }

    private static SqliteConnection Open()
    {
        var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE conversations(id TEXT PRIMARY KEY,document_json TEXT NOT NULL);";
        command.ExecuteNonQuery();
        LocalChatComputerUseArchive.EnsureSchema(connection);
        return connection;
    }

    [Fact]
    public void NormalChatSerializationDoesNotIncludeTheDeviceLocalReceipt()
    {
        var message = new ChatMessage { Role = "assistant", Content = "synthetic",
            LocalComputerUseReceipt = new(Guid.NewGuid(), "should-not-leave-this-device") };
        Assert.DoesNotContain("should-not-leave-this-device", JsonSerializer.Serialize(message), StringComparison.Ordinal);
    }

    [Fact]
    public void EphemeralSignatureCannotFollowEditedContentAnotherChatOrAnotherAttempt()
    {
        string owner = Guid.NewGuid().ToString("N"), message = Guid.NewGuid().ToString("N");
        Guid attempt = Guid.NewGuid();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var receipt = new ComputerUseGuiRunTrace().Build(false, false, false, false, false, false, 0, 0);
        string scope = ChatComputerUseReceipt.BoundCompletedReplyId(owner, message, "original result")!;
        var signed = Assert.IsType<ComputerUseReceiptAttestation>(
            ComputerUseRunAttestation.Sign(signer, scope, attempt, now, receipt));
        string json = ChatComputerUseReceipt.Serialize(receipt, new(signed, null));
        Assert.True(ComputerUseRunAttestation.Verify(signer, scope, json, now, out _, attempt));
        Assert.False(ComputerUseRunAttestation.Verify(signer,
            ChatComputerUseReceipt.BoundCompletedReplyId(owner, message, "edited result")!, json, now, out _, attempt));
        Assert.False(ComputerUseRunAttestation.Verify(signer,
            ChatComputerUseReceipt.BoundCompletedReplyId(Guid.NewGuid().ToString("N"), message, "original result")!,
            json, now, out _, attempt));
        Assert.False(ComputerUseRunAttestation.Verify(signer, scope, json, now, out _, Guid.NewGuid()));
        Assert.Null(ChatComputerUseReceipt.BoundCompletedReplyId(owner, message, "\ud800"));
    }

    [Theory]
    [InlineData("missing", "no dispatch signatures recorded")]
    [InlineData("null", "no dispatch signatures recorded")]
    [InlineData("empty", "dispatch signatures unverified")]
    [InlineData("object", "dispatch signatures unverified")]
    [InlineData("wrong count", "dispatch signatures unverified")]
    [InlineData("wrong signature", "dispatch signatures unverified")]
    [InlineData("exact", "local dispatch signatures verified: 1")]
    public void LocalChatSeparatesVerifiedRunSummaryFromDispatchSignatures(string shape, string expected)
    {
        string owner = Guid.NewGuid().ToString("N");
        var reply = new ChatMessage { Role = "assistant", Content = "synthetic", MessageId = Guid.NewGuid().ToString("N") };
        string scope = ChatComputerUseReceipt.BoundCompletedReplyId(owner, reply.MessageId, reply.Content)!;
        Guid attempt = Guid.NewGuid();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var receipt = ComputerUseGuiRunTrace.LocalLaunchDispatch(returnedHandle: true);
        var run = Assert.IsType<ComputerUseReceiptAttestation>(
            ComputerUseRunAttestation.Sign(signer, scope, attempt, now, receipt));
        var actions = Assert.IsType<ComputerUseActionAttestation[]>(
            ComputerUseRunAttestation.SignActions(signer, scope, run, receipt));
        var result = JsonNode.Parse(ChatComputerUseReceipt.Serialize(receipt, new(run, actions)))!.AsObject();
        switch (shape)
        {
            case "missing": result.Remove("guiActionAttestations"); break;
            case "null": result["guiActionAttestations"] = null; break;
            case "empty": result["guiActionAttestations"] = new JsonArray(); break;
            case "object": result["guiActionAttestations"] = new JsonObject(); break;
            case "wrong count":
                var array = result["guiActionAttestations"]!.AsArray();
                array.Add(array[0]!.DeepClone());
                break;
            case "wrong signature": result["guiActionAttestations"]![0]!["signature"] = new string('A', 88); break;
        }
        var outcome = new LocalChatComputerUseOutcome(attempt, result.ToJsonString());

        string? line = ChatComputerUseReceipt.BuildLine(owner, reply, outcome,
            (task, id, json) => ComputerUseRunAttestation.Verify(signer, task, json, now, out _, id),
            (task, id, json) => ComputerUseRunAttestation.VerifyActions(signer, task, json, now, id));
        Assert.Equal("Local launch returned a process handle; app effect was not verified · local run summary signature verified · " + expected, line);

        Assert.Equal("Local Computer Use receipt could not be verified",
            ChatComputerUseReceipt.BuildLine(owner, reply, outcome with { AttemptId = Guid.NewGuid() },
                (task, id, json) => ComputerUseRunAttestation.Verify(signer, task, json, now, out _, id),
                (_, _, _) => throw new InvalidOperationException("Dispatch verification ran without a verified summary.")));
    }

    [Fact]
    public void IncognitoAgentResultNeverRequestsReceiptOrSigning()
    {
        var owner = new Conversation { IsIncognito = true };
        var reply = new ChatMessage { Role = "assistant", MessageId = Guid.NewGuid().ToString("N") };
        Assert.Null(ChatComputerUseReceipt.Capture(owner, reply,
            _ => throw new InvalidOperationException("Incognito receipt callback ran."), () => false));
    }

    private static string MessageDocument(string messageId) => JsonSerializer.Serialize(new
    {
        Messages = new[] { new { MessageId = messageId, Role = "assistant", IsStreaming = false } }
    });

    private static string AddConversation(SqliteConnection connection, string messageId)
    {
        string id = Guid.NewGuid().ToString("N");
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO conversations VALUES($id,$document);";
        command.Parameters.AddWithValue("$document", MessageDocument(messageId));
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
        return id;
    }
}
