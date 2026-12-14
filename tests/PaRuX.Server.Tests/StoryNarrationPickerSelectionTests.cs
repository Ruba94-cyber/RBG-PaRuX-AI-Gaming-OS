using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class StoryNarrationPickerSelectionTests
{
    [Fact]
    public void The_pick_is_for_the_exact_scene_ordinal_and_not_a_sibling_track()
    {
        var chat = Board();
        var pick = Assert.IsType<NarrationPickerSelection>(CaptureNarrationPickerSelection(chat, 1));
        var sibling = Assert.IsType<NarrationTarget>(MakeNarrationTarget(chat, 2));
        Add(chat, "assistant", StoryNarration, "Sibling narration", sibling.ScopeId, sibling.RevisionId);
        Assert.True(MatchesNarrationPickerSelection(chat, pick));

        Add(chat, "user", StoryEdit, "Dock | Fog | Wait", pick.Target.ScopeId, pick.Target.SceneId);
        Assert.False(MatchesNarrationPickerSelection(chat, pick));
        Assert.NotNull(CaptureNarrationPickerSelection(chat, 1));
        chat.IsIncognito = true;
        Assert.Null(CaptureNarrationPickerSelection(chat, 1));
    }

    [Fact]
    public void The_pick_can_replace_only_the_same_marker_and_immutable_receipt_it_reviewed()
    {
        var chat = Board();
        var initial = Assert.IsType<NarrationPickerSelection>(CaptureNarrationPickerSelection(chat, 1));
        var track = Add(chat, "assistant", StoryNarration, "Original", initial.Target.ScopeId, initial.Target.RevisionId);
        var receipt = new StoryNarrationReceipt(Guid.NewGuid().ToString("N"), new string('A', 64), 46, 1, 24_000, 1);
        track.CharacterStoryNarration = receipt;
        Assert.False(MatchesNarrationPickerSelection(chat, initial));
        var replacement = Assert.IsType<NarrationPickerSelection>(CaptureNarrationPickerSelection(chat, 1));
        Assert.True(MatchesNarrationPickerSelection(chat, replacement));
        track.CharacterStoryNarration = receipt with { };
        Assert.False(MatchesNarrationPickerSelection(chat, replacement));
        track.CharacterStoryNarration = receipt;
        Add(chat, "assistant", StoryNarrationClear, "Detached", initial.Target.ScopeId, initial.Target.RevisionId);
        Assert.False(MatchesNarrationPickerSelection(chat, replacement));
        Assert.False(MatchesNarrationPickerSelection(chat, initial));
    }

    private static Conversation Board()
    {
        var owner = new Conversation();
        Add(owner, "user", Pin, "Reference").CharacterReferenceDigest = new string('A', 64);
        Add(owner, "user", StoryStart, "Storyboard");
        Add(owner, "user", StoryScene, "Dock | Dawn | Walk");
        Add(owner, "user", StoryScene, "Hill | Noon | Wait");
        return owner;
    }

    private static ChatMessage Add(Conversation chat, string role, string action, string content,
        string? scope = null, string? revision = null)
    {
        var message = new ChatMessage
        {
            Role = role, Content = content, MessageId = Guid.NewGuid().ToString("N"),
            CharacterReferenceOwnerId = chat.Id, CharacterReferenceAction = action,
            CharacterStoryScopeId = scope, CharacterStorySceneId = revision
        };
        chat.Messages.Add(message);
        return message;
    }
}
