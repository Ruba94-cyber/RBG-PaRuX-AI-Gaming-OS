using Microsoft.Data.Sqlite;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryboardDurableStageDispatchTests
{
    [Theory]
    [InlineData("exact", true)]
    [InlineData("discard", false)]
    [InlineData("replace", false)]
    [InlineData("same-id change", false)]
    [InlineData("foreign", false)]
    [InlineData("malformed", false)]
    [InlineData("unselected revision", false)]
    [InlineData("retire during read", false)]
    public void Every_stage_reobserves_the_exact_device_local_selection_from_an_independent_connection(
        string scenario, bool expectedDispatch)
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("parux-story-stage-");
        string path = Path.Combine(root.FullName, "fixture.db");
        string chat = Guid.NewGuid().ToString("N");
        string other = Guid.NewGuid().ToString("N");
        string revision = Guid.NewGuid().ToString("N");
        var ticket = new StoryRenderResumeTicket(Guid.NewGuid().ToString("N"), new string('a', 64), [revision], true);
        try
        {
            using var writer = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Pooling = false }.ToString());
            writer.Open();
            using var sql = writer.CreateCommand();
            sql.CommandText = "CREATE TABLE conversations(id TEXT PRIMARY KEY, document_json TEXT NOT NULL);"
                + "INSERT INTO conversations VALUES($chat,'staged work remains'),($other,'other chat');";
            sql.Parameters.AddWithValue("$chat", chat);
            sql.Parameters.AddWithValue("$other", other);
            sql.ExecuteNonQuery();
            LocalStoryboardRenderArchive.EnsureSchema(writer);
            Assert.True(LocalStoryboardRenderArchive.Save(writer, chat, ticket));

            using var reader = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString());
            reader.Open();
            Assert.Equal(ticket.AttemptId, LocalStoryboardRenderArchive.Read(reader, chat)?.AttemptId);
            switch (scenario)
            {
                case "discard":
                    Assert.True(LocalStoryboardRenderArchive.RemoveExact(writer, chat, ticket.AttemptId));
                    break;
                case "replace":
                    Assert.True(LocalStoryboardRenderArchive.Save(writer, chat,
                        ticket with { AttemptId = Guid.NewGuid().ToString("N") }, ticket.AttemptId));
                    break;
                case "same-id change":
                    sql.CommandText = "UPDATE local_story_render_resume SET board_sha256=lower(hex(zeroblob(32))) WHERE conversation_id=$chat;";
                    Assert.Equal(1, sql.ExecuteNonQuery());
                    break;
                case "foreign":
                    Assert.True(LocalStoryboardRenderArchive.Save(writer, other, ticket));
                    Assert.True(LocalStoryboardRenderArchive.RemoveExact(writer, chat, ticket.AttemptId));
                    break;
                case "malformed":
                    sql.CommandText = "UPDATE local_story_render_resume SET selected_revisions_json='[broken' WHERE conversation_id=$chat;";
                    Assert.Equal(1, sql.ExecuteNonQuery());
                    break;
            }
            bool owns = true;
            int reads = 0;
            bool mayDispatch = LocalStoryboardRenderArchive.OwnsStageDispatch(ticket,
                scenario == "unselected revision" ? Guid.NewGuid().ToString("N") : revision,
                () => owns, () =>
                {
                    reads++;
                    var observed = LocalStoryboardRenderArchive.Read(reader, chat);
                    if (scenario == "retire during read") owns = false;
                    return observed;
                });
            Assert.Equal(expectedDispatch, mayDispatch);
            Assert.Equal(scenario == "unselected revision" ? 0 : 1, reads);
            sql.CommandText = "SELECT document_json FROM conversations WHERE id=$chat;";
            Assert.Equal("staged work remains", sql.ExecuteScalar());
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void Stage_dispatch_reuses_the_exact_readonly_archive_fence_at_both_existing_create_ports()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string path = Path.Combine(root.FullName, "src", "PaRuX.App", "Services");
        string source = File.ReadAllText(Path.Combine(path, "ChatSession.cs"));
        string recover = File.ReadAllText(Path.Combine(path, "ChatSession.MediaRecovery.cs"));
        string client = File.ReadAllText(Path.Combine(path, "MediaJobClient.cs"));
        int turn = source.IndexOf("private async Task SendCharacterTurnAsync(", StringComparison.Ordinal);
        int turnEnd = source.IndexOf("private async Task SendCharacterStoryAsync(", turn, StringComparison.Ordinal);
        string stagePreflight = source[turn..turnEnd];
        Assert.Contains("bool isRenderStep = storyCancellation.CanBeCanceled && _storyRender is { } batch", stagePreflight,
            StringComparison.Ordinal);
        const string detachedHint = """MediaPrewarmClient.Request("chat-media-intent");""";
        Assert.Equal(1, stagePreflight.Split(detachedHint, StringSplitOptions.None).Length - 1);
        Assert.Contains("if (!isRenderStep) " + detachedHint, stagePreflight, StringComparison.Ordinal);
        int at = source.IndexOf("void RequireSavedStoryDispatch()", StringComparison.Ordinal);
        Assert.True(at > 0);
        Assert.Contains("!owner.IsIncognito", source[(at - 490)..at], StringComparison.Ordinal);
        Assert.Contains("() => HistoryStore.ReadStoryRenderResume(owner, readOnly: true)", source[at..], StringComparison.Ordinal);
        Assert.Equal(2, source[at..].Split("requireSavedStoryDispatch: RequireSavedStoryDispatch", StringSplitOptions.None).Length - 1);
        int video = source.IndexOf("void RequireTrackedStoryboardDispatch()", at, StringComparison.Ordinal);
        Assert.True(video >= 0);
        // Manual and batch animation call this same guard before Core startup and Create.
        Assert.Contains("if (!requiresStoryboardTail) return;", source[video..]);
        int videoDispatch = source.IndexOf("PaRuX.Contracts.MediaAsset video = await RunTrackedMediaJobAsync", video, StringComparison.Ordinal);
        Assert.Contains("requireSavedStoryDispatch?.Invoke();", source[video..videoDispatch], StringComparison.Ordinal);
        Assert.Contains(": requiresStoryboardTail ? RequireTrackedStoryboardDispatch : null", source[videoDispatch..], StringComparison.Ordinal);
        Assert.Contains("cts.Token, verifyBeforeCreate: requireSavedStoryDispatch).ConfigureAwait(false)", source[videoDispatch..], StringComparison.Ordinal);
        Assert.Contains("verifyBeforeCreate: verifyCreate", recover, StringComparison.Ordinal);
        int preCreate = client.IndexOf("verifyBeforeCreate?.Invoke();", StringComparison.Ordinal);
        int send = client.IndexOf("await transport.SendAsync(create, completion, createToken)", StringComparison.Ordinal);
        Assert.True(preCreate >= 0 && send > preCreate);
        int retired = source.IndexOf("catch (StoryMediaException ex) when (requireSavedStoryDispatch is not null", videoDispatch,
            StringComparison.Ordinal);
        int generic = source.IndexOf("catch (Exception ex) when (ChatMediaJobReconciler.NeedsReconcile(reply)", videoDispatch,
            StringComparison.Ordinal);
        Assert.True(retired > videoDispatch && generic > retired);
        Assert.Contains("string.IsNullOrEmpty(reply.MediaJobId)", source[retired..generic], StringComparison.Ordinal);
        Assert.Contains("MarkStoryboardUnconfirmed(reply, StoryRenderSelectionRetiredNotice());", source[retired..generic],
            StringComparison.Ordinal);
        Assert.Contains("throw;", source[retired..generic], StringComparison.Ordinal);
    }
}
