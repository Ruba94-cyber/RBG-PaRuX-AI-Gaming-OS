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
        Assert.Contains("HistoryStore.Save(owner, localCheckpoint: true)", service, StringComparison.Ordinal);
        Assert.DoesNotContain("CharacterStoryStillParentRevisionId =", service, StringComparison.Ordinal);
        Assert.DoesNotContain("RenderAsync(", service, StringComparison.Ordinal);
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
