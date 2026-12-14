using Xunit;
using PaRuX.Services;
using PaRuX.Models;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryboardDuplicateCheckpointTests
{
    [Theory]
    [InlineData("Duplicate storyboard scene 1")]
    [InlineData("Duplica la scena 1 dello storyboard")]
    [InlineData("/character story duplicate 1")]
    public void Existing_normal_and_slash_entry_points_target_one_scene(string input)
    {
        var route = ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        Assert.Equal(new ChatCharacterReferencePolicy.StoryCommand("duplicate", "", 1),
            ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt));
    }

    [Fact]
    public void Duplicate_command_uses_one_owned_checkpoint_before_scoped_row_publication()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.StoryWholeSceneEdit.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string entry = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.cs"));
        Assert.Contains("CommitStoryboardSceneDuplicate(boardOwner, boardVisit, board, command.Number)", entry);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = source.IndexOf("private void CommitStoryboardSceneDuplicate", StringComparison.Ordinal);
        int end = source.IndexOf("private void CommitWholeStoryboardSceneEdit", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string duplicate = source[start..end];
        Assert.Contains("revision == ConversationRevision", duplicate);
        Assert.Contains("HistoryStore.ReadStoryRenderResume(owner)", duplicate);
        Assert.Contains("ReferenceEquals(CurrentComicPin(owner), pinEvent)", duplicate);
        Assert.Contains("projected.Scenes.SequenceEqual(board.Scenes.Append(expected))", duplicate);
        Assert.Contains("HistoryStore.Save(owner, localCheckpoint: true)", duplicate);
        Assert.Contains("owner.Messages.Remove(notice)", duplicate);
        Assert.Contains("owner.Messages.Remove(copy)", duplicate);
        Assert.Contains("noticeRow = new(owner, ownerId, revision, notice, copy)", duplicate);
        Assert.Contains("PublishWholeSceneEditRow(noticeRow)", duplicate);
        Assert.DoesNotContain("AddCharacterMessage", duplicate);
        Assert.DoesNotContain("MessageAdded?.Invoke", duplicate);
    }
}
