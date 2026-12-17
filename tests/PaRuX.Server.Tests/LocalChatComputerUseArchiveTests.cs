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
    private const string FixtureText = "synthetic reply";

    [Fact]
    public void LocalArchiveUsesTheExactConversationAndMessagePairAndCannotOverwrite()
    {
        using SqliteConnection connection = Open();
        string message = Guid.NewGuid().ToString("N");
        string owner = AddConversation(connection, message), other = AddConversation(connection, message);
        var first = Outcome(owner, message, FixtureText, """{"scope":"synthetic"}""");
        var duplicate = Outcome(owner, message, FixtureText, """{"scope":"other"}""");
        Assert.True(LocalChatComputerUseArchive.TryRecord(connection, null, owner, message, FixtureText, first));
        Assert.False(LocalChatComputerUseArchive.TryRecord(connection, null, owner, message, FixtureText, duplicate));
        Assert.False(LocalChatComputerUseArchive.TryRecord(connection, null, owner, Guid.NewGuid().ToString("N"), FixtureText, duplicate));
        Assert.Equal(first with { CompletedReplyScope = null }, LocalChatComputerUseArchive.Read(connection, owner, message));
        Assert.Null(LocalChatComputerUseArchive.Read(connection, other, message));
        Assert.Null(LocalChatComputerUseArchive.Read(connection, owner, Guid.NewGuid().ToString("N")));
        Assert.False(LocalChatComputerUseArchive.TryRecord(connection, null, Guid.NewGuid().ToString("N"), message, FixtureText, duplicate));
        Assert.False(LocalChatComputerUseArchive.TryRecord(connection, null, other, message, FixtureText, first));
    }

    [Fact]
    public void LocalArchiveDeletesTransactionallyAndDoesNotMutateSyncedDocument()
    {
        using SqliteConnection connection = Open();
        string message = Guid.NewGuid().ToString("N");
        string owner = AddConversation(connection, message);
        var receipt = Outcome(owner, message, FixtureText, """{"proof":"local-only"}""");
        Assert.True(LocalChatComputerUseArchive.TryRecord(connection, null, owner, message, FixtureText, receipt));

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
        Assert.Equal(receipt with { CompletedReplyScope = null }, LocalChatComputerUseArchive.Read(connection, owner, message));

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
        var outcome = Outcome(owner, message, FixtureText, "{}");
        Assert.False(LocalChatComputerUseArchive.TryRecord(connection, null, owner, message, FixtureText, outcome with { AttemptId = Guid.Empty }));
        Assert.False(LocalChatComputerUseArchive.TryRecord(connection, null, owner, message, FixtureText,
            outcome with { ResultJson = new string('x', LocalChatComputerUseArchive.MaximumResultChars + 1) }));
        Assert.False(LocalChatComputerUseArchive.TryRecord(connection, null, owner, message, FixtureText,
            outcome with { CompletedReplyScope = null }));
        Assert.Null(LocalChatComputerUseArchive.Read(connection, owner, message));
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("edited", false)]
    [InlineData("streaming", false)]
    [InlineData("different role", false)]
    [InlineData("duplicate branch", false)]
    [InlineData("wrong owner", false)]
    [InlineData("private", false)]
    public void Hydration_attaches_only_a_unique_exact_completed_reply(string variant, bool attaches)
    {
        using SqliteConnection connection = Open();
        string id = Guid.NewGuid().ToString("N"), owner = AddConversation(connection, id);
        var receipt = Outcome(owner, id, FixtureText, """{"synthetic":"not-a-signature"}""");
        Assert.True(LocalChatComputerUseArchive.TryRecord(connection, null, owner, id, FixtureText, receipt));
        var message = new ChatMessage { Role = variant == "different role" ? "user" : "assistant",
            MessageId = id, Content = variant == "edited" ? FixtureText + "!" : FixtureText,
            IsStreaming = variant == "streaming" };
        var conversation = new Conversation { Id = variant == "wrong owner" ? Guid.NewGuid().ToString("N") : owner,
            IsIncognito = variant == "private", Messages = [message] };
        if (variant == "duplicate branch")
            conversation.Branches = [new() { Messages = [new() { MessageId = id, Role = "user", Content = FixtureText }] }];
        LocalChatComputerUseArchive.Hydrate(connection, owner, conversation,
            conversation.Messages.Concat(conversation.Branches.SelectMany(b => b.Messages)));
        Assert.Equal(attaches ? receipt : null, message.LocalComputerUseReceipt);
        Assert.Equal(receipt with { CompletedReplyScope = null }, LocalChatComputerUseArchive.Read(connection, owner, id));
    }

    [Fact]
    public void Nullable_scope_migration_is_repeatable_and_preserves_legacy_without_hydrating_it()
    {
        using SqliteConnection connection = new("Data Source=:memory:;Foreign Keys=True");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE conversations(id TEXT PRIMARY KEY,document_json TEXT NOT NULL);
            CREATE TABLE local_chat_computer_use (
                conversation_id TEXT NOT NULL, message_id TEXT NOT NULL, attempt_id TEXT NOT NULL,
                result_json TEXT NOT NULL, PRIMARY KEY(conversation_id,message_id));
            """;
        command.ExecuteNonQuery();
        string id = Guid.NewGuid().ToString("N"), owner = AddConversation(connection, id);
        Guid attempt = Guid.NewGuid();
        command.CommandText = "INSERT INTO local_chat_computer_use VALUES ($owner,$id,$attempt,'{}');";
        command.Parameters.AddWithValue("$owner", owner);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$attempt", attempt.ToString("N"));
        Assert.Equal(1, command.ExecuteNonQuery());
        LocalChatComputerUseArchive.EnsureSchema(connection);
        LocalChatComputerUseArchive.EnsureSchema(connection);

        var message = new ChatMessage { Role = "assistant", MessageId = id, Content = FixtureText };
        var conversation = new Conversation { Id = owner, Messages = [message] };
        LocalChatComputerUseArchive.Hydrate(connection, owner, conversation, conversation.Messages);
        Assert.Null(message.LocalComputerUseReceipt);
        Assert.Equal(new LocalChatComputerUseOutcome(attempt, "{}"), LocalChatComputerUseArchive.Read(connection, owner, id));

        string newId = Guid.NewGuid().ToString("N"), newOwner = AddConversation(connection, newId);
        var newReceipt = Outcome(newOwner, newId, FixtureText, "{}");
        Assert.True(LocalChatComputerUseArchive.TryRecord(connection, null, newOwner, newId, FixtureText, newReceipt));
        Assert.Equal(newReceipt, LocalChatComputerUseArchive.ReadConversation(connection, newOwner)[newId]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Noncanonical_scope_storage_is_withheld_without_removing_the_receipt(bool blob)
    {
        using SqliteConnection connection = Open();
        string id = Guid.NewGuid().ToString("N"), owner = AddConversation(connection, id);
        var receipt = Outcome(owner, id, FixtureText, "{}");
        Assert.True(LocalChatComputerUseArchive.TryRecord(connection, null, owner, id, FixtureText, receipt));
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE local_chat_computer_use SET reply_scope = $scope;";
        command.Parameters.AddWithValue("$scope", blob
            ? System.Text.Encoding.ASCII.GetBytes(receipt.CompletedReplyScope!)
            : (object)new string('A', 32));
        Assert.Equal(1, command.ExecuteNonQuery());

        var reply = new ChatMessage { Role = "assistant", MessageId = id, Content = FixtureText };
        var conversation = new Conversation { Id = owner, Messages = [reply] };
        LocalChatComputerUseArchive.Hydrate(connection, owner, conversation, conversation.Messages);
        Assert.Null(reply.LocalComputerUseReceipt);
        Assert.Equal(receipt with { CompletedReplyScope = null }, LocalChatComputerUseArchive.Read(connection, owner, id));
    }

    [Fact]
    public async Task Concurrent_legacy_migrations_serialize_and_leave_one_scope_column()
    {
        string file = Path.Combine(Path.GetTempPath(), "parux-receipt-" + Guid.NewGuid().ToString("N") + ".sqlite");
        string connectionString = new SqliteConnectionStringBuilder { DataSource = file, Pooling = false,
            DefaultTimeout = 5 }.ToString();
        try
        {
            using var first = new SqliteConnection(connectionString);
            first.Open();
            using (var command = first.CreateCommand())
            {
                command.CommandText = """
                    CREATE TABLE conversations(id TEXT PRIMARY KEY,document_json TEXT NOT NULL);
                    CREATE TABLE local_chat_computer_use (
                        conversation_id TEXT NOT NULL, message_id TEXT NOT NULL, attempt_id TEXT NOT NULL,
                        result_json TEXT NOT NULL, PRIMARY KEY(conversation_id,message_id));
                    """;
                command.ExecuteNonQuery();
            }
            using var second = new SqliteConnection(connectionString);
            second.Open();
            using var start = new Barrier(2);
            Task Migrate(SqliteConnection connection) => Task.Run(() =>
            {
                if (!start.SignalAndWait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                LocalChatComputerUseArchive.EnsureSchema(connection);
            });
            await Task.WhenAll(Migrate(first), Migrate(second));

            using var count = first.CreateCommand();
            count.CommandText = "SELECT count(*) FROM pragma_table_info('local_chat_computer_use') WHERE name='reply_scope';";
            Assert.Equal(1L, count.ExecuteScalar());
        }
        finally { File.Delete(file); }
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
    [InlineData("wrong signature", "dispatch signatures require a separate check")]
    [InlineData("exact", "dispatch signatures require a separate check")]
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
        var outcome = new LocalChatComputerUseOutcome(attempt, result.ToJsonString()) { CompletedReplyScope = scope };
        var conversation = new Conversation { Id = owner, Messages = [reply] };
        reply.LocalComputerUseReceipt = outcome;
        string? line = ChatComputerUseReceipt.BuildLine(conversation, reply, outcome,
            (task, id, json) => ComputerUseRunAttestation.Verify(signer, task, json, now, out _, id));
        Assert.Equal("Local launch returned a process handle; app effect was not verified · local run summary signature verified · " + expected, line);

        reply.LocalComputerUseReceipt = outcome with { AttemptId = Guid.NewGuid() };
        Assert.Equal("Local Computer Use receipt could not be verified",
            ChatComputerUseReceipt.BuildLine(conversation, reply, reply.LocalComputerUseReceipt,
                (task, id, json) => ComputerUseRunAttestation.Verify(signer, task, json, now, out _, id)));
    }

    [Fact]
    public void IncognitoAgentResultNeverRequestsReceiptOrSigning()
    {
        var owner = new Conversation { IsIncognito = true };
        var reply = new ChatMessage { Role = "assistant", MessageId = Guid.NewGuid().ToString("N") };
        Assert.Null(ChatComputerUseReceipt.Capture(owner, reply,
            _ => throw new InvalidOperationException("Incognito receipt callback ran."), () => false));
    }

    [Theory]
    [InlineData("same Case", "same case")]
    [InlineData("same préfixe", "same préfixe")]
    [InlineData("same\0old suffix", "same\0new suffix")]
    [InlineData("same\0suffix", "same")]
    [InlineData("same", "same\0suffix")]
    public void Stale_exactly_signed_reply_never_occupies_the_current_slot(string oldText, string currentText)
    {
        using SqliteConnection connection = Open();
        string message = Guid.NewGuid().ToString("N"), owner = AddConversation(connection, message, currentText);
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var receipt = ComputerUseGuiRunTrace.LocalLaunchDispatch(returnedHandle: true);

        LocalChatComputerUseOutcome Signed(string text)
        {
            string scope = ChatComputerUseReceipt.BoundCompletedReplyId(owner, message, text)!;
            Guid attempt = Guid.NewGuid();
            var signed = Assert.IsType<ComputerUseReceiptAttestation>(
                ComputerUseRunAttestation.Sign(signer, scope, attempt, now, receipt));
            return new(attempt, ChatComputerUseReceipt.Serialize(receipt, new(signed, null))) { CompletedReplyScope = scope };
        }

        var stale = Signed(oldText);
        Assert.True(ComputerUseRunAttestation.Verify(signer, stale.CompletedReplyScope!, stale.ResultJson, now, out _, stale.AttemptId));
        Assert.False(LocalChatComputerUseArchive.TryRecord(connection, null, owner, message, currentText, stale));
        // Even an internally self-consistent, old snapshot must match the durable row at INSERT.
        Assert.False(LocalChatComputerUseArchive.TryRecord(connection, null, owner, message, oldText, stale));
        Assert.Null(LocalChatComputerUseArchive.Read(connection, owner, message));

        var current = Signed(currentText);
        Assert.True(LocalChatComputerUseArchive.TryRecord(connection, null, owner, message, currentText, current));
        Assert.False(LocalChatComputerUseArchive.TryRecord(connection, null, owner, message, currentText, Signed(currentText)));
        var saved = Assert.IsType<LocalChatComputerUseOutcome>(LocalChatComputerUseArchive.Read(connection, owner, message));
        Assert.Equal(current.AttemptId, saved.AttemptId);
        Assert.Null(saved.CompletedReplyScope);
        Assert.True(ComputerUseRunAttestation.Verify(signer, current.CompletedReplyScope!, saved.ResultJson, now, out _, saved.AttemptId));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("streaming")]
    [InlineData("incognito")]
    [InlineData("numeric-content")]
    public void Ambiguous_or_noncompleted_document_does_not_acquire_the_first_write_slot(string shape)
    {
        using SqliteConnection connection = Open();
        string message = Guid.NewGuid().ToString("N"), owner = AddConversation(connection, message);
        var candidate = Outcome(owner, message, FixtureText, "{}");
        var root = JsonNode.Parse(MessageDocument(message))!.AsObject();
        var messages = root["Messages"]!.AsArray();
        switch (shape)
        {
            case "duplicate":
                var other = messages[0]!.DeepClone();
                other["Content"] = "different";
                messages.Add(other);
                break;
            case "streaming": messages[0]!["IsStreaming"] = true; break;
            case "incognito": root["IsIncognito"] = true; break;
            case "numeric-content":
                messages[0]!["Content"] = 1;
                candidate = Outcome(owner, message, "1", "{}");
                break;
        }

        using var replace = connection.CreateCommand();
        replace.CommandText = "UPDATE conversations SET document_json=$document WHERE id=$id;";
        replace.Parameters.AddWithValue("$id", owner);
        replace.Parameters.AddWithValue("$document", root.ToJsonString());
        replace.ExecuteNonQuery();

        Assert.False(LocalChatComputerUseArchive.TryRecord(connection, null, owner, message,
            shape == "numeric-content" ? "1" : FixtureText, candidate));
        Assert.Null(LocalChatComputerUseArchive.Read(connection, owner, message));
    }

    private static LocalChatComputerUseOutcome Outcome(string owner, string message, string text, string json) =>
        new(Guid.NewGuid(), json) { CompletedReplyScope = ChatComputerUseReceipt.BoundCompletedReplyId(owner, message, text) };

    private static string MessageDocument(string messageId, string text = FixtureText) => JsonSerializer.Serialize(new
    {
        Messages = new[] { new { MessageId = messageId, Role = "assistant", IsStreaming = false, Content = text } }
    });

    private static string AddConversation(SqliteConnection connection, string messageId, string text = FixtureText)
    {
        string id = Guid.NewGuid().ToString("N");
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO conversations VALUES($id,$document);";
        command.Parameters.AddWithValue("$document", MessageDocument(messageId, text));
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
        return id;
    }
}
