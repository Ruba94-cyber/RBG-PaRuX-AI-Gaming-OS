using Microsoft.Data.Sqlite;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class NamedStoryboardSwapTests
{
    [Fact]
    public void Named_pinned_swap_replays_as_existing_reversible_swap_without_changing_the_media_rows()
    {
        var owner = new Conversation();
        owner.Messages.Add(new ChatMessage
        {
            Role = "user", MessageId = Id(), CharacterReferenceOwnerId = owner.Id,
            CharacterReferenceAction = Pin, CharacterReferenceDigest = new string('a', 64),
            Attachments = [new() { LocalPath = "reference.png", FileName = "reference.png", SizeBytes = 80 }]
        });
        string scope = Id();
        owner.Messages.Add(new() { Role = "user", MessageId = scope, CharacterReferenceOwnerId = owner.Id,
            CharacterReferenceAction = StoryStart, Content = "After the storm" });
        foreach (string scene in new[] { "Pier | The old pier | Tracking left", "Light | Dawn | Static", "Home | Warm window | Pull away" })
            owner.Messages.Add(new() { Role = "user", MessageId = Id(), CharacterReferenceOwnerId = owner.Id,
                CharacterReferenceAction = StoryScene, CharacterStoryScopeId = scope, Content = scene });
        var before = ReadStoryboard(owner)!;
        var media = new ChatMessage
        {
            Role = "assistant", MessageId = Id(), CharacterReferenceOwnerId = owner.Id,
            CharacterStoryScopeId = scope, CharacterStorySceneId = before.Scenes[0].RevisionId,
            Attachments = [new() { LocalPath = "clip.mp4", FileName = "clip.mp4", SizeBytes = 100, MediaType = "video/mp4" }]
        };
        owner.Messages.Add(media);
        var command = ParseStoryCommand(Parse("Swap storyboard scenes named \"Home\" and \"Pier\".",
            RouteKind.ChatNormal, hasPin: true).Prompt);
        var pair = Assert.IsType<ValueTuple<int, int>>(BindNamedStoryboardSwap(before, command));
        Assert.Equal((3, 1), pair);
        var (pin, digest) = ChooseEditSource(owner, null, 1024);
        var (admission, receipt) = PrepareSceneSwap(owner, before, pair.Item1, pair.Item2, pin, digest, null);
        Assert.Equal(StoryboardChangeAdmission.Allowed, admission);
        Assert.NotNull(receipt);
        string moveId = Id();
        owner.Messages.Add(new() { Role = "user", MessageId = moveId, CharacterReferenceOwnerId = owner.Id,
            CharacterReferenceAction = StoryMove, CharacterStoryScopeId = scope, CharacterStorySceneId = before.Scenes[2].Id,
            CharacterStorySwap = receipt });
        var after = ReadStoryboard(owner)!;
        Assert.Equal(new[] { before.Scenes[2], before.Scenes[1], before.Scenes[0] }, after.Scenes);
        Assert.Equal(moveId, after.UndoMove?.MoveId);
        Assert.Equal(before.Scenes[0].RevisionId, media.CharacterStorySceneId);
        owner.Messages.Add(new() { Role = "user", MessageId = Id(), CharacterReferenceOwnerId = owner.Id,
            CharacterReferenceAction = StoryUndoMove, CharacterStoryScopeId = scope, CharacterStorySceneId = before.Scenes[2].Id,
            CharacterStoryMoveId = moveId });
        Assert.Equal(before.Scenes, ReadStoryboard(owner)!.Scenes);
        Assert.Same(media, owner.Messages[^3]);
        Assert.Equal("clip.mp4", media.Attachments.Single().LocalPath);
    }

    [Fact]
    public void Named_pinned_dispatch_is_local_and_uses_exact_saved_twin_and_durable_successor()
    {
        string service = Read("ChatSession.cs");
        Assert.Contains("IsNamedStoryboardSwapCommand(character.Prompt)", service);
        Assert.Contains("SwapNamedCharacterStoryboardScenes(boardOwner, boardVisit, board, command)", service);
        string method = service.Split("private void SwapNamedCharacterStoryboardScenes(", StringSplitOptions.None)[1]
            .Split("private void ReviewSavedStoryboardScenePair(", StringSplitOptions.None)[0];
        Assert.Contains("ConversationRevision == visit", method);
        Assert.Contains("BindNamedStoryboardSwap(board, command)", method);
        Assert.Contains("ReadStoryRenderResume(owner, readOnly: true)", method);
        Assert.Contains("MatchesNamedStoryboardEditableHistory(owner, checkpoint)", method);
        Assert.Contains("SaveNamedStoryboardSwap(owner, checkpoint, board, swap, marker.MessageId!)", method);
        Assert.Contains("owner.Messages.Remove(notice);", method);
        Assert.Contains("owner.Messages.Remove(marker);", method);
        Assert.DoesNotContain("RunTurn", method);
        Assert.DoesNotContain("RenderCharacterStory", method);
        string storage = Read("HistoryStore.cs").Split("internal static bool SaveNamedStoryboardSwap(", StringSplitOptions.None)[1]
            .Split("internal static bool SaveStoryboardDirectionCopy(", StringSplitOptions.None)[0];
        Assert.Contains("localCheckpoint: true, checkpoint", storage);
        Assert.Contains("MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)", storage);
        Assert.Contains("MatchesNamedSceneEditPredecessor(candidate, durable, reviewed)", storage);
        Assert.Contains("projected.UndoMove?.MoveId == markerId", storage);
        Assert.Contains("projected.Scenes.SequenceEqual", storage);
        Assert.Contains("requireNoStoryRenderResume: true", storage);
        string save = Read("HistoryStore.cs").Split("private static bool SaveCore(", StringSplitOptions.None)[1];
        Assert.Contains("? OpenExistingHistory(SqliteOpenMode.ReadWrite) : Open()", save);
        int transaction = save.IndexOf("connection.BeginTransaction(deferred: false)", StringComparison.Ordinal);
        int absence = save.IndexOf("LocalStoryboardRenderArchive.ProvesNoResumeRow(connection, guardedWrite, candidate.Id)", StringComparison.Ordinal);
        int compare = save.IndexOf("ReadNamedStoryboardCheckpoint(connection, candidate.Id, guardedWrite)", StringComparison.Ordinal);
        Assert.True(transaction >= 0 && absence > transaction && compare > absence);
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("other chat", true)]
    [InlineData("late valid", false)]
    [InlineData("late malformed", false)]
    [InlineData("missing schema", false)]
    public void Resume_absence_is_checked_in_immediate_transaction_against_independent_connection(
        string situation, bool expected)
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory("parux-named-swap-");
        try
        {
            string path = Path.Combine(root.FullName, "story.db");
            var config = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false };
            using var ownerConnection = new SqliteConnection(config.ToString());
            ownerConnection.Open();
            Sql(ownerConnection, "CREATE TABLE conversations (id TEXT PRIMARY KEY);");
            LocalStoryboardRenderArchive.EnsureSchema(ownerConnection);
            string owner = Id(), other = Id();
            Sql(ownerConnection, "INSERT INTO conversations VALUES($chat);", owner);
            Sql(ownerConnection, "INSERT INTO conversations VALUES($chat);", other);
            Assert.Null(LocalStoryboardRenderArchive.Read(ownerConnection, owner)); // First observation.
            using (var anotherWriter = new SqliteConnection(config.ToString()))
            {
                anotherWriter.Open();
                if (situation is "late valid" or "other chat")
                    Assert.True(LocalStoryboardRenderArchive.Save(anotherWriter, situation == "other chat" ? other : owner,
                        new(Id(), new string('a', 64), [Id()], false)));
                if (situation == "late malformed")
                    Sql(anotherWriter, """
                        INSERT INTO local_story_render_resume VALUES($chat,'00000000000000000000000000000001',
                        'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa','not JSON',0);
                        """, owner);
                if (situation == "missing schema") Sql(anotherWriter, "DROP TABLE local_story_render_resume;");
            }

            if (situation == "late malformed") Assert.Null(LocalStoryboardRenderArchive.Read(ownerConnection, owner));
            using (var tx = ownerConnection.BeginTransaction(deferred: false))
                Assert.Equal(expected, LocalStoryboardRenderArchive.ProvesNoResumeRow(ownerConnection, tx, owner));
            if (situation == "late valid") Assert.NotNull(LocalStoryboardRenderArchive.Read(ownerConnection, owner));
            if (situation == "late malformed")
                Assert.Equal(1L, Sql(ownerConnection, "SELECT COUNT(*) FROM local_story_render_resume WHERE conversation_id=$chat;", owner));
            if (situation == "missing schema")
                Assert.Equal(0L, Sql(ownerConnection, "SELECT COUNT(*) FROM sqlite_master WHERE name='local_story_render_resume';"));
        }
        finally { root.Delete(recursive: true); }

        static object? Sql(SqliteConnection connection, string text, string? id = null)
        {
            using var command = connection.CreateCommand();
            command.CommandText = text;
            if (id is not null) command.Parameters.AddWithValue("$chat", id);
            return command.ExecuteScalar();
        }
    }

    private static string Id() => Guid.NewGuid().ToString("N");
    private static string Read(string file)
    {
        string path = Path.Combine("src", "PaRuX.App", "Services", file);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, path));
    }
}
