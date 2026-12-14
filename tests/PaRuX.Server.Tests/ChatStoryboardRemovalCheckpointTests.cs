using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryboardRemovalCheckpointTests
{
    [Theory]
    [InlineData("Remove scene 2 from the storyboard")]
    [InlineData("Rimuovi la scena 2 dallo storyboard")]
    [InlineData("/character story remove 2")]
    public void Normal_and_explicit_chat_keep_targeting_one_numbered_scene(string input)
    {
        var route = ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(ChatCharacterReferencePolicy.Story, route.Action);
        Assert.Equal(new ChatCharacterReferencePolicy.StoryCommand("remove", "", 2),
            ChatCharacterReferencePolicy.ParseStoryCommand(route.Prompt));
    }

    [Fact]
    public void Numbered_removal_uses_confirmed_checkpoint_before_publishing_success()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        const string session = "src/PaRuX.App/Services/ChatSession.cs";
        while (root is not null && !File.Exists(Path.Combine(root.FullName, session))) root = root.Parent;
        Assert.NotNull(root);
        string entry = File.ReadAllText(Path.Combine(root.FullName, session));
        Assert.Contains("CommitStoryboardSceneRemoval(boardOwner, boardVisit, board, command.Number)", entry);
        Assert.DoesNotContain("AddCharacterMessage(\"user\", ChatCharacterReferencePolicy.StoryRemove,", entry);

        string source = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.StorySceneRemoval.cs"));
        Assert.Contains("revision == ConversationRevision", source);
        Assert.Contains("projection!.UndoRemoval == new RemovedScene(scene, index, removalId)", source);
        Assert.Contains("projection.Scenes.SequenceEqual(before.Scenes.Where((_, i) => i != index))", source);
        Assert.Contains("owner.Messages.Remove(removal)", source);
        Assert.Contains("owner.Messages.Remove(notice)", source);
        int save = source.IndexOf("saved = HistoryStore.Save(owner, localCheckpoint);", StringComparison.Ordinal);
        int publish = source.IndexOf("PublishWholeSceneEditRow(", StringComparison.Ordinal);
        Assert.True(save >= 0 && publish > save);
    }
}
