using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Real SQLite rows, the same order of operations as HistoryStore.SaveCore, no user data.</summary>
public sealed class ConversationWriteGuardTests : IDisposable
{
    private static readonly JsonSerializerOptions Json = new();
    private readonly SqliteConnection _db = new("Data Source=:memory:");
    private readonly ConversationWriteGuard _guard = new(Json);
    private string? _keptTitle;

    public ConversationWriteGuardTests()
    {
        _db.Open();
        Execute("""
            CREATE TABLE conversations (id TEXT PRIMARY KEY, title TEXT NOT NULL, created_utc TEXT NOT NULL,
                updated_utc TEXT NOT NULL, document_json TEXT NOT NULL);
            """);
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_view_with_nothing_unsaved_never_replaces_a_newer_saved_chat(bool removedByNewerWriter)
    {
        Conversation view = Seed("first", "answer");
        Conversation newer = Parse(Row(view.Id)!);
        if (removedByNewerWriter) newer.Messages.RemoveAt(1);
        else newer.Messages.Add(Message("from the other writer"));
        Put(newer);
        string expected = Row(view.Id)!;

        Assert.False(Save(view));
        Assert.Null(_keptTitle);
        Assert.Equal(expected, Row(view.Id));
        Assert.Equal(1, Count());
    }

    [Fact]
    public void Unsaved_work_on_a_stale_view_is_kept_beside_the_newer_chat_in_one_copy()
    {
        Conversation view = Seed("first");
        Conversation newer = Parse(Row(view.Id)!);
        newer.Messages.Add(Message("from the other writer"));
        Put(newer);
        string expected = Row(view.Id)!;

        view.Messages.Add(Message("typed on the stale view"));
        Assert.False(Save(view));
        Assert.StartsWith(ConversationWriteGuard.RecoveredTitlePrefix, _keptTitle);
        view.Messages.Add(Message("and one more"));
        Assert.False(Save(view));

        Assert.Equal(expected, Row(view.Id));
        Conversation copy = Assert.Single(Others(view.Id));
        Assert.Equal(view.Id, copy.ParentConversationId);
        Assert.StartsWith(ConversationWriteGuard.RecoveredTitlePrefix, copy.Title);
        Assert.Equal(new[] { "first", "typed on the stale view", "and one more" }, copy.Messages.Select(m => m.Content));
    }

    [Fact]
    public void A_recovery_copy_that_was_changed_is_not_overwritten()
    {
        Conversation view = Seed("first");
        Conversation newer = Parse(Row(view.Id)!);
        newer.Messages.Add(Message("newer"));
        Put(newer);
        view.Messages.Add(Message("stale one"));
        Assert.False(Save(view));

        Conversation copy = Assert.Single(Others(view.Id));
        copy.Messages.Add(Message("continued inside the copy"));
        Put(copy);
        string continued = Row(copy.Id)!;
        view.Messages.Add(Message("stale two"));
        Assert.False(Save(view));

        Assert.Equal(continued, Row(copy.Id));
        Assert.Equal(2, Others(view.Id).Count);
    }

    [Fact]
    public void A_deleted_chat_is_not_recreated()
    {
        Conversation view = Seed("first");
        Execute("DELETE FROM conversations;");
        _guard.Deleted(view.Id);
        Assert.False(Save(view));
        view.Messages.Add(Message("late reply"));
        Assert.False(Save(view));
        Assert.Equal(0, Count());
    }

    [Fact]
    public void A_row_that_vanished_is_not_recreated_under_its_old_id()
    {
        Conversation view = Seed("first");
        Execute("DELETE FROM conversations;");
        Assert.False(Save(view));
        Assert.Equal(0, Count());

        view.Messages.Add(Message("unsaved"));
        Assert.False(Save(view));
        Assert.Null(Row(view.Id));
        Assert.Equal(2, Assert.Single(Others(view.Id)).Messages.Count);
    }

    [Fact]
    public void Ordinary_saves_edits_and_appends_still_replace_the_current_row()
    {
        Conversation view = Seed("first", "second");
        view.Messages.Add(Message("third"));
        Assert.True(Save(view));
        view.Messages.RemoveRange(1, 2); // Rewind of the current row is a normal edit.
        Assert.True(Save(view));
        Assert.True(Save(view));
        Assert.Single(Parse(Row(view.Id)!).Messages);
        Assert.Equal(1, Count());
    }

    [Fact]
    public void A_strict_superset_of_the_newer_row_loses_nothing_and_is_accepted()
    {
        Conversation view = Seed("first");
        Conversation newer = Parse(Row(view.Id)!);
        newer.Messages.Add(Message("shared"));
        Put(newer);
        view.Messages.Add(newer.Messages[1]);
        view.Messages.Add(Message("after"));
        Assert.True(Save(view));
        Assert.Equal(3, Parse(Row(view.Id)!).Messages.Count);
    }

    [Fact]
    public void A_proved_write_from_a_detached_copy_keeps_the_live_view_current()
    {
        Conversation view = Seed("first");
        string predecessor = Sha(Row(view.Id)!);
        Conversation staged = Parse(JsonSerializer.Serialize(view, Json));
        staged.Messages.Add(Message("reviewed row"));
        string json = Put(staged);
        _guard.Committed(staged, json, _guard.ViewOf(staged), predecessor);

        // The caller adopts an equivalent but not byte-identical row, then adds more.
        view.Messages.Add(Message("reviewed row"));
        view.Messages.Add(Message("next turn"));
        Assert.True(Save(view));
        Assert.Equal(3, Parse(Row(view.Id)!).Messages.Count);
        Assert.Equal(1, Count());
    }

    [Fact]
    public void Version_switching_from_a_stale_view_writes_neither_row_nor_copy()
    {
        Conversation view = Seed("first", "second");
        Conversation newer = Parse(Row(view.Id)!);
        newer.Messages.Add(Message("newer"));
        Put(newer);
        string expected = Row(view.Id)!;

        Conversation restored = Parse(JsonSerializer.Serialize(view, Json));
        restored.Messages.RemoveAt(1);
        _guard.Inherit(view, restored, keepRefusedWork: false);
        Assert.False(Save(restored));
        Assert.Equal(expected, Row(view.Id));
        Assert.Equal(1, Count());
    }

    [Fact]
    public void A_read_only_question_about_a_stale_view_writes_nothing()
    {
        Conversation view = Seed("first");
        Conversation newer = Parse(Row(view.Id)!);
        newer.Messages.Add(Message("newer"));
        Put(newer);
        view.Messages.Add(Message("unsaved"));

        using SqliteTransaction probe = _db.BeginTransaction(deferred: true);
        Conversation candidate = Parse(JsonSerializer.Serialize(view, Json));
        Assert.False(_guard.MayOverwrite(_db, probe, view, candidate, _guard.ViewOf(candidate), newer, keepCopy: false));
        probe.Commit();
        Assert.Equal(1, Count());
    }

    [Fact]
    public void An_unreadable_row_is_never_replaced_by_a_view_that_did_not_read_it()
    {
        var view = new Conversation { Messages = [Message("first")] };
        Execute($"INSERT INTO conversations VALUES ('{view.Id}','t','c','u','not json');");
        Assert.False(Save(view));
        Assert.Equal("not json", Row(view.Id));
    }

    [Fact]
    public void History_store_applies_the_check_inside_every_unreviewed_write_and_on_load_and_delete()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "CLAUDE.md"))) root = root.Parent;
        Assert.NotNull(root);
        string store = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/HistoryStore.cs"));
        string save = store.Split("private static bool SaveCore(")[1].Split("public static bool RestoreBranch(")[0];

        int reserve = save.IndexOf("connection.BeginTransaction(deferred: false)", StringComparison.Ordinal);
        int check = save.IndexOf("!WriteGuard.MayOverwrite(", StringComparison.Ordinal);
        int write = save.IndexOf("command.ExecuteNonQuery()", StringComparison.Ordinal);
        int record = save.IndexOf("WriteGuard.Committed(", StringComparison.Ordinal);
        Assert.True(reserve >= 0 && reserve < check && check < write && write < record);
        Assert.Contains("WriteGuard.Observe(result, json);", store);
        Assert.Contains("WriteGuard.Inherit(conversation, candidate, keepRefusedWork: false);", store);
        Assert.Contains("WriteGuard.Deleted(id);", store);

        string shell = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/MainWindow.xaml.cs"));
        Assert.DoesNotContain("HistoryStore.Save(conversation);\r\n                RefreshHistory", shell.ReplaceLineEndings("\r\n"));
        Assert.Contains("SaveSidebarChange(conversation.Id", shell);
        Assert.Contains("RecoveryCopyKept?.Invoke(recoveryTitle);", save);
        Assert.Contains("HistoryStore.RecoveryCopyKept += OnRecoveryCopyKept;", shell);
    }

    private Conversation Seed(params string[] contents)
    {
        var conversation = new Conversation { Title = "Synthetic", Messages = contents.Select(Message).ToList() };
        Assert.True(Save(conversation));
        // A reopened view, as HistoryStore.Load returns it.
        string row = Row(conversation.Id)!;
        Conversation loaded = Parse(row);
        _guard.Observe(loaded, row);
        return loaded;
    }

    private static ChatMessage Message(string content) => new() { Role = "user", Content = content };

    private bool Save(Conversation source)
    {
        Conversation candidate = Parse(JsonSerializer.Serialize(source, Json));
        string view = _guard.ViewOf(candidate);
        using SqliteTransaction write = _db.BeginTransaction(deferred: false);
        Conversation? previous = null;
        if (Row(candidate.Id, write) is { } row)
            try { previous = Parse(row); }
            catch (JsonException) { }
        if (!_guard.MayOverwrite(_db, write, source, candidate, view, previous, copyKept: title => _keptTitle = title))
        {
            write.Commit();
            return false;
        }
        string json = Put(candidate, write);
        write.Commit();
        _guard.Committed(source, json, _guard.ViewOf(candidate), replacedRowSha: null);
        return true;
    }

    private string Put(Conversation conversation, SqliteTransaction? write = null)
    {
        string json = JsonSerializer.Serialize(conversation, Json);
        using SqliteCommand command = _db.CreateCommand();
        command.Transaction = write;
        command.CommandText = "INSERT OR REPLACE INTO conversations VALUES ($id, 't', 'c', 'u', $json);";
        command.Parameters.AddWithValue("$id", conversation.Id);
        command.Parameters.AddWithValue("$json", json);
        command.ExecuteNonQuery();
        return json;
    }

    private string? Row(string id, SqliteTransaction? write = null)
    {
        using SqliteCommand command = _db.CreateCommand();
        command.Transaction = write;
        command.CommandText = "SELECT document_json FROM conversations WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar() as string;
    }

    private List<Conversation> Others(string id)
    {
        using SqliteCommand command = _db.CreateCommand();
        command.CommandText = "SELECT document_json FROM conversations WHERE id <> $id;";
        command.Parameters.AddWithValue("$id", id);
        using SqliteDataReader reader = command.ExecuteReader();
        var result = new List<Conversation>();
        while (reader.Read()) result.Add(Parse(reader.GetString(0)));
        return result;
    }

    private long Count()
    {
        using SqliteCommand command = _db.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM conversations;";
        return (long)command.ExecuteScalar()!;
    }

    private void Execute(string sql)
    {
        using SqliteCommand command = _db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static Conversation Parse(string json) => JsonSerializer.Deserialize<Conversation>(json, Json)!;

    private static string Sha(string value) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
}
