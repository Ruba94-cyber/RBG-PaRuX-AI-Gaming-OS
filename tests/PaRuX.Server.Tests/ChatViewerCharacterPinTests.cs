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

    [Theory]
    [InlineData("fresh", true)]
    [InlineData("duplicate attachment", false)]
    [InlineData("primary selected", false)]
    [InlineData("ambiguous pin", false)]
    [InlineData("reference set", false)]
    [InlineData("incognito", false)]
    [InlineData("other chat", false)]
    [InlineData("board", false)]
    [InlineData("closed board", false)]
    [InlineData("comic", false)]
    [InlineData("render", false)]
    [InlineData("edit lineage", false)]
    [InlineData("clear", false)]
    public void Viewer_can_append_only_to_one_unambiguous_reference_before_dependent_lineage(string change, bool allowed)
    {
        var owner = new Conversation();
        var primary = Image("primary");
        var selected = Image("second");
        var pin = new ChatMessage
        {
            Role = "user", MessageId = Guid.NewGuid().ToString("N"), Attachments = [primary],
            CharacterReferenceOwnerId = owner.Id, CharacterReferenceAction = "pin",
            CharacterReferenceDigest = new string('a', 64)
        };
        owner.Messages.Add(pin);
        owner.Messages.Add(new() { Role = "assistant", Attachments = [selected] });
        if (change == "duplicate attachment") owner.Messages.Add(new() { Role = "user", Attachments = [selected] });
        if (change == "primary selected") selected = primary;
        if (change == "ambiguous pin") owner.Messages.Add(new() { MessageId = pin.MessageId });
        if (change == "reference set") pin.CharacterReferenceIndex = 1;
        if (change == "incognito") owner.IsIncognito = true;
        if (change == "other chat") pin.CharacterReferenceOwnerId = Guid.NewGuid().ToString("N");
        if (change is "board" or "closed board" or "comic" or "render" or "clear" or "edit lineage")
            owner.Messages.Add(new()
            {
                Role = "user", CharacterReferenceOwnerId = owner.Id,
                CharacterReferenceAction = change switch
                {
                    "board" => "story-start",
                    "closed board" => "story-close",
                    "comic" => "story-comic-draft",
                    "render" => "video-render",
                    "edit lineage" => "edit",
                    _ => "clear"
                }
            });
        var review = ChatCharacterReferencePolicy.CaptureViewerAppend(owner, selected, 1024);
        Assert.Equal(allowed, review is not null);
        if (!allowed) return;

        Assert.Equal(primary.Id, review!.CopyPrimary().Id);
        Assert.Equal(selected.Id, review.Viewer.CopySource().Id);
        Assert.True(review.ConfirmsDigests(new string('a', 64), new string('b', 64)));
        Assert.False(review.ConfirmsDigests(new string('b', 64), new string('c', 64)));
        Assert.False(review.ConfirmsDigests(new string('a', 64), new string('a', 64)));
        primary.LocalPath += ".changed";
        Assert.NotEqual(review, ChatCharacterReferencePolicy.CaptureViewerAppend(owner, selected, 1024));

        static ChatAttachment Image(string id) =>
            new() { Id = id, LocalPath = id + ".png", FileName = id + ".png", MediaType = "image/png", SizeBytes = 20 };
    }

    [Fact]
    public async Task Viewer_reference_digest_uses_the_retained_handle_and_refuses_a_second_writer()
    {
        using var fixture = new ChatPinnedReferenceImageEditTests();
        byte[] bytes = ChatPinnedReferenceImageEditTests.NeutralPng;
        string path = Path.Combine(fixture.Root, "reviewed.png");
        await File.WriteAllBytesAsync(path, bytes);
        var image = new ChatAttachment { LocalPath = path, MediaType = "image/png", SizeBytes = bytes.Length };

        using (var readLease = ChatCharacterReferencePolicy.OpenViewerPinSource(image, 1024))
        {
            string digest = await ChatCharacterReferencePolicy.CaptureViewerPinDigestAsync(readLease, image, 1024, default);
            Assert.Equal(ChatPinnedReferenceImageEditTests.Digest(bytes), digest, ignoreCase: true);
            Assert.ThrowsAny<IOException>(() =>
            {
                using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
                writer.WriteByte(0);
            });
        }
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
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
