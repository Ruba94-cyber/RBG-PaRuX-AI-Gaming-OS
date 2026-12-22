using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class HistoryLocalRecoveryProjectionTests : IDisposable
{
    private readonly DirectoryInfo _fixture = Directory.CreateTempSubdirectory("parux-local-ordinary-projection-");
    private readonly string _private = Guid.NewGuid().ToString("N");
    private readonly string _ordinary = Guid.NewGuid().ToString("N");
    private readonly string _revision = Guid.NewGuid().ToString("N");
    private readonly string _reply = Guid.NewGuid().ToString("N");
    private const string PrivateChat = "FIXTURE-HIDDEN-CHAT-PLAINTEXT";
    private const string PrivateReceipt = "FIXTURE-HIDDEN-RECEIPT-PLAINTEXT";
    private const string PrivateComic = "FIXTURE-HIDDEN-COMIC-PLAINTEXT";
    private const string UnscopedReceipt = "FIXTURE-UNSCOPED-RECEIPT-PLAINTEXT";
    private const string DeletedPage = "FIXTURE-DELETED-LEGACY-PAGE-PLAINTEXT";
    private static readonly ComicStoryDraft Draft = new("The story", "A peer solved it.", "Same room",
        [new(1, "First", "An empty room"), new(2, "Second", "A bright doorway")]);

    [Fact]
    public void Fresh_stage_preserves_exact_ordinary_chat_and_held_children_without_private_pages()
    {
        string source = Path.Combine(_fixture.FullName, "history-2026-12-01.db");
        string stage = Path.Combine(_fixture.FullName, "recovery.pending");
        string exactDocument;
        byte[] exactJournal;
        string exactScoped;
        ComicPanelScope comic = new(_ordinary, _revision, _revision);
        using (var original = Prepare(source, comic))
        {
            exactDocument = Assert.IsType<string>(Scalar(original, "SELECT document_json FROM conversations WHERE id=$id;",
                ("$id", _ordinary)));
            exactJournal = Assert.IsType<byte[]>(Scalar(original, "SELECT document_json FROM local_comic_panel_journal WHERE chat_id=$id;",
                ("$id", _ordinary)));
            exactScoped = Assert.IsType<string>(Scalar(original, "SELECT result_json FROM local_chat_computer_use WHERE message_id=$id;",
                ("$id", _reply)));
        }
        byte[] originalBytes = File.ReadAllBytes(source);
        foreach (string marker in new[] { PrivateChat, PrivateReceipt, PrivateComic, UnscopedReceipt, DeletedPage })
            Assert.True(HasBytes(originalBytes, marker));

        HistoryBackupSafety.StageRecoverySnapshot(source, stage);

        Assert.Equal(originalBytes, File.ReadAllBytes(source));
        byte[] fresh = File.ReadAllBytes(stage);
        foreach (string marker in new[] { PrivateChat, PrivateReceipt, PrivateComic, UnscopedReceipt, DeletedPage })
            Assert.False(HasBytes(fresh, marker));
        foreach (string suffix in new[] { "-wal", "-shm", "-journal" }) Assert.False(File.Exists(stage + suffix));
        using var projection = Open(stage, readOnly: true);
        Assert.Equal(1L, HistoryBackupSafety.CountRows(projection));
        Assert.Equal(exactDocument, Scalar(projection, "SELECT document_json FROM conversations WHERE id=$id;", ("$id", _ordinary)));
        Assert.Equal(exactJournal, Assert.IsType<byte[]>(Scalar(projection, "SELECT document_json FROM local_comic_panel_journal WHERE chat_id=$id;",
            ("$id", _ordinary))));
        Assert.Equal(ComicPanelPhase.Accepted, ComicPanelJournal.Open(projection, comic, Draft, null, false)!.Items[0].State.Phase);
        Assert.Equal(exactScoped, LocalChatComputerUseArchive.ReadConversation(projection, _ordinary)[_reply].ResultJson);
        Assert.Equal(0L, Scalar(projection, "SELECT COUNT(*) FROM sqlite_master WHERE name='local_story_render_resume' OR name='legacy_shadow';"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_unverifiable_ordinary_child_refuses_candidate_before_replacing_any_history(bool comic)
    {
        string source = Path.Combine(_fixture.FullName, "history-2026-12-01.db");
        string stage = Path.Combine(_fixture.FullName, "recovery.pending");
        string untouched = Path.Combine(_fixture.FullName, "history.db");
        File.WriteAllText(untouched, "Existing separate local fixture");
        using (var original = Prepare(source, new(_ordinary, _revision, _revision)))
        {
            if (comic)
                Execute(original, "UPDATE local_comic_panel_journal SET document_json=$blob WHERE chat_id=$id;",
                    ("$blob", Encoding.UTF8.GetBytes("""{"Version":1}""")), ("$id", _ordinary));
            else
                Execute(original, "UPDATE local_chat_computer_use SET reply_scope=$scope WHERE message_id=$id;",
                    ("$scope", new string('a', 32)), ("$id", _reply));
        }
        var originalBytes = File.ReadAllBytes(source);
        Assert.Throws<IOException>(() => HistoryBackupSafety.StageRecoverySnapshot(source, stage));
        Assert.Equal(originalBytes, File.ReadAllBytes(source));
        Assert.Equal("Existing separate local fixture", File.ReadAllText(untouched));
        Assert.False(File.Exists(stage));
    }

    [Fact]
    public void Unknown_local_table_cannot_be_silently_discarded_or_copied()
    {
        string source = Path.Combine(_fixture.FullName, "history-2026-12-01.db");
        string stage = Path.Combine(_fixture.FullName, "recovery.pending");
        using (var original = Prepare(source, new(_ordinary, _revision, _revision)))
        {
            Execute(original, """
                CREATE TABLE fixture_future_local_work(original_id TEXT, pending_value TEXT);
                INSERT INTO fixture_future_local_work VALUES ('fixture','only in source');
                """);
        }
        byte[] sourceBytes = File.ReadAllBytes(source);
        Assert.Throws<IOException>(() => HistoryBackupSafety.StageRecoverySnapshot(source, stage));
        Assert.False(File.Exists(stage));
        Assert.Equal(sourceBytes, File.ReadAllBytes(source));
    }

    private SqliteConnection Prepare(string path, ComicPanelScope comic)
    {
        var db = Open(path);
        Execute(db, """
            PRAGMA secure_delete=OFF;
            CREATE TABLE conversations (id TEXT PRIMARY KEY, title TEXT NOT NULL,
                created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL, document_json TEXT NOT NULL);
            CREATE INDEX legacy_shadow ON conversations(title);
            """);
        ComicPanelJournal.EnsureSchema(db);
        LocalChatComputerUseArchive.EnsureSchema(db);
        LocalStoryboardRenderArchive.EnsureSchema(db);
        Put(db, _private, """{"Id":"not-admitted","IsIncognito":true,"Messages":[{"Content":"FIXTURE-HIDDEN-CHAT-PLAINTEXT"}]}""");
        string ordinary = JsonSerializer.Serialize(new
        {
            Id = _ordinary,
            IsIncognito = false,
            Messages = new[]
            {
                new ChatMessage { MessageId = _revision, Role = "assistant", Content = "Comic fixture",
                    CharacterReferenceAction = "story-comic-draft", CharacterReferenceOwnerId = _ordinary, ComicStory = Draft },
                new ChatMessage { MessageId = _reply, Role = "assistant", Content = "Exact ordinary completed answer" },
            },
            Extension = "Unmodified ordinary document"
        });
        Put(db, _ordinary, ordinary);
        var started = Assert.IsType<ComicPanelJournalSnapshot>(ComicPanelJournal.Open(db, comic, Draft, null, true));
        ComicPanelItem first = started.Items[0];
        var submitting = new ComicPanelState(ComicPanelPhase.Submitting, Guid.NewGuid().ToString("N"));
        Assert.True(ComicPanelJournal.Commit(db, comic, Draft, null, first.Panel, first.State, submitting));
        Assert.True(ComicPanelJournal.Commit(db, comic, Draft, null, first.Panel, submitting,
            submitting with { Phase = ComicPanelPhase.Accepted, JobId = Guid.NewGuid().ToString("N") }));
        Execute(db, "INSERT INTO local_comic_panel_journal VALUES ($id,$rev,$blob);",
            ("$id", _private), ("$rev", _revision), ("$blob", Encoding.UTF8.GetBytes(PrivateComic)));
        Assert.True(LocalChatComputerUseArchive.TryRecord(db, null, _ordinary, _reply, "Exact ordinary completed answer",
            new LocalChatComputerUseOutcome(Guid.NewGuid(),
                ChatComputerUseReceipt.Serialize(ComputerUseGuiRunTrace.LocalLaunchDispatch(returnedHandle: false), null))
            { CompletedReplyScope = ChatComputerUseReceipt.BoundCompletedReplyId(_ordinary, _reply, "Exact ordinary completed answer") }));
        Execute(db, "INSERT INTO local_chat_computer_use VALUES ($id,$msg,$attempt,$result,$scope);",
            ("$id", _private), ("$msg", _reply), ("$attempt", _reply),
            ("$result", PrivateReceipt), ("$scope", new string('a', 32)));
        Execute(db, "INSERT INTO local_chat_computer_use VALUES ($id,$msg,$attempt,$result,NULL);",
            ("$id", _ordinary), ("$msg", _revision), ("$attempt", _revision), ("$result", UnscopedReceipt));
        string deleted = Guid.NewGuid().ToString("N");
        Put(db, deleted, string.Concat(Enumerable.Repeat(DeletedPage, 1200)));
        Execute(db, "DELETE FROM conversations WHERE id=$id;", ("$id", deleted));
        return db;
    }

    private static bool HasBytes(byte[] bytes, string marker) =>
        bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(marker)) >= 0;

    private static void Put(SqliteConnection db, string id, string document) =>
        Execute(db, "INSERT INTO conversations VALUES ($id,'History fixture','2026-12-01','2026-12-01',$json);",
            ("$id", id), ("$json", document));

    private static SqliteConnection Open(string path, bool readOnly = false)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate
        }.ToString());
        db.Open();
        return db;
    }

    private static object? Scalar(SqliteConnection db, string text, params (string Name, object Value)[] parameters)
    {
        using var command = db.CreateCommand();
        command.CommandText = text;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return command.ExecuteScalar();
    }

    private static void Execute(SqliteConnection db, string text, params (string Name, object Value)[] parameters)
    {
        using var command = db.CreateCommand();
        command.CommandText = text;
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        command.ExecuteNonQuery();
    }

    public void Dispose() => _fixture.Delete(recursive: true);
}
