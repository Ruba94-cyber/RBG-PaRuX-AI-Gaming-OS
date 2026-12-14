using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatAttachedCharacterPinCheckpointTests
{
    [Fact]
    public void Numbered_attachment_review_retains_original_identity_not_a_normalized_copy_or_neighbor()
    {
        var other = new ChatAttachment { LocalPath = "synthetic.txt", MediaType = "text/plain", SizeBytes = 9 };
        var image = new ChatAttachment { LocalPath = "synthetic.png", MediaType = "image/png", SizeBytes = 9 };
        ChatAttachment[] input = [other, image];

        Assert.Same(image, ChatCharacterReferencePolicy.SelectPinAttachment("attached-reference:2", input));
        Assert.Same(other, ChatCharacterReferencePolicy.SelectPinAttachment("attached-reference:1", input));
        Assert.Null(ChatCharacterReferencePolicy.SelectPinImage("attached-reference:1", input, 1024));
        Assert.Null(ChatCharacterReferencePolicy.SelectPinAttachment("attached-reference:3", input));
        Assert.NotSame(image, ChatCharacterReferencePolicy.SelectPinImage("attached-reference:2", input, 1024));
    }

    [Fact]
    public void Normal_attachment_pins_use_one_scoped_hash_and_checkpoint_before_any_pin_publication()
    {
        const string relative = "src/PaRuX.App/Services/ChatSession.CharacterAttachmentPin.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string session = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.cs"));
        Assert.Contains("await PinAttachedCharacterAsync(owner, prompt, input)", session);
        Assert.Contains("ConversationRevision == visit", view);
        Assert.Contains("ConversationChanged += Retire", view);
        Assert.Contains("gaming.StateChanged += RetireForGaming", view);
        Assert.Contains("ReferenceEquals(marker, ReferenceEvent())", view);
        Assert.Contains("ReferenceEquals(selected, SelectPinAttachment(prompt, input))", view);
        Assert.Contains("CaptureDigestAsync(source, imageLimit, lifetime.Token)", view);
        Assert.Contains("owner.Messages.Remove(pin)", view);
        int save = view.IndexOf("saved = HistoryStore.Save(owner, localCheckpoint);", StringComparison.Ordinal);
        int publish = view.IndexOf("MessageAdded?.Invoke(pin);", StringComparison.Ordinal);
        Assert.True(save >= 0 && publish > save);
        Assert.Contains("if (Publishable()) MessageAdded?.Invoke(notice);", view);
        Assert.DoesNotContain("RecordCharacterPin(", session);
    }
}
