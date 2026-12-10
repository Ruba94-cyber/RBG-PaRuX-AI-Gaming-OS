using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryboardSceneInspectionTests
{
    [Theory]
    [InlineData("Show storyboard scene 2.", "show-scene", 2)]
    [InlineData("Mostra la scena 1 dello storyboard", "show-scene", 1)]
    [InlineData("/character story show-scene 2", "show-scene", 2)]
    [InlineData("Show storyboard scene 13.", "invalid", 0)]
    [InlineData("Mostra la scena -1 dello storyboard", "invalid", 0)]
    public void Read_only_numbered_inspection_stays_local_with_or_without_a_pin(
        string input, string operation, int number)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            var (action, command) = ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, hasPin);
            Assert.Equal(ChatCharacterReferencePolicy.Story, action);
            var parsed = ChatCharacterReferencePolicy.ParseStoryCommand(command);
            Assert.Equal((operation, number), (parsed.Operation, parsed.Number));
        }
    }

    [Fact]
    public void Numbering_uses_only_the_current_exact_board_order_without_mutating_prompts()
    {
        var scene1 = new ChatCharacterReferencePolicy.Scene("id1", "rev1", "Pier", "Dawn", "Walk");
        var scene2 = new ChatCharacterReferencePolicy.Scene("id2", "rev2", "Hill", "Noon", "Run");
        var original = new ChatCharacterReferencePolicy.Storyboard("Board", "scope1", [scene1, scene2]);
        var reordered = original with { Scenes = [scene2, scene1] };
        var otherBoard = new ChatCharacterReferencePolicy.Storyboard("Different board", "scope2", []);

        Assert.Same(scene1, ChatCharacterReferencePolicy.NumberedScene(original, 1));
        Assert.Same(scene2, ChatCharacterReferencePolicy.NumberedScene(reordered, 1));
        Assert.Same(scene1, ChatCharacterReferencePolicy.NumberedScene(reordered, 2));
        Assert.Null(ChatCharacterReferencePolicy.NumberedScene(reordered, 0));
        Assert.Null(ChatCharacterReferencePolicy.NumberedScene(reordered, 3));
        Assert.Null(ChatCharacterReferencePolicy.NumberedScene(otherBoard, 2));
        Assert.Equal("Dawn", scene1.Still);
    }

    [Fact]
    public void Restored_history_inspection_ignores_foreign_events_and_does_not_change_the_saved_chat()
    {
        var chat = new Conversation();
        void Add(string action, string content, string? owner = null, string? digest = null) =>
            chat.Messages.Add(new ChatMessage { Role = "user", Content = content, MessageId = Guid.NewGuid().ToString("N"),
                CharacterReferenceOwnerId = owner ?? chat.Id, CharacterReferenceAction = action,
                CharacterReferenceDigest = digest });
        Add(ChatCharacterReferencePolicy.Pin, "Pin", digest: new string('a', 64));
        Add(ChatCharacterReferencePolicy.StoryStart, "Local storyboard");
        Add(ChatCharacterReferencePolicy.StoryScene, "First | Still | Motion");
        Add(ChatCharacterReferencePolicy.StoryScene, "Foreign | Ignore | Ignore", owner: Guid.NewGuid().ToString("N"));
        Add(ChatCharacterReferencePolicy.StoryScene, "Second | Dawn | Walk");
        string saved = System.Text.Json.JsonSerializer.Serialize(chat);
        var reopened = Assert.IsType<Conversation>(System.Text.Json.JsonSerializer.Deserialize<Conversation>(saved));
        var board = Assert.IsType<ChatCharacterReferencePolicy.Storyboard>(ChatCharacterReferencePolicy.ReadStoryboard(reopened));
        var scene = Assert.IsType<ChatCharacterReferencePolicy.Scene>(ChatCharacterReferencePolicy.NumberedScene(board, 2));
        Assert.Equal(("Second", "Dawn", "Walk"), (scene.Title, scene.Still, scene.Motion));
        Assert.Null(ChatCharacterReferencePolicy.NumberedScene(board, 3));
        Assert.Equal(saved, System.Text.Json.JsonSerializer.Serialize(reopened));
    }

    [Fact]
    public void Questions_are_not_treated_as_inspection_commands()
    {
        Assert.Null(ChatCharacterReferencePolicy.Parse("Can you show storyboard scene 2?", RouteKind.ChatNormal, true).Action);
        Assert.Equal("invalid", ChatCharacterReferencePolicy.ParseStoryCommand("show-scene\t2").Operation);
    }

    [Fact]
    public void Desktop_dispatches_to_the_active_board_and_returns_before_mutations_or_rendering()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Services", "ChatSession.cs"));
        int begin = view.IndexOf("if (command.Operation == \"show-scene\")", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int end = view.IndexOf("if (command.Operation == \"show\")", begin, StringComparison.Ordinal);
        Assert.True(end > begin);
        string inspect = view[begin..end];
        Assert.Contains("NumberedScene(board, command.Number)", inspect);
        Assert.Contains("DescribeStoryboardScene(board, scene, command.Number)", inspect);
        Assert.Contains("RecordStoryNotice", inspect);
        Assert.Contains("return;", inspect);
        Assert.DoesNotContain("await ", inspect);
        Assert.DoesNotContain("AddCharacterMessage", inspect);
    }
}
