using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class TextStoryboardPlanningTests
{
    [Theory]
    [InlineData("Review the last reorder in the text-only storyboard.", false)]
    [InlineData("Rivedi l’ultimo riordino dello storyboard testuale.", true)]
    public void Normal_chat_can_review_the_exact_last_saved_move_or_swap_without_mutating_the_story(string prompt, bool swap)
    {
        var route = Parse(prompt, RouteKind.ChatNormal);
        Assert.Equal(Story, route.Action);
        Assert.Equal(ReviewTextStoryboardReorder, ParseStoryCommand(route.Prompt).Operation);
        Assert.True(IsTextStoryboardPrompt(route.Prompt));
        Assert.Equal("invalid", ParseStoryCommand(ReviewTextStoryboardReorder + " 1").Operation);

        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Repeated|First still|First motion"));
        Apply(owner, new("scene", "Middle|Middle still|Middle motion"));
        Apply(owner, new("scene", "Repeated|Last still|Last motion"));
        Apply(owner, new(swap ? "swap" : "move", string.Empty, 1, 3));
        string json = System.Text.Json.JsonSerializer.Serialize(owner);
        var persisted = System.Text.Json.JsonSerializer.Deserialize<Conversation>(json)!;
        var board = ReadTextStoryboard(owner).Active!;
        var rows = TextStoryboardPlanning.ReviewSavedTextReorder(owner, persisted, board)!;
        Assert.Equal(swap ? new[] { (3, 1), (1, 3) } : new[] { (2, 1), (3, 2), (1, 3) },
            rows.Select(row => (row.PreviousPosition, row.CurrentPosition)));
        Assert.Equal("Repeated", rows.Last().Title);
        Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(owner));
        Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(persisted));
    }

    [Fact]
    public void Text_order_review_distinguishes_no_undo_from_a_stale_or_private_history()
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier|Still|Motion"));
        var persisted = System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.Serialize(owner))!;
        var board = ReadTextStoryboard(owner).Active!;
        Assert.Empty(TextStoryboardPlanning.ReviewSavedTextReorder(owner, persisted, board)!);
        Assert.Null(TextStoryboardPlanning.ReviewSavedTextReorder(owner, new Conversation(), board));
        persisted.IsIncognito = true;
        Assert.Null(TextStoryboardPlanning.ReviewSavedTextReorder(owner, persisted, board));
        persisted.IsIncognito = false;
        Apply(owner, new("scene", "Another|Still|Motion"));
        Assert.Null(TextStoryboardPlanning.ReviewSavedTextReorder(owner, persisted, board));
    }

    [Fact]
    public void Last_reorder_is_wired_to_an_exact_read_only_checkpoint_not_a_write_or_render()
    {
        string source = Source("ChatSession.TextStoryboard.cs");
        int begin = source.IndexOf("private void ReviewSavedTextStoryboardReorder", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string body = source[begin..source.IndexOf("private void ShowSavedTextStoryboardProgress", begin, StringComparison.Ordinal)];
        Assert.Contains("command.Operation == ReviewTextStoryboardReorder", source[..begin]);
        Assert.Contains("ConversationRevision == visit && !owner.IsIncognito", body);
        Assert.Contains("CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true)", body);
        Assert.Contains("?.Identity != checkpoint.Identity", body);
        Assert.Contains("persist: false", body);
        Assert.DoesNotContain("Messages.Add", body);
        Assert.DoesNotContain("SaveTextStoryboardPlan", body);
        Assert.DoesNotContain("RenderAsync", body);
    }

    [Theory]
    [InlineData("Find text storyboard scenes with title containing \"CAFÉ\".")]
    [InlineData("Trova scene dello storyboard testuale con titolo contenente «Cafe\u0301».")]
    public void Normal_chat_finds_duplicate_partial_title_matches_only_in_the_exact_saved_story(string prompt)
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Café north|First still|First motion"));
        Apply(owner, new("scene", "Market|Café in a prompt only|No movement"));
        Apply(owner, new("scene", "Old Cafe\u0301|Third still|Third motion"));
        string json = System.Text.Json.JsonSerializer.Serialize(owner);
        var persisted = System.Text.Json.JsonSerializer.Deserialize<Conversation>(json)!;
        var board = ReadTextStoryboard(owner).Active!;
        var route = Parse(prompt, RouteKind.ChatNormal, hasTextStoryboard: true);
        Assert.Equal(Story, route.Action);
        Assert.True(IsTextStoryboardPrompt(route.Prompt));
        var command = ParseStoryCommand(route.Prompt);
        Assert.Equal(FindTextStoryboardScenes, command.Operation);
        Assert.Equal(new[] { (1, "Café north"), (3, "Old Cafe\u0301") },
            TextStoryboardPlanning.FindSavedSceneTitles(owner, persisted, board, command.Text));
        Assert.Empty(TextStoryboardPlanning.FindSavedSceneTitles(owner, persisted, board, "cafe")!);
        Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(owner));
        Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(persisted));
    }

    [Fact]
    public void Search_refuses_missing_invalid_foreign_private_or_replaced_saved_boards_without_a_model_fallback()
    {
        const string invalid = "Find text storyboard scenes with title containing \"unterminated";
        var route = Parse(invalid, RouteKind.ChatNormal);
        Assert.Equal(Story, route.Action);
        Assert.True(IsTextStoryboardPrompt(route.Prompt));
        var command = ParseStoryCommand(route.Prompt);
        Assert.Equal(FindTextStoryboardScenes, command.Operation);
        Assert.Empty(command.Text);
        Assert.Null(Parse("Can you find text storyboard scenes with title containing a lighthouse?", RouteKind.ChatNormal).Action);

        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier|Still|Motion"));
        var persisted = System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.Serialize(owner))!;
        var board = ReadTextStoryboard(owner).Active!;
        Assert.Null(TextStoryboardPlanning.FindSavedSceneTitles(owner, persisted, board, ""));
        Assert.Null(TextStoryboardPlanning.FindSavedSceneTitles(owner, new Conversation(), board, "Pier"));
        persisted.IsIncognito = true;
        Assert.Null(TextStoryboardPlanning.FindSavedSceneTitles(owner, persisted, board, "Pier"));
        persisted.IsIncognito = false;
        Apply(owner, new(TextStoryRenameCommand, "New title"));
        Assert.Null(TextStoryboardPlanning.FindSavedSceneTitles(owner, persisted, board, "Pier"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Title_search_refuses_unnormalizable_queries_and_skips_unnormalizable_saved_titles(bool invalidQuery)
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier\uFFFE north|Still|Motion"));
        Apply(owner, new("scene", "Pier south|Still|Motion"));
        var persisted = System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.Serialize(owner))!;
        var board = ReadTextStoryboard(owner).Active!;
        Assert.Equal("Pier\uFFFE north", board.Scenes[0].Title);
        if (invalidQuery)
            Assert.Null(TextStoryboardPlanning.FindSavedSceneTitles(owner, persisted, board, "\uFFFE"));
        else
            Assert.Equal(new[] { (2, "Pier south") }, TextStoryboardPlanning.FindSavedSceneTitles(owner, persisted, board, "Pier"));
    }

    [Fact]
    public void Title_search_requires_a_fresh_local_checkpoint_and_does_not_save_or_send_any_turn()
    {
        string source = Source("ChatSession.TextStoryboard.cs");
        int begin = source.IndexOf("private void SearchSavedTextStoryboardTitles", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string body = source[begin..source.IndexOf("private void ShowSavedTextStoryboardOutline", begin, StringComparison.Ordinal)];
        Assert.Contains("command.Operation is FindTextStoryboardScenes or FindStoryboardScenes", source[..begin]);
        Assert.Contains("ConversationRevision == visit && !owner.IsIncognito", body);
        Assert.Contains("CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true)", body);
        Assert.Contains("?.Identity != checkpoint.Identity", body);
        Assert.Contains("persist: false", body);
        Assert.DoesNotContain("SaveTextStoryboard", body);
        Assert.DoesNotContain("RunTurnAsync", body);
    }

    [Theory]
    [InlineData("Show storyboard scenes 2 to 3.", 2, "Lamp", "Hill")]
    [InlineData("Mostra le scene dalla 1 alla 2 dello storyboard.", 1, "Pier", "Lamp")]
    public void Normal_chat_reads_only_the_requested_exact_saved_range(string prompt, int first, string a, string b)
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        foreach (string title in new[] { "Pier", "Lamp", "Hill" })
            Apply(owner, new("scene", $"{title}|At dawn|Track left"));
        string json = System.Text.Json.JsonSerializer.Serialize(owner);
        var persisted = System.Text.Json.JsonSerializer.Deserialize<Conversation>(json)!;
        var board = ReadTextStoryboard(owner).Active!;
        var route = Parse(prompt, RouteKind.ChatNormal, hasTextStoryboard: true);
        Assert.Equal(Story, route.Action);
        var review = TextStoryboardPlanning.ReadSavedTextSelection(owner, persisted, board, ParseStoryCommand(route.Prompt))!.Value;
        Assert.True(review.Valid);
        Assert.Equal(first, review.First);
        Assert.Equal(new[] { a, b }, review.Scenes.Select(scene => scene.Title));
        Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(owner));
        Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(persisted));
    }

    [Fact]
    public void Saved_outline_distinguishes_invalid_empty_stale_private_and_other_conversation()
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Conversation Snapshot() => System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.Serialize(owner))!;
        var empty = ReadTextStoryboard(owner).Active!;
        var emptyReview = TextStoryboardPlanning.ReadSavedTextSelection(owner, Snapshot(), empty, new("checklist", ""))!.Value;
        Assert.True(emptyReview.Valid);
        Assert.Empty(emptyReview.Scenes);
        Apply(owner, new("scene", "Pier|Still|Motion"));
        var persisted = Snapshot();
        var board = ReadTextStoryboard(owner).Active!;
        Assert.False(TextStoryboardPlanning.ReadSavedTextSelection(owner, persisted, board, new("show-scenes", "", 2, 1))!.Value.Valid);
        Assert.False(TextStoryboardPlanning.ReadSavedTextSelection(owner, persisted, board, new("show-scenes", "", 1, 2))!.Value.Valid);
        var number = new StoryCommand("show-scene", "", 1);
        Assert.Equal("Still", Assert.Single(TextStoryboardPlanning.ReadSavedTextSelection(owner, persisted, board, number)!.Value.Scenes).Still);
        Assert.Null(TextStoryboardPlanning.ReadSavedTextSelection(owner, new Conversation(), board, number));
        persisted.IsIncognito = true;
        Assert.Null(TextStoryboardPlanning.ReadSavedTextSelection(owner, persisted, board, number));
        persisted.IsIncognito = false;
        Apply(owner, new(TextStoryRenameCommand, "New title"));
        Assert.Null(TextStoryboardPlanning.ReadSavedTextSelection(owner, persisted, board, number));
    }

    [Fact]
    public void Existing_outline_actions_require_an_exact_read_only_checkpoint_and_never_run_a_model()
    {
        string source = Source("ChatSession.TextStoryboard.cs");
        int begin = source.IndexOf("private void ShowSavedTextStoryboardOutline", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string body = source[begin..source.IndexOf("private void ShowSavedTextStoryboardProgress", begin, StringComparison.Ordinal)];
        Assert.Contains("ShowSavedTextStoryboardOutline(owner, visit, plan, command)", source[..begin]);
        Assert.Contains("ConversationRevision == visit && !owner.IsIncognito", body);
        Assert.Contains("CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true)", body);
        Assert.Contains("ReadSavedTextSelection(owner, checkpoint.Conversation, board, command)", body);
        Assert.Contains("?.Identity != checkpoint.Identity", body);
        Assert.Contains("persist: false", body);
        Assert.DoesNotContain("SaveTextStoryboard", body);
        Assert.DoesNotContain("RunTurnAsync", body);
    }

    [Theory]
    [InlineData("Show storyboard progress?", 0)]
    [InlineData("Mostra l’avanzamento dello storyboard.", 3)]
    [InlineData("Mostra l'avanzamento dello storyboard", MaximumScenes)]
    public void Normal_chat_reports_written_scenes_and_free_slots_only_for_the_exact_saved_text_board(string prompt, int count)
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        for (int i = 0; i < count; i++) Apply(owner, new("scene", $"Pier {i}|Still|Track left"));
        string json = System.Text.Json.JsonSerializer.Serialize(owner);
        var persisted = System.Text.Json.JsonSerializer.Deserialize<Conversation>(json)!;
        var board = ReadTextStoryboard(owner).Active!;
        var route = Parse(prompt, RouteKind.ChatNormal, hasTextStoryboard: true);
        Assert.Equal(Story, route.Action);
        Assert.Equal(ShowStoryboardProgress, ParseStoryCommand(route.Prompt).Operation);
        Assert.Equal((count, MaximumScenes - count), TextStoryboardPlanning.ReadSavedTextProgress(owner, persisted, board));
        Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(owner));
        Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(persisted));
        persisted.IsIncognito = true;
        Assert.Null(TextStoryboardPlanning.ReadSavedTextProgress(owner, persisted, board));
        persisted.IsIncognito = false;
        Apply(owner, new(TextStoryRenameCommand, "New title"));
        Assert.Null(TextStoryboardPlanning.ReadSavedTextProgress(owner, persisted, board));
    }

    [Fact]
    public void Text_progress_stays_in_existing_general_chat_and_rechecks_saved_identity_without_saving()
    {
        string source = Source("ChatSession.TextStoryboard.cs");
        int begin = source.IndexOf("private void ShowSavedTextStoryboardProgress", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string body = source[begin..source.IndexOf("private void CompareSavedTextStoryboardScenes", begin, StringComparison.Ordinal)];
        Assert.Contains("command.Operation == ShowStoryboardProgress", source[..begin]);
        Assert.Contains("ConversationRevision == visit && !owner.IsIncognito", body);
        Assert.Contains("ReadSavedTextProgress(owner, checkpoint.Conversation, board)", body);
        Assert.Contains("?.Identity != checkpoint.Identity", body);
        Assert.Contains("persist: false", body);
        Assert.DoesNotContain("SaveTextStoryboard", body);
        Assert.DoesNotContain("RunTurnAsync", body);
    }

    [Theory]
    [InlineData("Compare storyboard scenes 1 and 2.")]
    [InlineData("Confronta le scene 1 e 2 dello storyboard.")]
    [InlineData("Compare storyboard scene named \"Pier\" with scene named \"Lamp\".")]
    [InlineData("Confronta la scena dello storyboard intitolata «Pier» con la scena intitolata «Lamp».")]
    public void Normal_chat_compares_two_exact_saved_text_scenes_without_mutating_them(string prompt)
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier|Still at dawn|Track left"));
        Apply(owner, new("scene", "Lamp|Dark metal|Track left"));
        string json = System.Text.Json.JsonSerializer.Serialize(owner);
        var persisted = System.Text.Json.JsonSerializer.Deserialize<Conversation>(json)!;
        var board = ReadTextStoryboard(owner).Active!;
        var route = Parse(prompt, RouteKind.ChatNormal, hasTextStoryboard: true);
        Assert.Equal(Story, route.Action);
        Assert.True(IsStoryboardScenePairCommand(route.Prompt));

        var pair = Assert.IsType<StoryScenePairComparison>(
            TextStoryboardPlanning.CompareSavedTextScenePair(owner, persisted, board, ParseStoryCommand(route.Prompt)));
        Assert.Equal((1, 2, "Pier", "Lamp"), (pair.First, pair.Second, pair.FirstTitle, pair.SecondTitle));
        Assert.Equal(new[]
        {
            new StoryPromptDifference(StoryPromptField.Title, "Pier", "Lamp"),
            new StoryPromptDifference(StoryPromptField.Still, "Still at dawn", "Dark metal")
        }, pair.Changes);
        Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(owner));
        Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(persisted));
    }

    [Fact]
    public void Saved_pair_refuses_ambiguous_stale_foreign_private_or_invalid_targets()
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier|A|Track left"));
        Apply(owner, new("scene", "PIER|B|Track left"));
        Apply(owner, new("scene", "Lamp|C|Track left"));
        var persisted = System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.Serialize(owner))!;
        var board = ReadTextStoryboard(owner).Active!;
        StoryScenePairComparison? Read(StoryCommand cmd) =>
            TextStoryboardPlanning.CompareSavedTextScenePair(owner, persisted, board, cmd);
        Assert.Null(Read(new(CompareNamedStoryboardScenes, "Pier", TargetTitle: "Lamp")));
        Assert.Null(Read(new(CompareStoryboardScenes, "", 1, 1)));
        Assert.Null(Read(new(CompareStoryboardScenes, "", 1, 7)));
        Assert.NotNull(Read(new(CompareStoryboardScenes, "", 1, 2)));

        var originalId = persisted.Id;
        persisted.Id = Id();
        Assert.Null(Read(new(CompareStoryboardScenes, "", 1, 2)));
        persisted.Id = originalId;
        persisted.IsIncognito = true;
        Assert.Null(Read(new(CompareStoryboardScenes, "", 1, 2)));
        persisted.IsIncognito = false;
        Apply(owner, new("edit-motion", "A different movement", 1));
        Assert.Null(Read(new(CompareStoryboardScenes, "", 1, 2)));
    }

    [Fact]
    public void Text_pair_dispatch_rechecks_saved_identity_before_read_only_display()
    {
        string source = Source("ChatSession.TextStoryboard.cs");
        int begin = source.IndexOf("private void CompareSavedTextStoryboardScenes", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string body = source[begin..source.IndexOf("private void InspectSavedTextStoryboardScene", begin, StringComparison.Ordinal)];
        Assert.Contains("CompareStoryboardScenes or CompareNamedStoryboardScenes", source[..begin]);
        Assert.Contains("ConversationRevision == visit && !owner.IsIncognito", body);
        Assert.Contains("CompareSavedTextScenePair(owner, checkpoint.Conversation, board, command)", body);
        Assert.Contains("?.Identity != checkpoint.Identity", body);
        Assert.Contains("persist: false", body);
        Assert.DoesNotContain("SaveTextStoryboard", body);
        Assert.DoesNotContain("RunTurnAsync", body);
    }

    [Theory]
    [InlineData("Show storyboard scene named \"Pier\".")]
    [InlineData("Mostra la scena dello storyboard intitolata «Pier».")]
    public void Normal_chat_can_inspect_the_exact_saved_text_scene_by_title_without_mutation(string prompt)
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier|Still at dawn|Track left"));
        Apply(owner, new("scene", "Lamp|Different still|Hold"));
        string json = System.Text.Json.JsonSerializer.Serialize(owner);
        var persisted = System.Text.Json.JsonSerializer.Deserialize<Conversation>(json)!;
        var board = ReadTextStoryboard(owner).Active!;
        var route = Parse(prompt, RouteKind.ChatNormal, hasTextStoryboard: true);
        Assert.Equal(Story, route.Action);
        var command = ParseStoryCommand(route.Prompt);
        Assert.True(IsNamedStoryboardSceneInspection(command.Operation));

        var result = TextStoryboardPlanning.InspectSavedSceneByTitle(owner, persisted, board, command.Text)!.Value;
        Assert.Equal(new[] { 1 }, result.Matches);
        Assert.Equal(board.Scenes[0], result.Scene);
        Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(owner));
        Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(persisted));
    }

    [Fact]
    public void Saved_title_inspection_never_picks_duplicate_missing_or_stale_text()
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier|First still|Track left"));
        Apply(owner, new("scene", "PIER|Different still|Hold"));
        var persisted = System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.Serialize(owner))!;
        var board = ReadTextStoryboard(owner).Active!;
        var duplicate = TextStoryboardPlanning.InspectSavedSceneByTitle(owner, persisted, board, "Pier")!.Value;
        Assert.Equal(new[] { 1, 2 }, duplicate.Matches);
        Assert.Null(duplicate.Scene);
        var missing = TextStoryboardPlanning.InspectSavedSceneByTitle(owner, persisted, board, "Pie")!.Value;
        Assert.Empty(missing.Matches);
        Assert.Null(missing.Scene);

        Apply(owner, new("edit-motion", "A different movement", 1));
        Assert.Null(TextStoryboardPlanning.InspectSavedSceneByTitle(owner, persisted, board, "Pier"));
        var originalId = persisted.Id;
        persisted.Id = Id();
        Assert.Null(TextStoryboardPlanning.InspectSavedSceneByTitle(owner, persisted, board, "Pier"));
        persisted.Id = originalId;
        persisted.IsIncognito = true;
        Assert.Null(TextStoryboardPlanning.InspectSavedSceneByTitle(owner, persisted, board, "Pier"));
    }

    [Fact]
    public void Named_text_scene_read_requires_the_owned_exact_checkpoint_and_never_renders_or_saves()
    {
        string source = Source("ChatSession.TextStoryboard.cs");
        int begin = source.IndexOf("private void InspectSavedTextStoryboardScene", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string body = source[begin..source.IndexOf("private void CompareSavedTextStoryboardPromptEdit", begin, StringComparison.Ordinal)];
        Assert.Contains("IsNamedStoryboardSceneInspection(command.Operation)", source[..begin]);
        Assert.Contains("ConversationRevision == visit && !owner.IsIncognito", body);
        Assert.Contains("CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true)", body);
        Assert.Contains("MatchesNamedStoryboardEditableHistory(owner, checkpoint)", body);
        Assert.Contains("checkpoint.Conversation, board, title", body);
        Assert.Contains("persist: false", body);
        Assert.DoesNotContain("SaveTextStoryboard", body);
        Assert.DoesNotContain("RunTurnAsync", body);
    }

    [Theory]
    [InlineData("Start a storyboard: After the storm", "After the storm")]
    [InlineData("Inizia uno storyboard: Dopo il temporale", "Dopo il temporale")]
    public void Start_accepts_exact_EN_and_IT_text_without_a_pin(string prompt, string title)
    {
        var route = Parse(prompt, RouteKind.ChatNormal);
        Assert.Equal(Story, route.Action);
        Assert.Equal(("plan-start", title), (ParseStoryCommand(route.Prompt).Operation, ParseStoryCommand(route.Prompt).Text));
        Assert.Null(Parse("Can I " + prompt, RouteKind.ChatNormal).Action);
        Assert.Null(Parse("Add storyboard scene: One | Still | Move", RouteKind.ChatNormal).Action);
        Assert.Equal(Story, Parse("Add storyboard scene: One | Still | Move", RouteKind.ChatNormal,
            hasTextStoryboard: true).Action);
    }

    [Theory]
    [InlineData("Rename the text-only storyboard: The blue harbor", "The blue harbor")]
    [InlineData("Rinomina lo storyboard testuale: Il porto blu", "Il porto blu")]
    public void Whole_text_story_title_can_change_in_normal_chat_without_touching_scenes_or_order_undo(string prompt, string title)
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier|The old pier|Tracking left"));
        Apply(owner, new("scene", "Light|Lighthouse at dawn|Static"));
        Apply(owner, new("move", "", 2, 1));
        var before = ReadTextStoryboard(owner).Active!;
        Assert.NotNull(before.UndoMove);

        var route = Parse(prompt, RouteKind.ChatNormal, hasTextStoryboard: true);
        Assert.Equal(Story, route.Action);
        Assert.Equal("plan-rename", ParseStoryCommand(route.Prompt).Operation);
        Apply(owner, ParseStoryCommand(route.Prompt));
        var after = ReadTextStoryboard(owner).Active!;
        Assert.Equal(title, after.Title);
        Assert.Equal(before.ScopeId, after.ScopeId);
        Assert.Equal(before.Scenes, after.Scenes);
        Assert.Equal(before.UndoMove, after.UndoMove);
        Assert.True(IsLocalTurn(owner.Messages[^2]));
        Assert.True(IsStoryTurn(owner.Messages[^2]));
        Assert.Null(ReadStoryboard(owner));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, ParseStoryCommand(route.Prompt), Id()));

        Apply(owner, new("undo-move", ""));
        Apply(owner, new("plan-close", ""));
        var reopened = System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.Serialize(owner))!;
        Apply(reopened, new("plan-reopen", ""));
        Assert.Equal(title, ReadTextStoryboard(reopened).Active!.Title);
        Assert.Equal(new[] { "Pier", "Light" }, ReadTextStoryboard(reopened).Active!.Scenes.Select(x => x.Title));
    }

    [Theory]
    [InlineData("Insert before storyboard scene 2: Fog | Dense fog over the pier | Dolly in")]
    [InlineData("Inserisci prima della scena 2 dello storyboard: Fog | Dense fog over the pier | Dolly in")]
    public void Text_story_inserts_a_new_scene_before_the_exact_anchor_in_normal_chat(string prompt)
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier|The old pier|Tracking left"));
        Apply(owner, new("scene", "Light|Lighthouse at dawn|Static"));
        Apply(owner, new("plan-close", ""));
        Apply(owner, new("plan-reopen", ""));
        var before = ReadTextStoryboard(owner).Active!;

        var route = Parse(prompt, RouteKind.ChatNormal, hasTextStoryboard: true);
        Assert.Equal(Story, route.Action);
        var command = ParseStoryCommand(route.Prompt);
        Assert.Equal(("insert", 2), (command.Operation, command.Number));
        Apply(owner, command);

        var reloaded = System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.Serialize(owner))!;
        var after = ReadTextStoryboard(reloaded).Active!;
        var marker = reloaded.Messages[^2];
        Assert.Equal("Outline", after.Title);
        Assert.Equal(new[] { "Pier", "Fog", "Light" }, after.Scenes.Select(x => x.Title));
        Assert.Equal(before.Scenes[0], after.Scenes[0]);
        Assert.Equal(before.Scenes[1], after.Scenes[2]);
        Assert.Equal(new Scene(marker.MessageId!, marker.MessageId!, "Fog", "Dense fog over the pier", "Dolly in"),
            after.Scenes[1]);
        Assert.Equal(StoryInsert, marker.CharacterReferenceAction);
        Assert.True(IsLocalTurn(marker));
        Assert.True(IsStoryTurn(marker));
        Assert.Equal(before.Scenes[1].Id, marker.CharacterStorySceneId);
        Assert.Equal(before.Scenes[1].RevisionId, marker.CharacterStoryInsertion!.AnchorRevision);
        Assert.Equal(before.ReopenedById, marker.CharacterStoryLifecycleParentId);
        Assert.Empty(marker.Attachments);
        Assert.Null(marker.CharacterReferenceDigest);
        Assert.Null(ReadStoryboard(reloaded));
    }

    [Fact]
    public void Text_story_insert_refuses_changed_revisions_and_absent_anchors()
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier|Still|Move"));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("insert", "Fog|Still|Move", 2), Id()));
        var review = Assert.IsType<TextStoryboardPlanning.Mutation>(
            TextStoryboardPlanning.Prepare(owner, new("insert", "Fog|Still|Move", 1), Id()));
        Apply(owner, new("edit-motion", "A different movement", 1));
        Assert.False(TextStoryboardPlanning.MatchesPredecessor(owner, review));
        owner.Messages.Add(review.Marker);
        Assert.Equal("Pier", Assert.Single(ReadTextStoryboard(owner).Active!.Scenes).Title);
    }

    [Theory]
    [InlineData("Compare the last storyboard prompt edit.")]
    [InlineData("Confronta l’ultima modifica dei prompt dello storyboard")]
    public void Normal_chat_compares_only_the_exact_saved_text_story_prompt_fields(string prompt)
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier|Old pier at dawn|Pan left"));
        Apply(owner, new("scene", "Light|Lighthouse|Static"));
        Apply(owner, new("edit", "Jetty|Old pier at dawn|Push in", 1));
        var review = ReadTextStoryboard(owner).Active!;
        string before = System.Text.Json.JsonSerializer.Serialize(owner);
        var persisted = System.Text.Json.JsonSerializer.Deserialize<Conversation>(before)!;
        var route = Parse(prompt, RouteKind.ChatNormal, hasTextStoryboard: true);
        Assert.Equal(Story, route.Action);
        Assert.Equal(ComparePromptEdit, ParseStoryCommand(route.Prompt).Operation);

        var comparison = Assert.IsType<StoryPromptComparison>(
            TextStoryboardPlanning.CompareSavedPromptEdit(owner, persisted, review));
        Assert.Equal(("Jetty", 1), (comparison.Title, comparison.Number));
        Assert.Equal(new[]
        {
            new StoryPromptDifference(StoryPromptField.Title, "Pier", "Jetty"),
            new StoryPromptDifference(StoryPromptField.Motion, "Pan left", "Push in")
        }, comparison.Changes);
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(owner));
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(persisted));
    }

    [Fact]
    public void Comparison_never_uses_an_unsaved_retired_or_another_chats_text_edit()
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier|Old pier|Still"));
        var persisted = System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.Serialize(owner))!;
        Apply(owner, new("edit-still", "New pier", 1));
        var review = ReadTextStoryboard(owner).Active!;
        Assert.Null(TextStoryboardPlanning.CompareSavedPromptEdit(owner, persisted, review));

        persisted = System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.Serialize(owner))!;
        persisted.IsIncognito = true;
        Assert.Null(TextStoryboardPlanning.CompareSavedPromptEdit(owner, persisted, review));
        persisted.IsIncognito = false;
        string originalId = persisted.Id;
        persisted.Id = Id();
        Assert.Null(TextStoryboardPlanning.CompareSavedPromptEdit(owner, persisted, review));
        persisted.Id = originalId;
        Apply(owner, new("plan-close", ""));
        Apply(owner, new("plan-reopen", ""));
        Assert.Null(TextStoryboardPlanning.CompareSavedPromptEdit(owner, persisted, review));
    }

    [Theory]
    [InlineData("Undo the last scene prompt edit in the text-only storyboard.", "plan-undo-prompt-edit")]
    [InlineData("Annulla l’ultima modifica dei prompt nello storyboard testuale", "plan-undo-prompt-edit")]
    [InlineData("Undo the last storyboard prompt edit", "undo-prompt-edit")]
    public void Text_only_prompt_undo_restores_exact_text_as_a_new_revision(string prompt, string operation)
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier|The old pier|Tracking left"));
        Apply(owner, new("scene", "Light|Lighthouse at dawn|Static"));
        var original = ReadTextStoryboard(owner).Active!;
        Apply(owner, new("edit-motion", "A different movement", 1));
        Apply(owner, new("plan-rename", "Renamed storyboard")); // This does not retire the scene edit.
        var edited = ReadTextStoryboard(owner).Active!;

        var route = Parse(prompt, RouteKind.ChatNormal, hasTextStoryboard: true);
        Assert.Equal(Story, route.Action);
        Assert.Equal(operation, ParseStoryCommand(route.Prompt).Operation);
        Apply(owner, ParseStoryCommand(route.Prompt));
        var reloaded = System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.Serialize(owner))!;
        var restored = ReadTextStoryboard(reloaded).Active!;
        var marker = reloaded.Messages[^2];
        Assert.Equal(StoryTextUndoPromptEdit, marker.CharacterReferenceAction);
        Assert.True(IsLocalTurn(marker));
        Assert.True(IsStoryTurn(marker));
        Assert.Equal(edited.Scenes[0].RevisionId, marker.CharacterStoryPromptEditId);
        Assert.Equal(original.Scenes[0] with { RevisionId = marker.MessageId! }, restored.Scenes[0]);
        Assert.Equal(original.Scenes[1], restored.Scenes[1]);
        Assert.Equal(edited.Title, restored.Title);
        Assert.Equal(edited.ScopeId, restored.ScopeId);
        Assert.Null(restored.UndoPromptEdit);
        Assert.Null(marker.CharacterReferenceDigest);
        Assert.Empty(marker.Attachments);
        Assert.Null(ReadStoryboard(reloaded));
        Assert.Null(TextStoryboardPlanning.Prepare(reloaded, ParseStoryCommand(route.Prompt), Id()));
    }

    [Fact]
    public void A_pending_text_undo_fails_closed_after_changes_or_with_the_wrong_exact_marker()
    {
        var owner = new Conversation();
        var route = Parse("Undo the last scene prompt edit in the text-only storyboard", RouteKind.ChatNormal);
        Assert.Equal(Story, route.Action); // No text plan still yields a local refusal.
        Assert.True(IsTextStoryboardPrompt(route.Prompt));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, ParseStoryCommand(route.Prompt), Id()));
        Assert.Null(Parse("Can I undo the last scene prompt edit in the text-only storyboard?", RouteKind.ChatNormal).Action);
        var pinned = Parse("Undo the last storyboard prompt edit", RouteKind.ChatNormal, hasPin: true);
        Assert.Equal("undo-prompt-edit", pinned.Prompt); // Existing pinned route remains distinct.

        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier|First still|Move"));
        Apply(owner, new("edit-still", "Second still", 1));
        var review = Assert.IsType<TextStoryboardPlanning.Mutation>(
            TextStoryboardPlanning.Prepare(owner, ParseStoryCommand(route.Prompt), Id()));
        Apply(owner, new("edit-still", "Third still", 1));
        Assert.False(TextStoryboardPlanning.MatchesPredecessor(owner, review));
        owner.Messages.Add(review.Marker);
        Assert.Equal("Third still", ReadTextStoryboard(owner).Active!.Scenes[0].Still);

        var newer = Assert.IsType<TextStoryboardPlanning.Mutation>(
            TextStoryboardPlanning.Prepare(owner, ParseStoryCommand(route.Prompt), Id()));
        Apply(owner, new("plan-close", ""));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, ParseStoryCommand(route.Prompt), Id()));
        Apply(owner, new("plan-reopen", ""));
        owner.Messages.Add(newer.Marker); // Delayed marker from the former activation.
        Assert.Equal("Third still", ReadTextStoryboard(owner).Active!.Scenes[0].Still);
        Assert.Null(TextStoryboardPlanning.Prepare(owner, ParseStoryCommand(route.Prompt), Id()));
    }

    [Theory]
    [InlineData("pinned-action")]
    [InlineData("pin-digest")]
    [InlineData("other-revision")]
    [InlineData("wrong-owner")]
    public void Untrusted_text_undo_marker_cannot_replace_the_current_prompt(string change)
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier|First still|Move"));
        Apply(owner, new("edit-still", "Second still", 1));
        var undo = Assert.IsType<TextStoryboardPlanning.Mutation>(
            TextStoryboardPlanning.Prepare(owner, new(TextStoryUndoPromptCommand, ""), Id()));
        switch (change)
        {
            case "pinned-action": undo.Marker.CharacterReferenceAction = StoryUndoPromptEdit; break;
            case "pin-digest": undo.Marker.CharacterReferenceDigest = new string('a', 64); break;
            case "other-revision": undo.Marker.CharacterStoryPromptEditId = Id(); break;
            case "wrong-owner": undo.Marker.CharacterReferenceOwnerId = Id(); break;
        }
        owner.Messages.Add(undo.Marker);
        owner.Messages.Add(new ChatMessage { Role = "assistant", Content = "Text only.",
            CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = StorySummary });
        Assert.False(TextStoryboardPlanning.MatchesSuccessor(owner, undo));
        Assert.Equal("Second still", ReadTextStoryboard(owner).Active!.Scenes[0].Still);
    }

    [Fact]
    public void Text_board_rename_refuses_absent_closed_old_activation_and_foreign_marker()
    {
        var owner = new Conversation();
        var route = Parse("Rename the text-only storyboard: New title", RouteKind.ChatNormal);
        Assert.Equal(Story, route.Action); // Exact request still stays local without a plan.
        var command = ParseStoryCommand(route.Prompt);
        Assert.Null(TextStoryboardPlanning.Prepare(owner, command, Id()));
        Apply(owner, new("plan-start", "Old title"));
        var old = Assert.IsType<TextStoryboardPlanning.Mutation>(TextStoryboardPlanning.Prepare(owner, command, Id()));
        Apply(owner, new("plan-close", ""));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, command, Id()));
        Apply(owner, new("plan-reopen", ""));
        Assert.False(TextStoryboardPlanning.MatchesPredecessor(owner, old));
        owner.Messages.Add(old.Marker); // Delayed marker from the former activation.
        Assert.Equal("Old title", ReadTextStoryboard(owner).Active!.Title);
        var fresh = Assert.IsType<TextStoryboardPlanning.Mutation>(TextStoryboardPlanning.Prepare(owner, command, Id()));
        fresh.Marker.CharacterReferenceOwnerId = Id();
        owner.Messages.Add(fresh.Marker);
        Assert.Equal("Old title", ReadTextStoryboard(owner).Active!.Title);
        Assert.Null(Parse("Can I rename the text-only storyboard: Just asking?", RouteKind.ChatNormal).Action);
    }

    [Theory]
    [InlineData("Rename the text-only storyboard:")]
    [InlineData("Rinomina lo storyboard testuale: prima\ndopo")]
    public void Malformed_explicit_text_board_rename_does_not_fall_through_to_inference_or_media(string prompt)
    {
        var route = Parse(prompt, RouteKind.ChatNormal, hasPin: true);
        Assert.Equal(Story, route.Action);
        Assert.True(IsTextStoryboardPrompt(route.Prompt));
        Assert.Equal("invalid", ParseStoryCommand(route.Prompt).Operation);
    }

    [Fact]
    public void Draft_start_add_edit_move_close_and_reopen_keep_one_scope_and_never_form_a_media_board()
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "After the storm"));
        var first = ReadTextStoryboard(owner).Active!;
        Apply(owner, new("scene", "Pier|The old pier|Tracking left"));
        Apply(owner, new("scene", "Light|Lighthouse at dawn|Static"));
        var second = ReadTextStoryboard(owner).Active!;
        Apply(owner, new("edit", "Pier|The old pier in fog|Tracking left", 1));
        Assert.NotEqual(second.Scenes[0].RevisionId, ReadTextStoryboard(owner).Active!.Scenes[0].RevisionId);
        Assert.Equal(second.Scenes[0].Id, ReadTextStoryboard(owner).Active!.Scenes[0].Id);
        Apply(owner, new("move", "", 2, 1));
        Assert.Equal(new[] { "Light", "Pier" }, ReadTextStoryboard(owner).Active!.Scenes.Select(x => x.Title));
        Apply(owner, new("plan-close", ""));
        Assert.Null(ReadTextStoryboard(owner).Active);
        Assert.Null(PrepareStoryboardReopen(owner));
        Assert.Equal(first.ScopeId, ReadTextStoryboard(owner).Closed!.ScopeId);
        Apply(owner, new("plan-reopen", ""));
        Assert.Equal(first.ScopeId, ReadTextStoryboard(owner).Active!.ScopeId);
        Assert.Equal(2, ReadTextStoryboard(owner).Active!.Scenes.Count);
        Assert.Null(ReadStoryboard(owner));
    }

    [Theory]
    [InlineData("Swap storyboard scenes named \"Épilogue\" and \"Pier\".")]
    [InlineData("Scambia le scene dello storyboard intitolate «Épilogue» e «Pier».")]
    public void Named_swap_uses_both_exact_titles_and_undo_preserves_every_scene_identity(string prompt)
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "After the storm"));
        Apply(owner, new("scene", "Pier|The old pier|Tracking left"));
        Apply(owner, new("scene", "Light|Lighthouse at dawn|Static"));
        Apply(owner, new("scene", "Épilogue|Warm window|Pull away"));
        var before = ReadTextStoryboard(owner).Active!;
        var route = Parse(prompt, RouteKind.ChatNormal, hasTextStoryboard: true);
        Assert.Equal(Story, route.Action);
        var command = ParseStoryCommand(route.Prompt);
        Assert.Equal(SwapNamedStoryboardScenes, command.Operation);
        Assert.Equal((3, 1), BindNamedStoryboardSwap(before, command));
        Apply(owner, command);
        Assert.Equal(new[] { before.Scenes[2], before.Scenes[1], before.Scenes[0] }, ReadTextStoryboard(owner).Active!.Scenes);
        Apply(owner, new("undo-move", ""));
        Assert.Equal(before.Scenes, ReadTextStoryboard(owner).Active!.Scenes);
    }

    [Fact]
    public void Named_swap_refuses_duplicate_same_missing_and_malformed_targets_without_number_fallback()
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "After the storm"));
        Apply(owner, new("scene", "Pier|The old pier|Tracking left"));
        Apply(owner, new("scene", "Light|Lighthouse at dawn|Static"));
        Apply(owner, new("scene", "Pier|The new pier|Pull away"));
        var before = ReadTextStoryboard(owner).Active!;
        foreach (string prompt in new[]
        {
            "Swap storyboard scenes named \"Pier\" and \"Light\".",
            "Swap storyboard scenes named \"Light\" and \"Light\".",
            "Swap storyboard scenes named \"Light\" and \"Unknown\".",
            "Swap storyboard scenes named \"Light\" and scene 1."
        })
        {
            var route = Parse(prompt, RouteKind.ChatNormal, hasTextStoryboard: true);
            Assert.Equal(Story, route.Action);
            var command = ParseStoryCommand(route.Prompt);
            Assert.Null(BindNamedStoryboardSwap(before, command));
            Assert.Null(TextStoryboardPlanning.Prepare(owner, command, Id()));
        }
        Assert.Equal(before.Scenes, ReadTextStoryboard(owner).Active!.Scenes);
        Assert.Null(Parse("Can I swap storyboard scenes named \"Pier\" and \"Light\"?", RouteKind.ChatNormal).Action);
        Assert.Null(Parse("Swap storyboard scenes named \"Pier\" and \"Light\"?", RouteKind.ChatNormal).Action);
    }

    [Theory]
    [InlineData("Remove scene 2 from the storyboard", "Restore the last removed storyboard scene")]
    [InlineData("Rimuovi la scena 2 dallo storyboard", "Ripristina l’ultima scena rimossa dallo storyboard")]
    public void Text_only_remove_and_exact_restore_keep_the_original_revision_and_order(string remove, string restore)
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "After the storm"));
        Apply(owner, new("scene", "Pier|The old pier|Tracking left"));
        Apply(owner, new("scene", "Light|Lighthouse at dawn|Static"));
        Apply(owner, new("scene", "Home|Warm window|Pull away"));
        var before = ReadTextStoryboard(owner).Active!;
        var removal = Parse(remove, RouteKind.ChatNormal, hasTextStoryboard: true);
        Assert.Equal(Story, removal.Action);
        Apply(owner, ParseStoryCommand(removal.Prompt));
        var removed = ReadTextStoryboard(owner).Active!;
        Assert.Equal(new[] { before.Scenes[0], before.Scenes[2] }, removed.Scenes);
        Assert.Equal(before.Scenes[1], removed.UndoRemoval!.Scene);
        Apply(owner, new("plan-close", ""));
        Apply(owner, new("plan-reopen", ""));
        var restoration = Parse(restore, RouteKind.ChatNormal, hasTextStoryboard: true);
        Assert.Equal(Story, restoration.Action);
        Apply(owner, ParseStoryCommand(restoration.Prompt));
        var restored = ReadTextStoryboard(owner).Active!;
        Assert.Equal(before.Scenes, restored.Scenes);
        Assert.Equal(before.ScopeId, restored.ScopeId);
        Assert.Null(restored.UndoRemoval);
        Assert.Null(ReadStoryboard(owner));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("restore", ""), Id()));
    }

    [Theory]
    [InlineData("Duplicate storyboard scene 1", 3)]
    [InlineData("Duplica la scena 1 dello storyboard", 3)]
    [InlineData("Duplicate storyboard scene 1 before scene 2.", 2)]
    [InlineData("Duplica la scena 1 dello storyboard prima della scena 1", 1)]
    public void Text_only_duplicate_copies_only_saved_text_with_a_new_identity_at_the_requested_position(string prompt, int position)
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier|The old pier|Tracking left"));
        Apply(owner, new("scene", "Light|Lighthouse at dawn|Static"));
        Apply(owner, new("plan-close", ""));
        Apply(owner, new("plan-reopen", ""));
        var before = ReadTextStoryboard(owner).Active!;
        var route = Parse(prompt, RouteKind.ChatNormal, hasTextStoryboard: true);
        Assert.Equal(Story, route.Action);
        Apply(owner, ParseStoryCommand(route.Prompt));
        var reopened = System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.Serialize(owner))!;
        var after = ReadTextStoryboard(reopened).Active!;
        var copied = after.Scenes[position - 1];
        Assert.Equal((before.Scenes[0].Title, before.Scenes[0].Still, before.Scenes[0].Motion),
            (copied.Title, copied.Still, copied.Motion));
        Assert.DoesNotContain(after.Scenes.Where(s => s != copied), s => s.Id == copied.Id || s.RevisionId == copied.RevisionId);
        Assert.Null(copied.StillLineage);
        Assert.Null(copied.StillAnchor);
        Assert.Equal(before.Scenes, after.Scenes.Where((_, index) => index != position - 1));
        Assert.Equal(before.ReopenedById, after.ReopenedById);
        Assert.Equal(before.ScopeId, after.ScopeId);
        Assert.Empty(owner.Messages[^2].Attachments);
        Assert.Null(owner.Messages[^2].CharacterReferenceDigest);
        Assert.Null(ReadStoryboard(owner));
    }

    [Theory]
    [InlineData("Swap storyboard scenes 1 and 3", "Undo the last storyboard move")]
    [InlineData("Scambia le scene 3 e 1 dello storyboard", "Annulla l’ultimo spostamento dello storyboard")]
    public void Text_only_swap_and_undo_survive_serialization_and_preserve_every_scene(string swap, string undo)
    {
        var owner = ArrangementFixture();
        var before = ReadTextStoryboard(owner).Active!;
        var swapRoute = Parse(swap, RouteKind.ChatNormal, hasTextStoryboard: true);
        Assert.Equal(Story, swapRoute.Action);
        Apply(owner, ParseStoryCommand(swapRoute.Prompt));
        owner = System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.Serialize(owner))!;
        var swapped = ReadTextStoryboard(owner).Active!;
        Assert.Equal(new[] { before.Scenes[2], before.Scenes[1], before.Scenes[0] }, swapped.Scenes);
        Assert.NotNull(swapped.UndoMove?.SwapPartner);
        Assert.Empty(owner.Messages[^2].Attachments);
        Assert.Null(owner.Messages[^2].CharacterReferenceDigest);
        var undoRoute = Parse(undo, RouteKind.ChatNormal, hasTextStoryboard: true);
        Assert.Equal(Story, undoRoute.Action);
        Apply(owner, ParseStoryCommand(undoRoute.Prompt));
        var restored = ReadTextStoryboard(owner).Active!;
        Assert.Equal(before.Scenes, restored.Scenes);
        Assert.Equal(before.ScopeId, restored.ScopeId);
        Assert.Null(restored.UndoMove);
        Assert.Null(ReadStoryboard(owner));
    }

    [Fact]
    public void Text_only_undo_can_restore_an_existing_move_but_not_after_a_scene_edit()
    {
        var owner = ArrangementFixture();
        var before = ReadTextStoryboard(owner).Active!.Scenes;
        Apply(owner, new("move", "", 1, 3));
        Apply(owner, new("undo-move", ""));
        Assert.Equal(before, ReadTextStoryboard(owner).Active!.Scenes);
        Apply(owner, new("swap", "", 1, 3));
        Apply(owner, new("edit-motion", "A different motion", 1));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("undo-move", ""), Id()));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("swap", "", 1, 1), Id()));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("swap", "", 1, 4), Id()));
    }

    [Fact]
    public void Text_only_undo_cannot_bind_a_different_move_that_produced_the_same_order()
    {
        var owner = ArrangementFixture();
        Apply(owner, new("move", "", 1, 2));
        var undo = Assert.IsType<TextStoryboardPlanning.Mutation>(
            TextStoryboardPlanning.Prepare(owner, new("undo-move", ""), Id()));
        owner.Messages.RemoveRange(owner.Messages.Count - 2, 2);
        // Same scene IDs and order, but a different predecessor operation.
        Apply(owner, new("move", "", 2, 1));
        Assert.Equal(undo.Before!.Scenes, ReadTextStoryboard(owner).Active!.Scenes);
        Assert.False(TextStoryboardPlanning.MatchesPredecessor(owner, undo));
        owner.Messages.Add(undo.Marker);
        Assert.Equal(undo.Before.Scenes, ReadTextStoryboard(owner).Active!.Scenes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Text_only_swap_or_undo_marker_from_prior_activation_does_not_apply(bool undo)
    {
        var owner = ArrangementFixture();
        if (undo) Apply(owner, new("swap", "", 1, 3));
        var operation = undo ? new StoryCommand("undo-move", "") : new StoryCommand("swap", "", 1, 3);
        var prepared = Assert.IsType<TextStoryboardPlanning.Mutation>(TextStoryboardPlanning.Prepare(owner, operation, Id()));
        Apply(owner, new("plan-close", ""));
        Apply(owner, new("plan-reopen", ""));
        Assert.False(TextStoryboardPlanning.MatchesPredecessor(owner, prepared));
        owner.Messages.Add(prepared.Marker);
        Assert.Equal(prepared.Before!.Scenes, ReadTextStoryboard(owner).Active!.Scenes);
        // A newly reviewed operation in this activation still works.
        Apply(owner, operation);
        Assert.Equal(prepared.After!.Scenes, ReadTextStoryboard(owner).Active!.Scenes);
    }

    private static Conversation ArrangementFixture()
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier|Old pier|Track left"));
        Apply(owner, new("scene", "Light|Sunrise|Static"));
        Apply(owner, new("scene", "Home|Warm window|Pull away"));
        return owner;
    }

    [Theory]
    [InlineData("Rename storyboard scene 2: At dawn", "At dawn", "Sunrise", "Static")]
    [InlineData("Rinomina la scena 2 dello storyboard: All’alba", "All’alba", "Sunrise", "Static")]
    [InlineData("Change storyboard scene 2 still: Fog over water", "Light", "Fog over water", "Static")]
    [InlineData("Cambia immagine della scena 2 dello storyboard: Foschia sul mare", "Light", "Foschia sul mare", "Static")]
    [InlineData("Change storyboard scene 2 motion: Track right", "Light", "Sunrise", "Track right")]
    [InlineData("Cambia movimento della scena 2 dello storyboard: Carrellata a destra", "Light", "Sunrise", "Carrellata a destra")]
    [InlineData("Rename storyboard scene named \"Light\": At dawn", "At dawn", "Sunrise", "Static")]
    [InlineData("Change the still prompt for storyboard scene named \"Light\": Fog over water", "Light", "Fog over water", "Static")]
    [InlineData("Cambia la descrizione del movimento della scena dello storyboard intitolata \"Light\": Carrellata a destra",
        "Light", "Sunrise", "Carrellata a destra")]
    public void Text_only_scene_field_changes_preserve_every_other_field_and_scene(
        string prompt, string name, string still, string motion)
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier|The old pier|Tracking left"));
        Apply(owner, new("scene", "Light|Sunrise|Static"));
        Apply(owner, new("plan-close", ""));
        Apply(owner, new("plan-reopen", ""));
        var before = ReadTextStoryboard(owner).Active!;
        var route = Parse(prompt, RouteKind.ChatNormal, hasTextStoryboard: true);
        Assert.Equal(Story, route.Action);
        Apply(owner, ParseStoryCommand(route.Prompt));
        var reopened = System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.Serialize(owner))!;
        var after = ReadTextStoryboard(reopened).Active!;
        Assert.Equal(before.ScopeId, after.ScopeId);
        Assert.Equal(before.ReopenedById, after.ReopenedById);
        Assert.Equal(before.Title, after.Title);
        Assert.Equal(before.Scenes[0], after.Scenes[0]);
        Assert.Equal(before.Scenes[1].Id, after.Scenes[1].Id);
        Assert.Equal((name, still, motion), (after.Scenes[1].Title, after.Scenes[1].Still, after.Scenes[1].Motion));
        Assert.Null(after.Scenes[1].StillAnchor);
        Assert.Empty(owner.Messages[^2].Attachments);
        Assert.Null(ReadStoryboard(reopened));
    }

    [Fact]
    public void Text_only_scene_edit_refuses_ambiguous_names_empty_values_and_retired_predecessors()
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Café|Still|Move"));
        Apply(owner, new("scene", "Cafe\u0301|Still|Move"));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new(NamedSceneStillEdit, "New still", TargetTitle: "Café"), Id()));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("edit-motion", "A|B", 1), Id()));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("edit-motion", "Move", 1), Id()));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("rename-scene", " ", 1), Id()));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("edit-motion", "New", 4), Id()));
        var review = Assert.IsType<TextStoryboardPlanning.Mutation>(
            TextStoryboardPlanning.Prepare(owner, new("edit-motion", "Track right", 1), Id()));
        Apply(owner, new("move", "", 1, 2));
        Assert.False(TextStoryboardPlanning.MatchesPredecessor(owner, review));
        Apply(owner, new("plan-close", ""));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("edit-still", "New", 1), Id()));
    }

    [Fact]
    public void Text_only_duplicate_refuses_missing_ordinals_full_plan_and_closed_plan()
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("duplicate", "", 1), Id()));
        Apply(owner, new("scene", "Pier|Still|Move"));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("duplicate", "", 2), Id()));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("duplicate", "", 1, 2), Id()));
        for (int i = 1; i < MaximumScenes; i++)
            Apply(owner, new("scene", $"Scene {i}|Still|Move"));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("duplicate", "", 1), Id()));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("duplicate", "", 1, 1), Id()));
        Apply(owner, new("plan-close", ""));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("duplicate", "", 1), Id()));
    }

    [Fact]
    public void Text_only_duplicate_review_refuses_a_changed_predecessor_and_insert_anchor()
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        Apply(owner, new("scene", "Pier|Still|Move"));
        Apply(owner, new("scene", "Light|Still|Move"));
        var review = Assert.IsType<TextStoryboardPlanning.Mutation>(
            TextStoryboardPlanning.Prepare(owner, new("duplicate", "", 1, 2), Id()));
        Apply(owner, new("edit", "Pier|New still|Move", 1));
        Assert.False(TextStoryboardPlanning.MatchesPredecessor(owner, review));
        owner.Messages.RemoveRange(owner.Messages.Count - 2, 2);
        Assert.True(TextStoryboardPlanning.MatchesPredecessor(owner, review));
        owner.Messages.Add(review.Marker);
        owner.Messages.Add(new ChatMessage { Role = "assistant", Content = "Text only.",
            CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = StorySummary });
        Assert.True(TextStoryboardPlanning.MatchesSuccessor(owner, review));
        review.Marker.CharacterStoryInsertion = new(2, Id());
        Assert.False(TextStoryboardPlanning.MatchesSuccessor(owner, review));
    }

    [Fact]
    public void A_new_scene_edit_retires_the_previous_removed_scene_in_a_text_plan()
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Draft"));
        Apply(owner, new("scene", "First|Still|Move"));
        Apply(owner, new("scene", "Second|Still|Move"));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("remove", "", 3), Id()));
        Apply(owner, new("remove", "", 2));
        Apply(owner, new("edit", "First|New still|Move", 1));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("restore", ""), Id()));
        Assert.Single(ReadTextStoryboard(owner).Active!.Scenes);
    }

    [Fact]
    public void Pin_added_later_cannot_promote_plan_or_apply_a_media_receipt_to_its_text()
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "After the storm"));
        Apply(owner, new("scene", "Pier|The old pier|Tracking left"));
        var plan = ReadTextStoryboard(owner).Active!;
        owner.Messages.Add(new ChatMessage { Role = "user", Content = "Pin", MessageId = Id(),
            CharacterReferenceAction = Pin, CharacterReferenceOwnerId = owner.Id, CharacterReferenceDigest = new string('a', 64) });
        owner.Messages.Add(new ChatMessage { Role = "user", Content = "Pier|Different image|Hold", MessageId = Id(),
            CharacterReferenceAction = StoryEdit, CharacterReferenceOwnerId = owner.Id, CharacterStoryScopeId = plan.ScopeId,
            CharacterStorySceneId = plan.Scenes[0].Id, CharacterStoryStillParentRevisionId = plan.Scenes[0].RevisionId,
            CharacterReferenceDigest = new string('a', 64) });
        Assert.Equal(plan.Scenes, ReadTextStoryboard(owner).Active!.Scenes);
        Assert.Null(ReadStoryboard(owner));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("render", ""), Id()));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("assemble", ""), Id()));
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("narrate", "spoken words", 1), Id()));
    }

    [Fact]
    public void Private_existing_pinned_and_incompatible_mutations_fail_closed()
    {
        var owner = new Conversation { IsIncognito = true };
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("plan-start", "Private"), Id()));
        owner.IsIncognito = false;
        owner.Messages.Add(new ChatMessage { Role = "user", Content = "Pin", MessageId = Id(),
            CharacterReferenceAction = Pin, CharacterReferenceOwnerId = owner.Id, CharacterReferenceDigest = new string('a', 64) });
        owner.Messages.Add(new ChatMessage { Role = "user", Content = "Existing pinned", MessageId = Id(),
            CharacterReferenceAction = StoryStart, CharacterReferenceOwnerId = owner.Id });
        Assert.NotNull(ReadStoryboard(owner));
        Assert.Null(ReadTextStoryboard(owner).Active);
        Assert.Null(TextStoryboardPlanning.Prepare(owner, new("plan-start", "Not a replacement"), Id()));
    }

    [Fact]
    public void Unscoped_or_foreign_rows_are_not_part_of_the_plan()
    {
        var owner = new Conversation();
        Apply(owner, new("plan-start", "Outline"));
        string scope = ReadTextStoryboard(owner).Active!.ScopeId!;
        owner.Messages.Add(new ChatMessage
        {
            Role = "user", Content = "Hidden|Bad|Invalid", MessageId = Id(), CharacterReferenceAction = StoryScene,
            CharacterReferenceOwnerId = owner.Id
        });
        owner.Messages.Add(new ChatMessage
        {
            Role = "user", Content = "Foreign|Bad|Invalid", MessageId = Id(), CharacterReferenceAction = StoryScene,
            CharacterReferenceOwnerId = Id(), CharacterStoryScopeId = scope
        });
        Assert.Empty(ReadTextStoryboard(owner).Active!.Scenes);
    }

    [Fact]
    public void The_whole_plan_stays_on_the_local_command_path_and_transaction_gate()
    {
        string session = Source("ChatSession.cs");
        int dedicated = session.IndexOf("if (TryHandleTextStoryboard(prompt, command, input)) return;", StringComparison.Ordinal);
        int media = session.IndexOf("RenderCharacterStoryAsync(board,", dedicated, StringComparison.Ordinal);
        Assert.True(dedicated >= 0 && media > dedicated);
        Assert.Contains("Conversation.IsIncognito || hasAttachments || !string.IsNullOrEmpty(oneShotSkillId)", session[..media]);
        string plan = Source("ChatSession.TextStoryboard.cs");
        Assert.Contains("HistoryStore.SaveTextStoryboardPlan(owner, checkpoint, review)", plan);
        Assert.Contains("requiresExactCheckpoint = command.Operation is TextStoryRenameCommand", plan);
        Assert.Contains("or TextStoryUndoPromptCommand or \"undo-prompt-edit\"", plan);
        Assert.Contains("requiresExactCheckpoint ? HistoryStore.SaveTextStoryboardPlan(owner, checkpoint, review, Current)", plan);
        Assert.Contains("or \"scene\" or \"insert\" or \"duplicate\"", plan);
        Assert.Contains("or \"insert\" or MoveStoryboardSceneBefore or MoveStoryboardSceneAfter or MoveNamedStoryboardSceneRelative;", plan);
        Assert.Contains("or \"swap\" or \"undo-move\"", plan);
        Assert.Contains("command.Operation == ComparePromptEdit", plan);
        Assert.Contains("CompareSavedTextStoryboardPromptEdit(owner, visit, plan);", plan);
        Assert.Contains("CaptureNamedStoryboardCheckpoint(owner.Id, readOnly: true)", plan);
        Assert.Contains("CompareSavedPromptEdit(owner, checkpoint.Conversation, board)", plan);
        Assert.Contains("if (Current()) RecordStoryNotice(string.Join", plan);
        Assert.DoesNotContain("RunTurnAsync", plan);
        Assert.DoesNotContain("StartAsync", plan);
        Assert.DoesNotContain("MediaClient", plan);
        string history = Source("HistoryStore.cs");
        Assert.Contains("requireMissingConversation: checkpoint is null", history);
        Assert.Contains("SELECT 1 FROM conversations WHERE id = $id;", history);
        Assert.Contains("TextStoryboardPlanning.MatchesSuccessor(candidate, review)", history);
    }

    private static void Apply(Conversation owner, StoryCommand command)
    {
        var review = Assert.IsType<TextStoryboardPlanning.Mutation>(TextStoryboardPlanning.Prepare(owner, command, Id()));
        Assert.True(TextStoryboardPlanning.MatchesPredecessor(owner, review));
        owner.Messages.Add(review.Marker);
        owner.Messages.Add(new ChatMessage { Role = "assistant", Content = "Text only.", CharacterReferenceOwnerId = owner.Id,
            CharacterReferenceAction = StorySummary });
        Assert.True(TextStoryboardPlanning.MatchesSuccessor(owner, review));
    }

    private static string Source(string name)
    {
        string relative = Path.Combine("src", "PaRuX.App", "Services", name);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }

    private static string Id() => Guid.NewGuid().ToString("N");
}
