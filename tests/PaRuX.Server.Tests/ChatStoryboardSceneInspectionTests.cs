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

    [Theory]
    [InlineData("Compare storyboard scenes 3 and 1.", "compare-scenes", 3, 1)]
    [InlineData("Confronta le scene 1 e 2 dello storyboard", "compare-scenes", 1, 2)]
    [InlineData("/character story compare-scenes 2 3", "compare-scenes", 2, 3)]
    [InlineData("Compare storyboard scenes 1 and 1", "invalid", 0, 0)]
    [InlineData("Compare storyboard scenes +1 and 2", "invalid", 0, 0)]
    [InlineData("Compare storyboard scenes 1 and 2 with a new image", "invalid", 0, 0)]
    public void Scene_pair_commands_remain_local_with_or_without_a_pin(string text, string op, int first, int second)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            var (action, local) = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin);
            Assert.Equal(ChatCharacterReferencePolicy.Story, action);
            Assert.True(ChatCharacterReferencePolicy.IsStoryboardScenePairCommand(local));
            var parsed = ChatCharacterReferencePolicy.ParseStoryCommand(local);
            Assert.Equal((op, first, second), (parsed.Operation, parsed.Number, parsed.Destination));
        }
    }

    [Theory]
    [InlineData("Compare storyboard scenes as a storytelling exercise")]
    [InlineData("Compare storyboard scenes 1 and 2?")]
    [InlineData("Confronta le scene 1 e 2 del film")]
    public void Ordinary_prose_and_questions_are_not_scene_pair_commands(string text) =>
        Assert.Null(ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, true).Action);

    [Theory]
    [InlineData("current", true)]
    [InlineData("same text", true)]
    [InlineData("changed durable prompt", false)]
    [InlineData("changed live ordering", false)]
    [InlineData("private", false)]
    [InlineData("other chat", false)]
    [InlineData("out of range", false)]
    public void Pair_projection_compares_only_differences_in_two_exact_saved_scopes(string scenario, bool allowed)
    {
        var owner = new Conversation();
        void Add(string action, string content) =>
            owner.Messages.Add(new ChatMessage { Role = "user", Content = content, MessageId = Guid.NewGuid().ToString("N"),
                CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = action,
                CharacterReferenceDigest = action == ChatCharacterReferencePolicy.Pin ? new string('a', 64) : null });
        Add(ChatCharacterReferencePolicy.Pin, "Pin");
        Add(ChatCharacterReferencePolicy.StoryStart, "Local storyboard");
        Add(ChatCharacterReferencePolicy.StoryScene, "First | Dawn | Walk");
        Add(ChatCharacterReferencePolicy.StoryScene, scenario == "same text" ? "First | Dawn | Walk" : "Second | Dawn | Run");
        string saved = System.Text.Json.JsonSerializer.Serialize(owner);
        var durable = System.Text.Json.JsonSerializer.Deserialize<Conversation>(saved)!;
        var board = ChatCharacterReferencePolicy.ReadStoryboard(owner)!;
        if (scenario == "changed durable prompt") durable.Messages[^1].Content = "Second | Noon | Run";
        if (scenario == "changed live ordering") (owner.Messages[^1], owner.Messages[^2]) = (owner.Messages[^2], owner.Messages[^1]);
        if (scenario == "private") durable.IsIncognito = true;
        if (scenario == "other chat") durable.Id = Guid.NewGuid().ToString("N");
        string liveBefore = System.Text.Json.JsonSerializer.Serialize(owner);
        string durableBefore = System.Text.Json.JsonSerializer.Serialize(durable);
        var comparison = ChatCharacterReferencePolicy.CompareSavedScenePair(owner, durable, board, 2,
            scenario == "out of range" ? 3 : 1);
        Assert.Equal(allowed, comparison is not null);
        if (scenario == "current")
        {
            Assert.NotNull(comparison);
            Assert.Equal((2, 1, "Second", "First"), (comparison.First, comparison.Second, comparison.FirstTitle, comparison.SecondTitle));
            Assert.Equal(new[]
            {
                new ChatCharacterReferencePolicy.StoryPromptDifference(ChatCharacterReferencePolicy.StoryPromptField.Title, "Second", "First"),
                new ChatCharacterReferencePolicy.StoryPromptDifference(ChatCharacterReferencePolicy.StoryPromptField.Motion, "Run", "Walk")
            }, comparison.Changes);
        }
        if (scenario == "same text") Assert.Empty(comparison!.Changes);
        Assert.Equal(liveBefore, System.Text.Json.JsonSerializer.Serialize(owner));
        Assert.Equal(durableBefore, System.Text.Json.JsonSerializer.Serialize(durable));
    }

    [Theory]
    [InlineData("Compare storyboard scene named \"First\" with scene named \"Second\".", "First", "Second")]
    [InlineData("Confronta la scena dello storyboard intitolata «L’alba 🌅» con la scena intitolata «Ritorno»", "L’alba 🌅", "Ritorno")]
    [InlineData("Compare storyboard scene named “First” with scene named “Second", "", null)]
    [InlineData("Compare storyboard scene named “First” with scene named “Second” now", "", null)]
    [InlineData("Compare storyboard scene named “First” con la scena intitolata «Second»", "", null)]
    public void Named_pair_uses_exact_quoted_titles_and_the_local_pair_gate(string text, string first, string? second)
    {
        foreach (bool hasPin in new[] { false, true })
        {
            var (action, prompt) = ChatCharacterReferencePolicy.Parse(text, RouteKind.ChatNormal, hasPin);
            Assert.Equal(ChatCharacterReferencePolicy.Story, action);
            Assert.True(ChatCharacterReferencePolicy.IsStoryboardScenePairCommand(prompt));
            var parsed = ChatCharacterReferencePolicy.ParseStoryCommand(prompt);
            Assert.Equal(second is null ? "invalid" : ChatCharacterReferencePolicy.CompareNamedStoryboardScenes, parsed.Operation);
            Assert.Equal((first, second), (parsed.Text, parsed.TargetTitle));
        }
    }

    [Theory]
    [InlineData("unique reordered", true)]
    [InlineData("duplicate canonical title", false)]
    [InlineData("same resolved scene", false)]
    [InlineData("substring", false)]
    [InlineData("changed durable prompt", false)]
    public void Named_pair_does_not_guess_positions_and_uses_the_durable_saved_board(string scenario, bool allowed)
    {
        var owner = new Conversation();
        void Add(string action, string content) =>
            owner.Messages.Add(new ChatMessage { Role = "user", Content = content, MessageId = Guid.NewGuid().ToString("N"),
                CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = action,
                CharacterReferenceDigest = action == ChatCharacterReferencePolicy.Pin ? new string('a', 64) : null });
        Add(ChatCharacterReferencePolicy.Pin, "Pin");
        Add(ChatCharacterReferencePolicy.StoryStart, "Local storyboard");
        Add(ChatCharacterReferencePolicy.StoryScene, "Départ | Noon | Run");
        Add(ChatCharacterReferencePolicy.StoryScene, "Arrivée | Dawn | Walk");
        if (scenario == "duplicate canonical title") Add(ChatCharacterReferencePolicy.StoryScene, "ARRIVE\u0301E | Night | Stay");
        var durable = System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.Serialize(owner))!;
        var board = ChatCharacterReferencePolicy.ReadStoryboard(owner)!;
        if (scenario == "changed durable prompt") durable.Messages[^1].Content = "Arrivée | Dusk | Walk";
        string before = System.Text.Json.JsonSerializer.Serialize(owner);
        string target = scenario switch { "same resolved scene" => "Arrivée", "substring" => "Dépar", _ => "Départ" };
        var (_, prompt) = ChatCharacterReferencePolicy.Parse(
            $"Compare storyboard scene named “arrive\u0301e” with scene named “{target}”", RouteKind.ChatNormal, true);
        var command = ChatCharacterReferencePolicy.ParseStoryCommand(prompt);
        var selection = ChatCharacterReferencePolicy.BindNamedStoryboardScenePair(board, command);
        var comparison = selection is { } pair
            ? ChatCharacterReferencePolicy.CompareSavedScenePair(owner, durable, board, pair.First, pair.Second)
            : null;
        Assert.Equal(allowed, comparison is not null);
        if (allowed)
        {
            Assert.NotNull(comparison);
            Assert.Equal((2, 1, "Arrivée", "Départ"), (comparison.First, comparison.Second, comparison.FirstTitle, comparison.SecondTitle));
        }
        else if (scenario != "changed durable prompt") Assert.Null(selection);
        else Assert.NotNull(selection);
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(owner));
    }

    [Fact]
    public void Scene_pair_projection_reads_exact_history_twice_and_never_opens_media_or_enters_a_turn()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "ChatSession.cs"));
        int incompatible = source.IndexOf("IsStoryboardScenePairCommand(character.Prompt)", StringComparison.Ordinal);
        int gate = source.IndexOf("Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)", incompatible, StringComparison.Ordinal);
        int start = source.IndexOf("private void ReviewSavedStoryboardScenePair", StringComparison.Ordinal);
        int end = source.IndexOf("private void RecordStoryNotice", start, StringComparison.Ordinal);
        Assert.True(incompatible >= 0 && gate > incompatible && start > gate && end > start);
        string body = source[start..end];
        Assert.Equal(2, body.Split("CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true)", StringSplitOptions.None).Length - 1);
        Assert.Contains("?.Identity != checkpoint.Identity", body);
        Assert.Contains("BindNamedStoryboardScenePair(board, command)", body);
        Assert.Contains("visit == ConversationRevision", body);
        Assert.Contains("persist: false", body);
        Assert.DoesNotContain("Persist(", body);
        Assert.DoesNotContain("RunTurnAsync", body);
        Assert.DoesNotContain("File.", body);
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
