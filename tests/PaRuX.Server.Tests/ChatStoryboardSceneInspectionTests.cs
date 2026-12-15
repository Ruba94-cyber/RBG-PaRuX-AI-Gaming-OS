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

    [Theory]
    [InlineData("Show storyboard scene named \"The pier\".", "show-scene-title", "The pier")]
    [InlineData("Mostra la scena dello storyboard intitolata «L’alba 🌅»", "show-scene-title", "L’alba 🌅")]
    [InlineData("/character story show-scene-title “The pier”", "show-scene-title", "The pier")]
    [InlineData("Show storyboard scene named \"The pier", "invalid", "")]
    [InlineData("Show storyboard scene named \" PIer \"", "invalid", "")]
    [InlineData("Show storyboard scene named \"Dawn\nPier\"", "invalid", "")]
    public void Explicit_quoted_title_inspection_is_handled_locally_even_without_a_pin(
        string input, string operation, string title)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            var (action, command) = ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, hasPin);
            Assert.Equal(ChatCharacterReferencePolicy.Story, action);
            var parsed = ChatCharacterReferencePolicy.ParseStoryCommand(command);
            Assert.Equal((operation, title), (parsed.Operation, parsed.Text));
        }
    }

    [Theory]
    [InlineData("Can you show storyboard scene named \"The pier\"?")]
    [InlineData("Show storyboard scene named \"The pier\"?")]
    [InlineData("Show storyboard scene named The pier in the example")]
    public void Plain_prose_and_questions_stay_in_ordinary_chat_for_named_scenes(string input) =>
        Assert.Null(ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, true).Action);

    [Fact]
    public void Title_lookup_reflects_current_order_and_reports_case_collisions_without_a_guess()
    {
        var scene1 = new ChatCharacterReferencePolicy.Scene("id1", "rev1", "Pier", "Dawn", "Walk");
        var scene2 = new ChatCharacterReferencePolicy.Scene("id2", "rev2", "Hill", "Noon", "Run");
        var original = new ChatCharacterReferencePolicy.Storyboard("Board", "scope1", [scene1, scene2]);
        var reordered = original with { Scenes = [scene2, scene1] };
        var renamed = original with { Scenes = [scene2, scene1 with { Title = "Bridge" }] };
        var duplicate = original with { Scenes = [scene1, scene2 with { Title = "PIER" }] };
        Assert.Equal([1], ChatCharacterReferencePolicy.NamedSceneOrdinals(original, "pier"));
        Assert.Equal([2], ChatCharacterReferencePolicy.NamedSceneOrdinals(reordered, "Pier"));
        Assert.Empty(ChatCharacterReferencePolicy.NamedSceneOrdinals(renamed, "Pier"));
        Assert.Equal([2], ChatCharacterReferencePolicy.NamedSceneOrdinals(renamed, "Bridge"));
        Assert.Equal([1, 2], ChatCharacterReferencePolicy.NamedSceneOrdinals(duplicate, "Pier"));
        Assert.Empty(ChatCharacterReferencePolicy.NamedSceneOrdinals(original, "Pie"));
    }

    [Theory]
    [InlineData("Mostra la scena dello storyboard intitolata «Caffe\u0300»", false)]
    [InlineData("Edit storyboard scene named \"Caffe\u0300\": New title | Dawn | Walk", true)]
    public void Quoted_title_commands_match_canonical_spellings_but_report_ambiguity(
        string input, bool edit)
    {
        var scene = new ChatCharacterReferencePolicy.Scene("id1", "rev1", "Caffè", "Dawn", "Walk");
        var board = new ChatCharacterReferencePolicy.Storyboard("Board", "scope", [scene]);
        var (action, command) = ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, true);
        Assert.Equal(ChatCharacterReferencePolicy.Story, action);
        var parsed = ChatCharacterReferencePolicy.ParseStoryCommand(command);
        Assert.Equal(edit ? "edit-named" : "show-scene-title", parsed.Operation);
        string title = edit ? Assert.IsType<string>(parsed.TargetTitle) : parsed.Text;
        Assert.Equal("Caffe\u0300", title);
        Assert.Equal([1], ChatCharacterReferencePolicy.NamedSceneOrdinals(board, title));

        var ambiguous = board with { Scenes = [scene, scene with { Id = "id2", Title = "CAFFE\u0300" }] };
        Assert.Equal([1, 2], ChatCharacterReferencePolicy.NamedSceneOrdinals(ambiguous, scene.Title));
        Assert.Equal("Caffè", board.Scenes[0].Title);
    }

    [Fact]
    public void Title_lookup_does_not_remove_accents_or_expand_compatibility_characters()
    {
        var scene = new ChatCharacterReferencePolicy.Scene("id", "rev", "Étage ①", "Dawn", "Walk");
        var board = new ChatCharacterReferencePolicy.Storyboard("Board", "scope", [scene]);
        Assert.Empty(ChatCharacterReferencePolicy.NamedSceneOrdinals(board, "Etage ①"));
        Assert.Empty(ChatCharacterReferencePolicy.NamedSceneOrdinals(board, "Étage 1"));
        Assert.Empty(ChatCharacterReferencePolicy.NamedSceneOrdinals(board, "\ud800"));
        Assert.Equal([1], ChatCharacterReferencePolicy.NamedSceneOrdinals(board, "Étage ①"));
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

    [Theory]
    [InlineData("Show storyboard scenes 2 to 4.", "show-scenes", 2, 4)]
    [InlineData("Mostra le scene dalla 2 alla 4 dello storyboard.", "show-scenes", 2, 4)]
    [InlineData("/character story show-scenes 1 12", "show-scenes", 1, 12)]
    [InlineData("Show storyboard scenes 0 to 4", "invalid", 0, 0)]
    [InlineData("Show storyboard scenes 2 to 13", "invalid", 0, 0)]
    [InlineData("Show storyboard scenes 3 to 2", "invalid", 0, 0)]
    [InlineData("Show storyboard scenes 2 to 2", "invalid", 0, 0)]
    [InlineData("Show storyboard scenes 2", "invalid", 0, 0)]
    [InlineData("Mostra le scene dalla 2 alla 4", "invalid", 0, 0)]
    [InlineData("Mostra le scene dalla -2 alla 4 dello storyboard", "invalid", 0, 0)]
    [InlineData("Show storyboard scenes 2\tto 4", "invalid", 0, 0)]
    [InlineData("/character story show-scenes 2\t4", "invalid", 0, 0)]
    public void Read_only_range_is_exact_and_stays_local_with_or_without_a_pin(
        string input, string operation, int first, int last)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            var (action, command) = ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, hasPin);
            Assert.Equal(ChatCharacterReferencePolicy.Story, action);
            var parsed = ChatCharacterReferencePolicy.ParseStoryCommand(command);
            Assert.Equal((operation, first, last), (parsed.Operation, parsed.Number, parsed.Destination));
        }
    }

    [Fact]
    public void Stored_media_labels_use_history_without_opening_files_or_claiming_receipt_verification()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Services", "ChatSession.cs"));
        int begin = view.IndexOf("private string StoryboardMediaReviewNotice()", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int end = view.IndexOf("private static string StoryResumePendingNotice()", begin, StringComparison.Ordinal);
        Assert.True(end > begin);
        string projection = view[begin..end];
        Assert.Contains("No files or receipts were verified.", projection);
        Assert.Contains("ReviewStoryboardSceneMedia(Conversation, board, scene, CharacterImageLimit)", projection);
        Assert.DoesNotContain("IsManagedCharacterImage", projection);
        Assert.DoesNotContain("File.", projection);
    }

    [Theory]
    [InlineData("Can you show storyboard scenes 2 to 4?")]
    [InlineData("Show storyboard scenes 2 to 4?")]
    [InlineData("Show storyboard scenes visually in a design critique")]
    [InlineData("Mostra le scene dalla prospettiva del protagonista")]
    public void Questions_and_prose_about_ranges_stay_ordinary_chat(string input) =>
        Assert.Null(ChatCharacterReferencePolicy.Parse(input, RouteKind.ChatNormal, true).Action);

    [Fact]
    public void Desktop_keeps_range_review_local_and_read_only()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Services", "ChatSession.cs"));
        int entry = view.IndexOf("&& ChatCharacterReferencePolicy.IsStoryboardSceneRangeCommand(character.Prompt)", StringComparison.Ordinal);
        Assert.True(entry >= 0);
        int next = view.IndexOf("const string narrationGain", entry, StringComparison.Ordinal);
        Assert.Contains("Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)", view[entry..next]);
        Assert.Contains("return Task.CompletedTask;", view[entry..next]);
        int begin = view.IndexOf("if (command.Operation == \"show-scenes\")", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int end = view.IndexOf("if (command.Operation == \"show-scene\")", begin, StringComparison.Ordinal);
        Assert.True(end > begin);
        string inspect = view[begin..end];
        Assert.Contains("command.Destination > board.Scenes.Count", inspect);
        Assert.Contains("DescribeStoryboardScene(board, board.Scenes[number - 1], number)", inspect);
        Assert.Contains("RecordStoryNotice", inspect);
        Assert.Contains("return;", inspect);
        Assert.DoesNotContain("await ", inspect);
        Assert.DoesNotContain("AddCharacterMessage", inspect);
    }
}
