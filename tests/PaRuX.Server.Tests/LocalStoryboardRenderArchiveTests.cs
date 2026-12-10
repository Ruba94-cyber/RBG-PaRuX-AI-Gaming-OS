using Microsoft.Data.Sqlite;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class LocalStoryboardRenderArchiveTests
{
    [Fact]
    public void A_live_chat_ticket_cannot_be_replaced_or_cleared_by_an_unobserved_attempt()
    {
        using var db = Create();
        string chat = Guid.NewGuid().ToString("N");
        string other = Guid.NewGuid().ToString("N");
        var first = Ticket();
        var replacement = Ticket();
        Assert.False(LocalStoryboardRenderArchive.Save(db, chat, first));
        AddChat(db, chat);
        AddChat(db, other);
        Assert.True(LocalStoryboardRenderArchive.Save(db, chat, first));
        Assert.Null(LocalStoryboardRenderArchive.Read(db, other));
        Assert.Equal(first.AttemptId, LocalStoryboardRenderArchive.Read(db, chat)?.AttemptId);
        Assert.False(LocalStoryboardRenderArchive.Save(db, chat, replacement));
        Assert.False(LocalStoryboardRenderArchive.Save(db, chat, first with { BoardSha256 = new string('b', 64) }, first.AttemptId));
        Assert.False(LocalStoryboardRenderArchive.Save(db, other, replacement, first.AttemptId));
        Assert.Equal(first.AttemptId, LocalStoryboardRenderArchive.Read(db, chat)?.AttemptId);
        Assert.True(LocalStoryboardRenderArchive.Save(db, chat, replacement, first.AttemptId));
        Assert.False(LocalStoryboardRenderArchive.Save(db, chat, Ticket(), first.AttemptId));
        Assert.False(LocalStoryboardRenderArchive.RemoveExact(db, other, replacement.AttemptId));
        Assert.False(LocalStoryboardRenderArchive.RemoveExact(db, chat, first.AttemptId));
        Assert.Equal(replacement.AllowedRevisions, LocalStoryboardRenderArchive.Read(db, chat)!.AllowedRevisions);
        Assert.True(LocalStoryboardRenderArchive.RemoveExact(db, chat, replacement.AttemptId));
        Assert.False(LocalStoryboardRenderArchive.Save(db, chat, Ticket(), replacement.AttemptId));
        Assert.Null(LocalStoryboardRenderArchive.Read(db, chat));
        using var row = db.CreateCommand();
        row.CommandText = "SELECT DISTINCT document_json FROM conversations;";
        Assert.Equal("{}", row.ExecuteScalar());
    }

    [Fact]
    public void An_invalid_or_corrupt_selection_never_produces_a_resume_ticket()
    {
        using var db = Create();
        string chat = Guid.NewGuid().ToString("N");
        AddChat(db, chat);
        var original = Ticket();
        Assert.False(LocalStoryboardRenderArchive.Save(db, chat, original with { BoardSha256 = "not-a-digest" }));
        Assert.False(LocalStoryboardRenderArchive.Save(db, chat, original with { AllowedRevisions = [chat, chat] }));
        Assert.False(LocalStoryboardRenderArchive.Save(db, chat, original with { AllowedRevisions = [chat, original.AttemptId], NextOnly = true }));
        Assert.True(LocalStoryboardRenderArchive.Save(db, chat, original));
        using var update = db.CreateCommand();
        update.CommandText = "UPDATE local_story_render_resume SET selected_revisions_json = '[broken';";
        update.ExecuteNonQuery();
        Assert.Null(LocalStoryboardRenderArchive.Read(db, chat));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_canonical_attempt_allows_explicit_discard_of_malformed_content_unless_replaced(bool replaced)
    {
        using var db = Create();
        string chat = Guid.NewGuid().ToString("N");
        string other = Guid.NewGuid().ToString("N");
        AddChat(db, chat);
        AddChat(db, other);
        var original = Ticket();
        Assert.True(LocalStoryboardRenderArchive.Save(db, chat, original));
        using var update = db.CreateCommand();
        update.CommandText = "UPDATE local_story_render_resume SET selected_revisions_json = '[broken';";
        update.ExecuteNonQuery();

        Assert.Null(LocalStoryboardRenderArchive.Read(db, chat));
        Assert.Null(LocalStoryboardRenderArchive.ReadDiscardAttempt(db, other));
        string? observed = LocalStoryboardRenderArchive.ReadDiscardAttempt(db, chat);
        Assert.Equal(original.AttemptId, observed);
        var newer = Ticket();
        if (replaced)
            Assert.True(LocalStoryboardRenderArchive.Save(db, chat, newer, original.AttemptId));

        Assert.Equal(!replaced, LocalStoryboardRenderArchive.RemoveExact(db, chat, observed!));
        Assert.Equal(replaced ? newer.AttemptId : null, LocalStoryboardRenderArchive.ReadDiscardAttempt(db, chat));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_unusable_attempt_cannot_be_read_for_discard_and_is_kept(bool hiddenSuffix)
    {
        using var db = Create();
        string chat = Guid.NewGuid().ToString("N");
        AddChat(db, chat);
        Assert.True(LocalStoryboardRenderArchive.Save(db, chat, Ticket()));
        string unusable = hiddenSuffix ? Ticket().AttemptId + "\0suffix" : new('X', 32);
        using var update = db.CreateCommand();
        update.CommandText = "UPDATE local_story_render_resume SET attempt_id=$unusable;";
        update.Parameters.AddWithValue("$unusable", unusable);
        update.ExecuteNonQuery();

        Assert.Null(LocalStoryboardRenderArchive.Read(db, chat));
        Assert.Null(LocalStoryboardRenderArchive.ReadDiscardAttempt(db, chat));
        Assert.False(LocalStoryboardRenderArchive.RemoveExact(db, chat, unusable));
        using var count = db.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM local_story_render_resume;";
        Assert.Equal(1L, count.ExecuteScalar());
    }

    private static StoryRenderResumeTicket Ticket() =>
        new(Guid.NewGuid().ToString("N"), new string('a', 64), [Guid.NewGuid().ToString("N")], true);

    private static SqliteConnection Create()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var schema = connection.CreateCommand();
        schema.CommandText = "PRAGMA foreign_keys=ON; CREATE TABLE conversations(id TEXT PRIMARY KEY, document_json TEXT NOT NULL);";
        schema.ExecuteNonQuery();
        LocalStoryboardRenderArchive.EnsureSchema(connection);
        return connection;
    }

    private static void AddChat(SqliteConnection connection, string chat)
    {
        using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO conversations VALUES ($id,'{}');";
        insert.Parameters.AddWithValue("$id", chat);
        insert.ExecuteNonQuery();
    }
}
