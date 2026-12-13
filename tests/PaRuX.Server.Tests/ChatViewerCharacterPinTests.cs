using PaRuX.Models;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatViewerCharacterPinTests
{
    [Theory]
    [InlineData("match", true)]
    [InlineData("unrelated clear", true)]
    [InlineData("wrong bytes", false)]
    [InlineData("job", false)]
    [InlineData("fork", false)]
    [InlineData("failed", false)]
    [InlineData("historical pin removed", false)]
    [InlineData("different request", false)]
    [InlineData("story open", false)]
    [InlineData("story closed", false)]
    [InlineData("editable comic", false)]
    public void Known_local_edit_can_be_pinned_only_as_its_exact_completed_result(string change, bool allowed)
    {
        using var fixture = new ChatPinnedReferenceImageEditTests();
        var (owner, pin, request, reply) = fixture.Build();
        var output = Complete(fixture.Root, reply);
        if (change == "job") output.MediaJobId = Guid.NewGuid().ToString("N");
        if (change == "fork") reply.CharacterReferenceOwnerId = Guid.NewGuid().ToString("N");
        if (change == "failed") reply.MediaJobState = "failed";
        if (change == "historical pin removed") owner.Messages.Remove(pin);
        if (change == "different request") request.CharacterStoryLifecycleParentId = Guid.NewGuid().ToString("N");
        if (change == "unrelated clear") owner.Messages.Add(new()
        {
            Role = "user", CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = "clear"
        });
        if (change is "story open" or "story closed")
        {
            var start = new ChatMessage { MessageId = Guid.NewGuid().ToString("N"), Role = "user",
                CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = "story-start", Content = "Lighthouse" };
            owner.Messages.Add(start);
            if (change == "story closed")
                owner.Messages.Add(new() { MessageId = Guid.NewGuid().ToString("N"), Role = "user",
                    CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = "story-close", Content = "close",
                    CharacterStoryScopeId = start.MessageId, CharacterStoryLifecycleParentId = start.MessageId });
        }
        if (change == "editable comic")
            owner.Messages.Add(new()
            {
                Role = "assistant", CharacterReferenceOwnerId = owner.Id,
                CharacterReferenceAction = "story-comic-draft", CharacterStoryLifecycleParentId = pin.Attachments[1].Id,
                CharacterReferenceDigest = pin.CharacterReferenceDigest,
                ComicStory = new ComicStoryDraft("Lighthouse", "A keeper lights the lantern.", "Blue scarf", [new(1, "The lantern shines.", "Paper lighthouse")])
            });
        byte[] bytes = change == "wrong bytes" ? ChatPinnedReferenceImageEditTests.NeutralPng : File.ReadAllBytes(output.LocalPath);
        var selected = ChatCharacterReferencePolicy.CaptureViewerPin(owner, output, 1024);
        Assert.Equal(allowed, selected?.ConfirmsDigest(ChatPinnedReferenceImageEditTests.Digest(bytes)) == true);
    }

    [Fact]
    public void Snapshot_retires_if_the_exact_row_or_pin_event_changes()
    {
        using var fixture = new ChatPinnedReferenceImageEditTests();
        var (owner, _, _, reply) = fixture.Build();
        var output = Complete(fixture.Root, reply);
        var prior = ChatCharacterReferencePolicy.CaptureViewerPin(owner, output, 1024);
        Assert.NotNull(prior);
        owner.Messages.Add(new() { Role = "user", CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = "clear" });
        Assert.NotEqual(prior, ChatCharacterReferencePolicy.CaptureViewerPin(owner, output, 1024));
        reply.Attachments.Clear();
        Assert.Null(ChatCharacterReferencePolicy.CaptureViewerPin(owner, output, 1024));
    }

    internal static ChatAttachment Complete(string root, ChatMessage reply)
    {
        string leaf = Guid.NewGuid().ToString("N") + ".png";
        string path = Path.Combine(root, leaf);
        byte[] bytes = ChatPinnedReferenceImageEditTests.OtherNeutralPng;
        File.WriteAllBytes(path, bytes);
        string job = Guid.NewGuid().ToString("N");
        var image = new ChatAttachment { LocalPath = path, FileName = leaf, SizeBytes = bytes.Length, MediaType = "image/png", MediaJobId = job };
        reply.MediaJobId = job;
        reply.MediaJobState = "completed";
        reply.CharacterReferenceDigest = ChatPinnedReferenceImageEditTests.Digest(bytes);
        reply.Attachments.Add(image);
        return image;
    }
}
