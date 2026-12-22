using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatOrdinaryMessageEditDraftTests
{
    [Theory]
    [InlineData("Unsent correction")]
    [InlineData("")]
    public void Same_live_ordinary_message_resumes_exact_edit_without_changing_composer_or_history(string unsent)
    {
        var drafts = new ChatDraftCoordinator();
        var owner = new Conversation();
        var target = new ChatMessage { Content = "Original wording" };
        owner.Messages.Add(target);
        string before = JsonSerializer.Serialize(owner);
        drafts.SaveDraft(owner.Id, "Independent composer");
        var first = Assert.IsType<ChatDraftCoordinator.MessageEditLease>(drafts.OpenMessageEdit(owner, target));
        drafts.SaveMessageEdit(first, unsent);
        drafts.CloseMessageEdit(first); // The edit view was retired; no resend.
        Assert.Equal(before, JsonSerializer.Serialize(owner));
        Assert.Equal("Independent composer", drafts.GetDraft(owner.Id));
        var reopened = Assert.IsType<ChatDraftCoordinator.MessageEditLease>(drafts.OpenMessageEdit(owner, target));
        Assert.Equal(unsent, reopened.InitialText);
        drafts.DiscardMessageEdit(reopened);
        drafts.CloseMessageEdit(reopened);
        Assert.Equal("Original wording", drafts.OpenMessageEdit(owner, target)?.InitialText);
    }

    [Fact]
    public void A_stale_editor_cannot_overwrite_discard_or_close_the_newer_exact_editor()
    {
        var drafts = new ChatDraftCoordinator();
        var target = new ChatMessage { Content = "Original" };
        var owner = new Conversation { Messages = [target] };
        var first = Assert.IsType<ChatDraftCoordinator.MessageEditLease>(drafts.OpenMessageEdit(owner, target));
        drafts.SaveMessageEdit(first, "one");
        var next = Assert.IsType<ChatDraftCoordinator.MessageEditLease>(drafts.OpenMessageEdit(owner, target));
        drafts.SaveMessageEdit(next, "two");
        drafts.SaveMessageEdit(first, "late");
        drafts.DiscardMessageEdit(first);
        drafts.CloseMessageEdit(first);
        Assert.True(drafts.CanEditMessage(next));
        drafts.CloseMessageEdit(next);
        Assert.Equal("two", drafts.OpenMessageEdit(owner, target)?.InitialText);
    }

    [Fact]
    public void A_private_or_rebuilt_chat_another_owner_or_changed_original_cannot_recover_the_draft()
    {
        var target = new ChatMessage { MessageId = Guid.NewGuid().ToString("N"), Content = "First original" };
        var owner = new Conversation { Messages = [target] };
        var drafts = new ChatDraftCoordinator();
        var lease = Assert.IsType<ChatDraftCoordinator.MessageEditLease>(drafts.OpenMessageEdit(owner, target));
        drafts.SaveMessageEdit(lease, "Review me");
        drafts.CloseMessageEdit(lease);
        Conversation copy = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(owner))!;
        Assert.Equal(target.Content, drafts.OpenMessageEdit(copy, copy.Messages[0])?.InitialText);

        var wrongOwner = new Conversation { Id = owner.Id, Messages = [target] };
        Assert.Null(drafts.OpenMessageEdit(wrongOwner, target));
        Assert.Equal("Review me", drafts.OpenMessageEdit(owner, target)?.InitialText);
        owner.IsIncognito = true;
        Assert.Null(drafts.OpenMessageEdit(owner, target));
        owner.IsIncognito = false;
        target.Content = "Second original";
        Assert.Equal("Second original", drafts.OpenMessageEdit(owner, target)?.InitialText);
    }

    [Fact]
    public void Refused_resend_does_not_clear_and_replaced_or_deleted_targets_do_not_inherit_the_draft()
    {
        var drafts = new ChatDraftCoordinator();
        var target = new ChatMessage { Content = "Original" };
        var owner = new Conversation { Messages = [target] };
        var first = Assert.IsType<ChatDraftCoordinator.MessageEditLease>(drafts.OpenMessageEdit(owner, target));
        drafts.SaveMessageEdit(first, "Typed");
        drafts.CompleteMessageEdit(first, "Typed"); // No new turn was admitted.
        drafts.CloseMessageEdit(first);
        var retry = Assert.IsType<ChatDraftCoordinator.MessageEditLease>(drafts.OpenMessageEdit(owner, target));
        Assert.Equal("Typed", retry.InitialText);
        var replacement = new ChatMessage { MessageId = target.MessageId, Content = "Typed" };
        owner.Messages[0] = replacement;
        drafts.CompleteMessageEdit(retry, "Typed");
        drafts.CloseMessageEdit(retry);
        Assert.Null(drafts.OpenMessageEdit(owner, target));
        Assert.Equal("Typed", drafts.OpenMessageEdit(owner, replacement)?.InitialText);
    }
}
