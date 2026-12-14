using System;
using System.IO;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class ComicStoryboardBridgeTests
{
    [Fact]
    public void One_reviewed_comic_description_changes_only_existing_scene_still_and_drops_inherited_media()
    {
        var storyboard = new Storyboard("Lighthouse", Id(),
            [new(Id(), Id(), "Land", "Old still", "Pan"),
             new Scene(Id(), Id(), "Sea", "Other still", "Hold") { StillLineage = Id() }]);
        var draft = Draft("New lantern");
        var review = Assert.IsType<ComicStoryboardBridge.Review>(ComicStoryboardBridge.Select(draft, storyboard, 1, 2));
        var next = ComicStoryboardBridge.ExpectedAfterCopy(storyboard, review, Id());
        Assert.Equal(storyboard.Title, next.Title);
        Assert.Equal(storyboard.ScopeId, next.ScopeId);
        Assert.Equal(storyboard.Scenes[0], next.Scenes[0]);
        Assert.Equal(storyboard.Scenes[1].Title, next.Scenes[1].Title);
        Assert.Equal(storyboard.Scenes[1].Motion, next.Scenes[1].Motion);
        Assert.Equal(storyboard.Scenes[1].Id, next.Scenes[1].Id);
        Assert.NotEqual(storyboard.Scenes[1].RevisionId, next.Scenes[1].RevisionId);
        Assert.Equal("New lantern", next.Scenes[1].Still);
        Assert.Equal("Other still", storyboard.Scenes[1].Still);
        Assert.Null(next.Scenes[1].StillLineage);
        Assert.Null(next.Scenes[1].StillAnchor);
        Assert.Equal("Caption", draft.Panels[0].Caption);
    }

    [Theory]
    [InlineData("Current lantern")]
    [InlineData("Unsafe | extra field")]
    [InlineData("Line\u2028separator")]
    public void A_noop_or_unrepresentable_prompt_cannot_be_reviewed(string prompt)
    {
        var storyboard = new Storyboard("Lighthouse", Id(), [new(Id(), Id(), "Land", "Current lantern", "Pan")]);
        Assert.Null(ComicStoryboardBridge.Select(Draft(prompt), storyboard, 1, 1));
        Assert.Null(ComicStoryboardBridge.Select(Draft("Different lantern"), storyboard, 1, 2));
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("earlier pin")]
    [InlineData("older lineage")]
    [InlineData("duplicate id")]
    [InlineData("private")]
    public void A_same_digest_is_not_enough_to_join_different_or_ambiguous_pin_epochs(string condition)
    {
        var chat = new Conversation();
        string digest = new('a',64), attachment = Id();
        ChatMessage PinEvent() => new() { Role = "user", MessageId = Id(), CharacterReferenceOwnerId = chat.Id,
            CharacterReferenceAction = Pin, CharacterReferenceDigest = digest };
        var pin = PinEvent();
        var comic = new ChatMessage { Role = "assistant", MessageId = Id(), CharacterReferenceOwnerId = chat.Id,
            CharacterReferenceAction = StoryComicDraft, ComicStory = Draft("New lantern"),
            CharacterStoryLifecycleParentId = attachment, CharacterReferenceDigest = digest };
        var start = new ChatMessage { Role = "user", MessageId = Id(), CharacterReferenceOwnerId = chat.Id,
            CharacterReferenceAction = StoryStart, Content = "Lighthouse" };
        chat.Messages.AddRange([pin,comic,start]);
        var storyboard = new Storyboard("Lighthouse", start.MessageId, []);
        Assert.True(ComicStoryboardBridge.ShareCurrentPin(chat, comic, pin, storyboard, attachment, digest));
        switch (condition)
        {
            case "owner": start.CharacterReferenceOwnerId = Id(); break;
            case "earlier pin": chat.Messages.Insert(2, pin = PinEvent()); break;
            case "older lineage":
                var older = new ChatMessage { Role = comic.Role, CharacterReferenceAction = StoryComicDraft,
                    CharacterReferenceOwnerId = chat.Id, MessageId = Id(), CharacterStoryLifecycleParentId = attachment,
                    CharacterReferenceDigest = digest, ComicStory = comic.ComicStory };
                chat.Messages.Insert(0, older);
                comic.CharacterStoryPromptEditId = older.MessageId;
                break;
            case "duplicate id": chat.Messages.Add(new() { MessageId = comic.MessageId }); break;
            case "private": chat.IsIncognito = true; break;
        }
        Assert.False(ComicStoryboardBridge.ShareCurrentPin(chat, comic, pin, storyboard, attachment, digest));
    }

    [Fact]
    public void The_contextual_action_requires_review_and_commits_only_an_existing_story_edit()
    {
        string view = Read("Views", "ChatView.xaml.cs");
        string dialog = Read("Views", "ChatView.ComicStoryboardBridge.cs");
        string service = Read("Services", "ChatSession.ComicStoryboardBridge.cs");
        Assert.Contains("await ShowComicStoryboardCopyAsync(message)", view, StringComparison.Ordinal);
        Assert.Contains("OwnsComposerVisit(owner, visit)", dialog, StringComparison.Ordinal);
        Assert.Contains("!ReferenceEquals(shown, confirmed)", dialog, StringComparison.Ordinal);
        Assert.Contains("session.SaveComicStoryboardCopy(selection, confirmed, OwnsReview)", dialog, StringComparison.Ordinal);
        Assert.Contains("PrepareScenePromptChange(", service, StringComparison.Ordinal);
        Assert.Contains("HistoryStore.ReadStoryRenderResume(owner)", service, StringComparison.Ordinal);
        Assert.Contains("CharacterReferenceAction = StoryEdit", service, StringComparison.Ordinal);
        string copy = service[service.IndexOf("internal bool SaveComicStoryboardCopy", StringComparison.Ordinal)..];
        Assert.Contains("HistoryStore.CaptureNamedStoryboardCheckpoint(ownerId)", copy, StringComparison.Ordinal);
        Assert.Contains("HistoryStore.MatchesNamedStoryboardEditableHistory(owner, checkpoint)", copy, StringComparison.Ordinal);
        Assert.Contains("HistoryStore.SaveComicStoryboardCopy(owner, checkpoint", copy, StringComparison.Ordinal);
        Assert.Contains("PublishWholeSceneEditRow(new(owner, ownerId, revision, notice, edit))", copy, StringComparison.Ordinal);
        Assert.DoesNotContain("HistoryStore.Save(owner", copy, StringComparison.Ordinal);
        Assert.DoesNotContain("MessageAdded?.Invoke", copy, StringComparison.Ordinal);
        Assert.DoesNotContain("CharacterStoryStillParentRevisionId =", service, StringComparison.Ordinal);
        Assert.DoesNotContain("RenderAsync(", service, StringComparison.Ordinal);
    }

    [Fact]
    public void Copy_uses_the_durable_reviewed_predecessor_and_only_the_exact_replacement()
    {
        string history = Read("Services", "HistoryStore.cs");
        int method = history.IndexOf("internal static bool SaveComicStoryboardCopy", StringComparison.Ordinal);
        int core = history.IndexOf("private static bool SaveCore", StringComparison.Ordinal);
        Assert.True(method >= 0 && core > method);
        string copy = history[method..core];
        Assert.Contains("SaveCore(conversation, localCheckpoint: true, checkpoint", copy);
        Assert.Contains("MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)", copy);
        Assert.Contains("MatchesBoard(reviewed, ChatCharacterReferencePolicy.ReadStoryboard(durable))", copy);
        Assert.Contains("edit.CharacterStorySceneId == review.Scene.Id", copy);
        Assert.Contains("ComicStoryboardBridge.ExpectedAfterCopy(reviewed, review, editId)", copy);
        Assert.Contains("ReadNamedStoryboardCheckpoint(connection, candidate.Id, guardedWrite)", history[core..]);
        Assert.Contains("durable.Identity != checkpoint.Identity", history[core..]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void Exact_reviewed_panel_can_add_one_new_scene_to_an_empty_or_existing_same_board(int previousCount)
    {
        Scene[] existing = Enumerable.Range(0, previousCount).Select(_ => new Scene(Id(), Id(), "Earlier", "Night", "Hold")
            { StillLineage = Id() }).ToArray();
        var board = new Storyboard("Lighthouse", Id(), existing);
        var draft = new ComicStoryDraft("Lighthouse", "A beacon shines.", "Brass lantern.",
            [new(1, "Somewhere else", "A beach"), new(2, "Look up", "The amber light through rain")]);
        var review = Assert.IsType<ComicStoryboardBridge.AppendReview>(
            ComicStoryboardBridge.SelectAppend(draft, board, 2, "The beacon", "Pan left"));
        Assert.Equal(previousCount + 1, review.Position);
        Assert.Equal("The beacon|The amber light through rain|Pan left", review.Fields);
        string id = Id();
        var appended = ComicStoryboardBridge.ExpectedAfterAppend(board, review, id);
        Assert.Equal(board.ScopeId, appended.ScopeId);
        Assert.Equal(existing, appended.Scenes.Take(previousCount));
        Assert.Equal(new Scene(id, id, "The beacon", "The amber light through rain", "Pan left"), appended.Scenes[^1]);
        Assert.Equal(previousCount, board.Scenes.Count);
    }

    [Theory]
    [InlineData("A lantern | Extra", "Beacon", "Hold")]
    [InlineData("A lantern", " Beacon", "Hold")]
    [InlineData("A lantern", "Beacon", "")]
    [InlineData("A lantern", "Beacon", "Pan\u2028left")]
    public void Append_refuses_unrepresentable_or_incomplete_fields_without_rewriting_them(string still, string title, string motion)
    {
        var board = new Storyboard("Lighthouse", Id(), []);
        Assert.Null(ComicStoryboardBridge.SelectAppend(Draft(still), board, 1, title, motion));
    }

    [Fact]
    public void A_malformed_saved_panel_or_missing_scene_input_never_creates_a_review()
    {
        var board = new Storyboard("Lighthouse", Id(), []);
        Assert.Null(ComicStoryboardBridge.SelectAppend(Draft(null!), board, 1, "Beacon", "Pan"));
        Assert.Null(ComicStoryboardBridge.SelectAppend(Draft("Malformed " + (char)0xD800), board, 1, "Beacon", "Pan"));
        Assert.Null(ComicStoryboardBridge.SelectAppend(Draft("A lantern"), board, 1, null, "Pan"));
        Assert.Null(ComicStoryboardBridge.SelectAppend(Draft("A lantern"), board, 1, "Beacon", null));
        Assert.Null(ExactStoryboardSceneFields("pending", null, "A lantern", "Pan"));
        Assert.Null(ExactStoryboardSceneFields("pending", "Beacon", null, "Pan"));
        Assert.Null(ExactStoryboardSceneFields("pending", "Beacon", "A lantern", null));
    }

    [Fact]
    public void Append_requires_an_exact_panel_and_a_free_storyboard_slot()
    {
        var full = new Storyboard("Lighthouse", Id(), Enumerable.Range(0, MaximumScenes)
            .Select(_ => new Scene(Id(), Id(), "Earlier", "Night", "Hold")).ToArray());
        Assert.Null(ComicStoryboardBridge.SelectAppend(Draft("Lantern"), full, 1, "Beacon", "Pan"));
        Assert.Null(ComicStoryboardBridge.SelectAppend(Draft("Lantern"), full with { Scenes = [] }, 2, "Beacon", "Pan"));
    }

    [Fact]
    public void New_scene_uses_contextual_confirmation_and_the_same_history_reservation_as_reopen()
    {
        string view = Read("Views", "ChatView.ComicStoryboardBridge.cs");
        string service = Read("Services", "ChatSession.ComicStoryboardBridge.cs");
        string history = Read("Services", "HistoryStore.cs");
        string messages = Read("Views", "ChatView.xaml.cs");
        Assert.Contains("Use a panel description in the storyboard", messages);
        Assert.Contains("Title = T(\"Use a comic description in your storyboard", view);
        Assert.Contains("if (appendIndex == 0) scene.SelectedIndex = 0;", view);
        Assert.DoesNotContain("ReadStoryboard(owner) is not { Scenes.Count:", service);
        Assert.Contains("ReferenceEquals(appendShown, appendConfirmed)", view);
        Assert.Contains("session.SaveComicStoryboardAppend(selection, appendConfirmed, OwnsReview)", view);
        Assert.Contains("CharacterReferenceAction = StoryScene", service);
        Assert.Contains("HistoryStore.SaveComicStoryboardAppend(owner, checkpoint", service);
        Assert.Contains("MatchesStoryboardEditableHistory(candidate, durable, stagedSuffix: 2)", history);
        Assert.DoesNotContain("RenderAsync(", service);
    }

    [Theory]
    [InlineData("Add comic panel 2 as a storyboard scene", 2)]
    [InlineData(" Add comic panel 12 as a new storyboard scene. ", 12)]
    [InlineData("Aggiungi la vignetta 1 come scena dello storyboard.", 1)]
    [InlineData("AGGIUNGI LA VIGNETTA 5 COME NUOVA SCENA DELLO STORYBOARD", 5)]
    [InlineData("Add comic panel 13 as a storyboard scene", 0)]
    [InlineData("Add comic panel 02 as a storyboard scene", 0)]
    [InlineData("Aggiungi la vignetta 2 o 3 come scena dello storyboard", 0)]
    [InlineData("Add comic panel ٢ as a storyboard scene", 0)]
    public void Composer_requires_one_exact_number_and_never_guesses(string command, int expected) =>
        Assert.Equal(expected, ComicStoryboardBridge.AppendPanelFromComposer(command));

    [Theory]
    [InlineData("Could I add comic panel 2 as a storyboard scene?")]
    [InlineData("Add comic panel 2 as a storyboard scene, then render it")]
    [InlineData("Add comic panel 2 as a storyboard scene\nShow my history")]
    [InlineData("I want to know more about comic panel 2")]
    public void Ordinary_chat_requests_are_not_consumed_as_a_local_review(string? command) =>
        Assert.Null(ComicStoryboardBridge.AppendPanelFromComposer(command));

    [Fact]
    public void Missing_composer_text_does_not_create_a_review() =>
        Assert.Null(ComicStoryboardBridge.AppendPanelFromComposer(null));

    [Fact]
    public void Typed_panel_request_opens_one_local_review_instead_of_saving_or_sending()
    {
        string view = Read("Views", "ChatView.xaml.cs");
        int send = view.IndexOf("private void Send()", StringComparison.Ordinal);
        int detect = view.IndexOf("ComicStoryboardBridge.AppendPanelFromComposer(text)", send, StringComparison.Ordinal);
        int dispatch = view.IndexOf("ChatSession.Current.SendAsync(", detect, StringComparison.Ordinal);
        Assert.True(send >= 0 && detect > send && dispatch > detect);
        string typed = view[detect..view.IndexOf("if (!owner.IsIncognito && TryStartStoryNarrationPicker(text))", detect, StringComparison.Ordinal)];
        Assert.Contains("PrepareCurrentComicStoryboardAppend(owner, panelNumber)", typed);
        Assert.Contains("ShowComicStoryboardCopyAsync(selection.DraftMessage, selection, panelNumber, text)", typed);
        Assert.DoesNotContain("Save", typed);
        Assert.DoesNotContain("ClearDraft", typed);
        string dialog = Read("Views", "ChatView.ComicStoryboardBridge.cs");
        Assert.Contains("panel.IsEnabled = scene.IsEnabled = composerPanel is null", dialog);
        Assert.Contains("scene.SelectedIndex = appendIndex", dialog);
        Assert.Contains("InputBox.Text == composerText && _pendingAttachments.Count == 0", dialog);
        Assert.Contains("saved && composerText is not null && OwnsReview()", dialog);
        string session = Read("Services", "ChatSession.cs");
        int local = session.IndexOf("if (CharacterReferenceFileReview.CheckReferenceNumber(text) is not null", StringComparison.Ordinal);
        int next = session.IndexOf("if (ChatCharacterReferencePolicy.IsReferenceReview(text))", StringComparison.Ordinal);
        Assert.True(local >= 0 && next > local);
        string localGuard = session[local..next];
        Assert.Contains("|| ComicStoryboardBridge.AppendPanelFromComposer(text) is not null", localGuard);
        Assert.Contains("return Task.CompletedTask;", localGuard);
    }

    private static string Id() => Guid.NewGuid().ToString("N");
    private static ComicStoryDraft Draft(string prompt) => new("Lighthouse", "A beacon shines.", "Brass lantern.", [new(1, "Caption", prompt)]);
    private static string Read(string dir, string file)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root!.FullName, "src", "PaRuX.App", dir, file));
    }
}
