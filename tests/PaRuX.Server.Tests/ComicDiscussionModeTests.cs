using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComicDiscussionModeTests
{
    [Theory]
    [InlineData("Parliamo del fumetto", "Fine discussione fumetto")]
    [InlineData("Discuss the comic story", "End comic discussion")]
    public void Exact_bare_control_phrases_are_not_one_off_or_ordinary_turns(string enter, string exit)
    {
        Assert.Equal(ComicDiscussionControl.Enter, ComicStoryChat.DiscussionControl(enter));
        Assert.Equal(ComicDiscussionControl.Exit, ComicStoryChat.DiscussionControl(exit));
        Assert.Equal(ComicDiscussionControl.None, ComicStoryChat.DiscussionControl(enter + ": a question"));
        Assert.Equal(ComicDiscussionControl.None, ComicStoryChat.DiscussionControl("A comic follow-up?"));
    }

    [Fact]
    public void A_different_view_conversation_draft_reference_or_owner_is_not_admitted()
    {
        var owner = new Conversation();
        var draft = Draft();
        var pin = Message(owner, draft);
        var message = Message(owner, draft);
        message.CharacterStoryLifecycleParentId = "pin id";
        message.CharacterReferenceDigest = "fixture digest";
        var scope = new ComicDiscussionMode(owner, message, draft, pin, "pin id", "fixture digest");
        Assert.True(scope.Matches(owner, message, pin, "pin id", "fixture digest"));
        Assert.False(scope.Matches(new Conversation { Id = owner.Id }, message, pin, "pin id", "fixture digest"));
        Assert.False(scope.Matches(owner, Message(owner, draft), pin, "pin id", "fixture digest"));
        Assert.False(scope.Matches(owner, message, null, "pin id", "fixture digest"));
        Assert.False(scope.Matches(owner, message, pin, "pin id", "changed"));
        message.ComicStory = Draft();
        Assert.False(scope.Matches(owner, message, pin, "pin id", "fixture digest"));
        message.ComicStory = draft;
        owner.IsIncognito = true;
        Assert.False(scope.Matches(owner, message, pin, "pin id", "fixture digest"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Existing_discussion_or_contextual_preview_does_not_inherit_changed_panel_text(bool caption)
    {
        var owner = new Conversation();
        var draft = Draft();
        var message = OwnedDraft(owner, draft);
        owner.Messages.Add(message);
        var scope = new ComicDiscussionMode(owner, message, draft, null, null, null);
        var panel = draft.Panels[0];
        scope.Remember("Who lights the lamp?", "The keeper lights it.");
        draft.Panels[0] = panel with { };
        Assert.True(scope.Matches(owner, message, null, null, null));
        draft.Panels[0] = caption ? panel with { Caption = "The lamp stays dark." }
            : panel with { ImagePrompt = "An unlit lamp." };

        Assert.False(scope.Matches(owner, message, null, null, null));
        var current = new ComicDiscussionMode(owner, message, draft, null, null, null);
        Assert.True(current.Matches(owner, message, null, null, null));
        Assert.Empty(current.Recent());
    }

    [Fact]
    public void Only_the_last_three_accepted_pairs_are_carried_and_a_fresh_mode_has_none()
    {
        var owner = new Conversation();
        var draft = Draft();
        var message = Message(owner, draft);
        var mode = new ComicDiscussionMode(owner, message, draft, null, null, null);
        for (int i = 1; i <= 4; i++) mode.Remember($"Question {i}", $"Reply {i}");
        mode.Remember("invalid\nquestion", "Reply");
        Assert.Equal(new[] { "Question 2", "Question 3", "Question 4" }, mode.Recent().Select(x => x.Question));
        Assert.Empty(new ComicDiscussionMode(owner, message, draft, null, null, null).Recent());
        var ordinary = new ComicStoryRequest(Guid.NewGuid().ToString("N"), "Question", 1, draft);
        Assert.DoesNotContain("RecentDiscussion", JsonSerializer.Serialize(ordinary));
        Assert.True((ordinary with { RecentDiscussion = mode.Recent() }).HasValidRecentDiscussion());
        Assert.False((ordinary with { RecentDiscussion = mode.Recent(), ReviseEnding = true }).HasValidRecentDiscussion());
        Assert.False((ordinary with { RecentDiscussion = mode.Recent(), DiscussDraft = null }).HasValidRecentDiscussion());
        Assert.False((ordinary with { RecentDiscussion = [.. mode.Recent(), new("One more", "Reply")] }).HasValidRecentDiscussion());
    }

    [Fact]
    public void Numbered_panel_dialogue_is_bounded_and_never_uses_story_or_another_panel_history()
    {
        var owner = new Conversation();
        var draft = Draft();
        draft = draft with { Panels = [draft.Panels[0], new(2, "Wait here.", "A keeper on the pier.")] };
        var message = OwnedDraft(owner, draft);
        var mode = new ComicDiscussionMode(owner, message, draft, null, null, null);
        mode.Remember("How does the story end?", "It ends at dawn.");
        mode.Remember("Who holds the lantern?", "The keeper holds it.", 2);
        mode.Remember("Invalid panel", "Must not be remembered.", 3);
        mode.Remember("Invalid panel", "Must not be remembered.", 0);
        mode.Remember("Bad\nquestion", "Must not be remembered.", 1);
        Assert.Null(mode.RecentForPanel(1));
        for (int i = 1; i <= 4; i++) mode.Remember($"Question {i}", $"Reply {i}", 1);
        Assert.Equal(new[] { "Question 2", "Question 3", "Question 4" }, mode.RecentForPanel(1)!.Select(turn => turn.Question));
        Assert.Equal("Who holds the lantern?", Assert.Single(mode.RecentForPanel(2)!).Question);
        Assert.Equal("How does the story end?", Assert.Single(mode.Recent()).Question);
        Assert.Null(mode.RecentForPanel(3));
        Assert.Null(mode.RecentForPanel(0));
        Assert.Null(new ComicDiscussionMode(owner, message, draft, null, null, null).RecentForPanel(1));
    }

    [Theory]
    [InlineData("Riscrivi il finale del fumetto: fallo finire all’alba")]
    [InlineData("Rewrite the comic story text: make it gentle")]
    public void Text_revisions_remain_separate_from_private_discussion_questions(string request)
    {
        var command = Assert.IsType<ComicStoryCommand>(ComicStoryChat.Parse(request));
        Assert.True(command.Valid);
        Assert.True(command.RevisesText);
        Assert.False(command.Discuss);
        Assert.True(command.RevisesSavedDraft);
        var literal = ComicStoryChat.Parse("Change comic panel 1 caption: New text")!;
        Assert.False(literal.RevisesText);
        Assert.True(literal.RevisesSavedDraft);
        Assert.False(ComicStoryChat.Parse("Creami una storia su un faro in quattro vignette")!.RevisesSavedDraft);
        Assert.False(ComicStoryChat.Parse("Parliamo del fumetto: Perché torna al faro?")!.RevisesSavedDraft);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Only_the_exact_saved_revision_becomes_the_new_discussion_subject(bool literalPanelEdit)
    {
        var owner = new Conversation();
        var draft = Draft();
        var old = Message(owner, draft);
        owner.Messages.Add(old);
        var mode = new ComicDiscussionMode(owner, old, draft, null, null, null);
        mode.Remember("An old question", "An old answer.");
        var updated = literalPanelEdit ? draft.EditPanel(1, ComicPanelField.Caption, "A new caption.")!
            : draft with { Narrative = "The lighthouse was never empty." };
        var revision = Message(owner, updated);
        revision.Role = "assistant";
        revision.CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDraft;
        revision.CharacterStoryPromptEditId = old.MessageId;

        Assert.Null(mode.RebindAfterSavedRevision(owner, revision, null, null, null));
        owner.Messages.Add(revision);
        var rebound = Assert.IsType<ComicDiscussionMode>(mode.RebindAfterSavedRevision(owner, revision, null, null, null));
        Assert.Empty(rebound.Recent());
        Assert.False(rebound.Matches(owner, old, null, null, null));
        Assert.True(rebound.Matches(owner, revision, null, null, null));
        Assert.Single(mode.Recent());
        Assert.Null(mode.RebindAfterSavedRevision(owner, revision, null, null, new string('a', 64)));
        revision.CharacterStoryPromptEditId = Guid.NewGuid().ToString("N");
        Assert.Null(mode.RebindAfterSavedRevision(owner, revision, null, null, null));
        revision.CharacterStoryPromptEditId = old.MessageId;
        revision.CharacterReferenceOwnerId = new Conversation().Id;
        Assert.Null(mode.RebindAfterSavedRevision(owner, revision, null, null, null));
        revision.CharacterReferenceOwnerId = owner.Id;
        owner.Messages.Add(Message(owner, Draft()));
        Assert.Null(mode.RebindAfterSavedRevision(owner, revision, null, null, null));
    }

    [Theory]
    [InlineData(ComicStoryChat.RewriteNarrativeEnglish)]
    [InlineData(ComicStoryChat.RewriteNarrativeItalian)]
    public void The_revision_seed_needs_user_text_and_targets_only_the_local_story(string seed)
    {
        Assert.False(ComicStoryChat.Parse(seed + " ")!.Valid);
        var command = ComicStoryChat.Parse(seed + " Make the approach more hopeful.")!;
        Assert.True(command.Valid);
        Assert.True(command.ReviseNarrative);
        Assert.False(command.ReviseEnding);
        Assert.Equal(ComicPanelField.None, command.EditPanelField);
    }

    [Fact]
    public void Story_edit_button_prepares_text_without_overwriting_or_replacing_history()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.xaml.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("Chat_ReviseComicNarrative", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string click = view[start..view.IndexOf("actions.Children.Add(revise)", start, StringComparison.Ordinal)];
        Assert.Contains("PrepareComicNarrativeRevision(message, InputBox.Text)", click);
        Assert.Contains("string.IsNullOrEmpty(InputBox.Text)", click);
        Assert.Contains("InputBox.Text = seed", click);
        Assert.DoesNotContain("SendAsync", click);
        Assert.DoesNotContain("ContinueAsync", click);

        string session = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.cs"));
        int entry = session.IndexOf("public Task ContinueAsync(", StringComparison.Ordinal);
        int write = session.IndexOf("targetAssistant.Content = ", entry, StringComparison.Ordinal);
        Assert.True(entry >= 0 && write > entry);
        Assert.Contains("ChatCharacterReferencePolicy.IsComicTurn(targetAssistant)", session[entry..write]);
    }

    [Fact]
    public void Normal_chat_bubble_opens_discussion_for_the_clicked_draft_without_sending()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.xaml.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("Chat_DiscussComicDraft", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string click = view[start..view.IndexOf("actions.Children.Add(discuss)", start, StringComparison.Ordinal)];
        Assert.Contains("TryBeginComicDiscussion(message)", click);
        Assert.Contains("InputBox.Focus", click);
        Assert.DoesNotContain("SendAsync", click);

        string session = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.ComicDiscussionMode.cs"));
        Assert.Contains("!ReferenceEquals(target, LatestComicDraft(owner))", session);
        Assert.Contains("target.CharacterStoryLifecycleParentId != image?.Id", session);
    }

    [Fact]
    public void Restore_resolves_the_immediate_same_chat_revision_and_clones_only_its_text()
    {
        var (owner, prior, current) = RevisionPair();
        var restored = ComicPreviousDraft.Resolve(owner, current);
        Assert.NotNull(restored);
        Assert.Equal(prior.ComicStory!.Narrative, restored.Narrative);
        Assert.Equal(prior.ComicStory.Panels, restored.Panels);
        Assert.NotSame(prior.ComicStory.Panels, restored.Panels);
        Assert.Equal("Updated caption", current.ComicStory!.Panels[0].Caption);
        Assert.Equal(3, owner.Messages.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Restore_resolves_only_the_exact_single_field_metadata_change(bool titleChange)
    {
        var (owner, prior, current) = RevisionPair();
        var original = prior.ComicStory!;
        current.ComicStory = titleChange
            ? original with { Title = "A renamed comic" }
            : original with { Continuity = "The captain wears a blue coat." };
        var restored = ComicPreviousDraft.Resolve(owner, current);
        Assert.NotNull(restored);
        Assert.Equal(original.Title, restored.Title);
        Assert.Equal(original.Continuity, restored.Continuity);
        Assert.Equal(original.Narrative, restored.Narrative);
        Assert.Equal(original.Panels, restored.Panels);
        Assert.NotSame(original.Panels, restored.Panels);
        Assert.Equal(3, owner.Messages.Count);
        if (titleChange)
            Assert.Equal("A renamed comic", current.ComicStory.Title);
        else
            Assert.Equal("The captain wears a blue coat.", current.ComicStory.Continuity);

        current.ComicStory = original with { Title = "A renamed comic", Continuity = "A blue boat." };
        Assert.Null(ComicPreviousDraft.Resolve(owner, current));
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("skipped")]
    [InlineData("duplicate-source")]
    [InlineData("duplicate-current")]
    [InlineData("self")]
    [InlineData("forward")]
    [InlineData("bad-id")]
    [InlineData("stale-current")]
    [InlineData("wrong-pin")]
    [InlineData("wrong-title")]
    [InlineData("wrong-continuity")]
    [InlineData("equal")]
    [InlineData("incognito")]
    public void Restore_refuses_invalid_or_unrelated_revision_history(string mismatch)
    {
        var (owner, prior, current) = RevisionPair();
        switch (mismatch)
        {
            case "foreign": prior.CharacterReferenceOwnerId = Guid.NewGuid().ToString("N"); break;
            case "skipped": owner.Messages.Insert(1, OwnedDraft(owner, Draft())); break;
            case "duplicate-source": owner.Messages.Insert(0, new() { MessageId = prior.MessageId }); break;
            case "duplicate-current": owner.Messages.Insert(0, new() { MessageId = current.MessageId }); break;
            case "self": current.CharacterStoryPromptEditId = current.MessageId; break;
            case "forward": owner.Messages.Remove(prior); owner.Messages.Add(prior); break;
            case "bad-id": current.CharacterStoryPromptEditId = "invalid"; break;
            case "stale-current": owner.Messages.Add(OwnedDraft(owner, Draft())); break;
            case "wrong-pin": prior.CharacterStoryLifecycleParentId = Guid.NewGuid().ToString("N"); break;
            case "wrong-title": prior.ComicStory = Draft() with { Title = "Unrelated story" }; break;
            case "wrong-continuity": prior.ComicStory = Draft() with { Continuity = "A green boat" }; break;
            case "equal": prior.ComicStory = current.ComicStory! with { Panels = current.ComicStory!.Panels.ToArray() }; break;
            case "incognito": owner.IsIncognito = true; break;
        }
        Assert.Null(ComicPreviousDraft.Resolve(owner, current));
    }

    [Theory]
    [InlineData("Restore the previous comic draft")]
    [InlineData("Ripristina la bozza precedente del fumetto.")]
    public void Normal_chat_restore_command_is_an_exact_saved_draft_edit(string text)
    {
        var command = ComicStoryChat.Parse(text);
        Assert.NotNull(command);
        Assert.True(command.Valid && command.RevisesSavedDraft);
        Assert.False(command.Discuss || command.RevisesText || command.EditsPanels);
        Assert.Null(ComicStoryChat.Parse(text + " from yesterday"));
    }

    [Fact]
    public void Typed_restore_is_consumed_before_any_comic_model_dispatch()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.ComicStory.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = source.IndexOf("if (command.RestorePreviousDraft)", StringComparison.Ordinal);
        int end = source.IndexOf("if (command.EditsPanels)", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        Assert.Contains("RestorePreviousComicDraftFromChat(incompatibleInput, discussionMode);", source[start..end]);
        Assert.Contains("return;", source[start..end]);
    }

    [Theory]
    [InlineData("Change comic continuity: The captain wears a blue coat.", "The captain wears a blue coat.")]
    [InlineData("Cambia la continuità del fumetto: Cappotto blu.", "Cappotto blu.")]
    public void Normal_chat_continuity_change_is_literal_and_saved_draft_only(string text, string notes)
    {
        ComicStoryCommand? command = ComicStoryChat.Parse(text);
        Assert.NotNull(command);
        Assert.True(command.Valid && command.RevisesSavedDraft);
        Assert.False(command.Discuss || command.RevisesText || command.EditsPanels);
        Assert.Equal(notes, command.Text);
        Assert.Null(ComicStoryChat.Parse("How do I change comic continuity?"));
    }

    [Theory]
    [InlineData("Change comic continuity:")]
    [InlineData("Cambia la continuità del fumetto: One\u2028Two")]
    [InlineData("Change comic continuity: One\nTwo")]
    public void Malformed_continuity_edit_stays_owned_locally(string text)
    {
        ComicStoryCommand? command = ComicStoryChat.Parse(text);
        Assert.NotNull(command);
        Assert.True(command.RevisesSavedDraft);
        Assert.False(command.Valid);
    }

    [Fact]
    public void Continuity_edit_is_consumed_before_any_comic_model_dispatch()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.ComicStory.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = source.IndexOf("if (command.EditContinuity)", StringComparison.Ordinal);
        int end = source.IndexOf("if (command.EditsPanels)", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        Assert.Contains("ApplyLiteralComicPanelEdit(command, incompatibleInput, discussionMode);", source[start..end]);
        Assert.Contains("return;", source[start..end]);
    }

    [Theory]
    [InlineData("Rename the comic: Lanterns over Tide", "Lanterns over Tide")]
    [InlineData("Rinomina il fumetto: L'isola delle maree", "L'isola delle maree")]
    public void Normal_chat_rename_is_an_exact_literal_saved_draft_edit(string text, string title)
    {
        ComicStoryCommand? command = ComicStoryChat.Parse(text);
        Assert.NotNull(command);
        Assert.True(command.Valid && command.RevisesSavedDraft);
        Assert.False(command.Discuss || command.RevisesText || command.EditsPanels);
        Assert.Equal(title, command.Text);
        Assert.Null(ComicStoryChat.Parse("Can you tell me how to rename the comic?"));
    }

    [Theory]
    [InlineData("Rename the comic")]
    [InlineData("Rename the comic:")]
    [InlineData("Rename the comic: !!!")]
    [InlineData("Rinomina il fumetto: Prima\u2028Dopo")]
    [InlineData("Rinomina il fumetto: Prima\nDopo")]
    public void Malformed_rename_is_consumed_but_invalid(string text)
    {
        ComicStoryCommand? command = ComicStoryChat.Parse(text);
        Assert.NotNull(command);
        Assert.False(command.Valid);
        Assert.True(command.RevisesSavedDraft);
    }

    [Fact]
    public void Restore_action_is_in_the_comic_draft_context_and_uses_only_a_local_revision()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.xaml.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int edit = view.IndexOf("Chat_EditComicPanelText", StringComparison.Ordinal);
        int start = view.IndexOf("Chat_RestorePreviousComicDraft", edit, StringComparison.Ordinal);
        int end = view.IndexOf("else if (!ChatCharacterReferencePolicy.IsComicTurn(message)", start, StringComparison.Ordinal);
        int draft = view.LastIndexOf("message.CharacterReferenceAction == ChatCharacterReferencePolicy.StoryComicDraft && message.ComicStory is not null",
            edit, StringComparison.Ordinal);
        Assert.True(draft >= 0 && edit > draft && start > edit && end > start);
        Assert.Contains("CanOfferComicTextRestore(message)", view[edit..start]);
        Assert.Contains("TryRestorePreviousComicDraft(message, OwnsRestoreCard)", view[start..end]);
        Assert.DoesNotContain("InputBox", view[start..end]);
        string source = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.ComicPanelEdit.cs"));
        start = source.IndexOf("internal bool TryRestorePreviousComicDraft", StringComparison.Ordinal);
        end = source.IndexOf("private bool ApplyLiteralComicPanelEdit", start, StringComparison.Ordinal);
        Assert.Contains("lock (_persistGate)", source[start..end]);
        Assert.Contains("HistoryStore.SaveExactOrdinaryComicRestore", source[start..end]);
        Assert.Contains("HistoryStore.MatchesNamedStoryboardEditableHistory", source[start..end]);
        Assert.DoesNotContain("HistoryStore.Save(owner", source[start..end]);
        Assert.Contains("TryCommitExactComicPanelSplit", source[start..end]);
        Assert.Contains("PublishWholeSceneEditRow", source[start..end]);
        string storage = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/HistoryStore.cs"));
        int save = storage.IndexOf("internal static bool SaveExactOrdinaryComicRestore", StringComparison.Ordinal);
        int next = storage.IndexOf("internal static bool SaveComicVisualReuse", save, StringComparison.Ordinal);
        Assert.Contains("confirmExactWrite: ownsWrite", storage[save..next]);
        Assert.DoesNotContain("RequestComicStoryAsync", source[start..end]);
    }

    [Theory]
    [InlineData("title")]
    [InlineData("continuity")]
    [InlineData("narrative")]
    [InlineData("ending")]
    [InlineData("caption")]
    [InlineData("prompt")]
    [InlineData("both")]
    [InlineData("copy-caption")]
    [InlineData("move-up")]
    [InlineData("move-down")]
    [InlineData("swap")]
    [InlineData("swap-prompts")]
    [InlineData("insert")]
    [InlineData("append")]
    [InlineData("remove")]
    public void Reopened_history_can_restore_every_supported_text_revision_and_its_inverse(string operation)
    {
        ComicStoryDraft before = FourPanels();
        var after = operation switch
        {
            "title" => before.RenameTitle("A new title"),
            "continuity" => before.ReplaceContinuity("A red lamp."),
            "narrative" => before.RewriteNarrative("The dock is empty."),
            "ending" => before.RewriteEnding("The light goes dark."),
            "caption" => before.EditPanel(1, ComicPanelField.Caption, "A new caption."),
            "prompt" => before.EditPanel(1, ComicPanelField.ImagePrompt, "A new view."),
            "both" => before.EditPanelText(1, "A new caption.", "A new view."),
            "copy-caption" => before.CopyPanelCaption(1, 3),
            "move-up" => before.MovePanel(4, 1),
            "move-down" => before.MovePanel(1, 4),
            "swap" => before.SwapPanels(1, 4),
            "swap-prompts" => before.SwapPanelImagePrompts(1, 4),
            "insert" => before.InsertPanelBefore(2, "A new caption.", "A new view."),
            "append" => before.AppendPanel("A new caption.", "A new view."),
            "remove" => before.RemovePanel(2),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        Assert.NotNull(after);
        foreach (var (original, revised) in new[] { (before, after), (after, before) })
        {
            var owner = ReopenHistory(original, revised);
            ChatMessage priorMessage = owner.Messages[0], revision = owner.Messages[^1];
            var prior = priorMessage.ComicStory!;
            var restored = Assert.IsType<ComicStoryDraft>(ComicPreviousDraft.Resolve(owner, revision));
            Assert.Equal(original.Title, restored.Title);
            Assert.Equal(original.Continuity, restored.Continuity);
            Assert.Equal(original.Narrative, restored.Narrative);
            Assert.Equal(original.Panels, restored.Panels);
            Assert.NotSame(prior.Panels, restored.Panels);
            var active = new ComicDiscussionMode(owner, priorMessage, prior, null, null, null);
            var rebound = Assert.IsType<ComicDiscussionMode>(active.RebindAfterSavedRevision(owner, revision, null, null, null));
            Assert.True(rebound.Matches(owner, revision, null, null, null));
        }
    }

    [Theory]
    [InlineData("mixed-narrative")]
    [InlineData("mixed-title")]
    [InlineData("multiple-panels")]
    [InlineData("multiple-story-fields")]
    [InlineData("double-swap")]
    [InlineData("double-prompt-swap")]
    [InlineData("add-and-edit")]
    [InlineData("no-change")]
    public void Reopened_history_refuses_structurally_valid_impossible_edits(string operation)
    {
        ComicStoryDraft before = FourPanels();
        var after = operation switch
        {
            "mixed-narrative" => before.RewriteNarrative("The dock is empty.")!.EditPanelText(1, "New caption.", "New view."),
            "mixed-title" => before.RenameTitle("A new title")!.EditPanelText(1, "New caption.", "New view."),
            "multiple-panels" => before.EditPanelText(1, "New caption.", "New view.")!.EditPanel(3, ComicPanelField.Caption, "Other caption."),
            "multiple-story-fields" => before.RenameTitle("A new title")!.ReplaceContinuity("A red lamp."),
            "double-swap" => before.SwapPanels(1, 2)!.SwapPanels(3, 4),
            "double-prompt-swap" => before.SwapPanelImagePrompts(1, 2)!.SwapPanelImagePrompts(3, 4),
            "add-and-edit" => before.AppendPanel("Added caption.", "Added view.")!.EditPanelText(1, "New caption.", "New view."),
            "no-change" => before,
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        Assert.NotNull(after);
        Assert.True(after.IsValid(after.Panels.Length));
        var owner = ReopenHistory(before, after);
        ChatMessage prior = owner.Messages[0], revision = owner.Messages[^1];
        Assert.Null(ComicPreviousDraft.Resolve(owner, revision));
        var liveDiscussion = new ComicDiscussionMode(owner, prior, prior.ComicStory!, null, null, null);
        Assert.Null(liveDiscussion.RebindAfterSavedRevision(owner, revision, null, null, null));
    }

    [Theory]
    [InlineData(3, false, true)]
    [InlineData(3, true, false)]
    [InlineData(5, false, false)]
    [InlineData(7, false, false)]
    [InlineData(8, false, false)]
    [InlineData(null, false, false)]
    public void A_reopened_batch_and_its_inverse_require_the_exact_fields_and_unchanged_panels(
        int? receipt, bool changePanel, bool accepted)
    {
        var before = FourPanels();
        var patch = new ComicStoryTextChanges("A new title", "The dock is empty.", null);
        var after = Assert.IsType<ComicStoryDraft>(patch.ApplyTo(before));
        if (changePanel)
            after = Assert.IsType<ComicStoryDraft>(after.EditPanel(1, ComicPanelField.Caption, "Other caption."));
        foreach (var (original, revised) in new[] { (before, after), (after, before) })
        {
            var owner = ReopenHistory(original, revised, receipt, throughSqlite: true);
            var prior = owner.Messages[0];
            var current = owner.Messages[^1];
            Assert.Equal(receipt, current.ComicStoryBatchFields);
            var resolved = ComicPreviousDraft.Resolve(owner, current);
            var discussion = new ComicDiscussionMode(owner, prior, prior.ComicStory!, null, null, null);
            Assert.Equal(accepted, discussion.RebindAfterSavedRevision(owner, current, null, null, null) is not null);
            if (!accepted) Assert.Null(resolved);
            else Assert.True(ComicStoryChat.MatchesRequestDraft(resolved, original));
        }
    }

    private static Conversation ReopenHistory(ComicStoryDraft prior, ComicStoryDraft revision,
        int? batchFields = null, bool throughSqlite = false)
    {
        var (owner, previous, current) = RevisionPair();
        previous.ComicStory = prior;
        current.ComicStory = revision;
        current.ComicStoryBatchFields = batchFields;
        string document = JsonSerializer.Serialize(owner);
        if (!throughSqlite) return JsonSerializer.Deserialize<Conversation>(document)!;

        // Round-trip the same conversation JSON shape in a private SQLite fixture.
        // This does not start the Desktop session or exercise its native history path.
        SQLitePCL.Batteries_V2.Init();
        using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TABLE history(document TEXT NOT NULL); INSERT INTO history VALUES($document);";
        command.Parameters.AddWithValue("$document", document);
        Assert.Equal(1, command.ExecuteNonQuery());
        command.CommandText = "SELECT document FROM history;";
        return JsonSerializer.Deserialize<Conversation>(Assert.IsType<string>(command.ExecuteScalar()))!;
    }

    private static ComicStoryDraft FourPanels() => Draft()
        .AppendPanel("Harbor caption.", "Harbor view.")!
        .AppendPanel("Evening caption.", "Evening view.")!
        .AppendPanel("Night caption.", "Night view.")!;

    private static (Conversation Owner, ChatMessage Prior, ChatMessage Current) RevisionPair()
    {
        var owner = new Conversation();
        var prior = OwnedDraft(owner, Draft());
        var current = OwnedDraft(owner, Draft() with { Panels = [new(1, "Updated caption", "A dawn lighthouse.")] });
        current.CharacterStoryPromptEditId = prior.MessageId;
        owner.Messages.Add(prior);
        owner.Messages.Add(new() { Role = "user", MessageId = Guid.NewGuid().ToString("N") });
        owner.Messages.Add(current);
        return (owner, prior, current);
    }

    private static ChatMessage OwnedDraft(Conversation owner, ComicStoryDraft draft)
    {
        var message = Message(owner, draft);
        message.Role = "assistant";
        message.CharacterReferenceAction = ChatCharacterReferencePolicy.StoryComicDraft;
        return message;
    }

    private static ComicStoryDraft Draft() => new("Lighthouse", "The sea rises. The light returns.", "A yellow lamp.",
        [new(1, "Morning light", "A dawn lighthouse.")]);

    private static ChatMessage Message(Conversation owner, ComicStoryDraft draft) => new()
    {
        MessageId = Guid.NewGuid().ToString("N"),
        CharacterReferenceOwnerId = owner.Id,
        ComicStory = draft
    };
}
