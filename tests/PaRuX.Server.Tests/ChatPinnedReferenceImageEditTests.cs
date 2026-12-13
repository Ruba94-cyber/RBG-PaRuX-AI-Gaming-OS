using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatPinnedReferenceImageEditTests : IDisposable
{
    internal const string BenignEdit = "Put a blue scarf on the paper lighthouse mascot.";
    internal static readonly byte[] NeutralPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAoAAAAFgAQAAAAADGvWRAAAAMklEQVR42u3BMQEAAADCoPVPbQwfoAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAOBvb2AAAdIANWAAAAAASUVORK5CYII=");
    internal static readonly byte[] OtherNeutralPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAoAAAAFoAQAAAADvSXf8AAAAMklEQVR42u3BAQ0AAADCoPdP7ewBFAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA3cegAATDOVLsAAAAASUVORK5CYII=");
    internal readonly string Root = Directory.CreateTempSubdirectory("pinned-image-edit-").FullName;

    [Theory]
    [InlineData("Edit the pinned character reference: Blue scarf.", "Blue scarf.")]
    [InlineData("Modifica il riferimento fissato del personaggio: Aggiungi una sciarpa.", "Aggiungi una sciarpa.")]
    [InlineData("Edit the pinned character reference", "")]
    [InlineData("Edit the pinned character reference : Blue scarf.", "")]
    [InlineData("Edit the pinned character reference: Blue scarf.\nSecond line.", "")]
    [InlineData("Edit the pinned character reference: ", "")]
    public void Explicit_pin_edit_is_scoped_even_when_the_selected_pin_is_missing(string raw, string instruction) =>
        Assert.Equal(("edit-pinned-reference", instruction),
            ChatCharacterReferencePolicy.Parse(raw, RouteKind.ImageEdit, hasPin: false));

    [Fact]
    public void Mentions_are_not_pinned_edit_authorization()
    {
        Assert.Null(ChatCharacterReferencePolicy.Parse("What does Edit the pinned character reference mean?", RouteKind.ChatNormal, true).Action);
        Assert.Null(ChatCharacterReferencePolicy.Parse("Try: Edit the pinned character reference: Blue scarf.", RouteKind.ImageEdit, true).Action);
        Assert.Equal(ChatCharacterReferencePolicy.Edit,
            ChatCharacterReferencePolicy.Parse("/character add a blue scarf", RouteKind.ImageEdit, true).Action);
    }

    [Fact]
    public async Task Current_selected_pin_and_request_use_only_the_exact_bytes_in_a_saved_chat()
    {
        var (owner, _, _, _) = Build();
        Conversation reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(owner))!;
        var snapshot = Assert.IsType<ChatCharacterReferencePolicy.PinnedImageEditSnapshot>(
            ChatCharacterReferencePolicy.CapturePinnedImageEdit(reopened, reopened.Messages[^1], 1024));
        Assert.Equal(2, snapshot.Input.SelectedIndex);
        Assert.Equal(reopened.Messages[0].Attachments[1].LocalPath, snapshot.Input.SourcePath);
        Assert.Equal(BenignEdit, snapshot.Input.Prompt);
        Assert.Equal(Convert.ToBase64String(NeutralPng), await ChatCharacterReferencePolicy.ReadSourceAsync(
            snapshot.Input.CopySource(), snapshot.Input.Digest, 1024, default));

        byte[] replacement = NeutralPng.ToArray();
        replacement[^1] ^= 1;
        await File.WriteAllBytesAsync(snapshot.Input.SourcePath, replacement);
        await Assert.ThrowsAsync<IOException>(() => ChatCharacterReferencePolicy.ReadSourceAsync(
            snapshot.Input.CopySource(), snapshot.Input.Digest, 1024, default));
    }

    [Theory]
    [InlineData("repin-same-file")]
    [InlineData("clear")]
    [InlineData("selected-index")]
    [InlineData("both-paths-same-bytes")]
    [InlineData("both-digests")]
    [InlineData("prompt")]
    [InlineData("request-id")]
    [InlineData("reply-id")]
    [InlineData("duplicate-pin")]
    [InlineData("duplicate-reply")]
    [InlineData("different-file-name")]
    [InlineData("other-chat")]
    [InlineData("shadow-request")]
    [InlineData("incognito")]
    public void Frozen_edit_changes_are_not_accepted_as_the_reviewed_input(string change)
    {
        var (owner, pin, request, reply) = Build();
        var original = Assert.IsType<ChatCharacterReferencePolicy.PinnedImageEditSnapshot>(
            ChatCharacterReferencePolicy.CapturePinnedImageEdit(owner, reply, 1024));
        switch (change)
        {
            case "repin-same-file":
                ChatMessage repin = ConversationBranching.CloneMessage(pin);
                repin.MessageId = Id();
                owner.Messages.Add(repin);
                break;
            case "clear": owner.Messages.Add(new() { Role = "user", CharacterReferenceAction = "clear", CharacterReferenceOwnerId = owner.Id }); break;
            case "selected-index":
                pin.CharacterReferenceIndex = 1;
                pin.CharacterReferenceDigest = pin.CharacterReferenceDigests![0];
                break;
            case "both-paths-same-bytes":
                string path = Save(NeutralPng).LocalPath;
                pin.Attachments[1].LocalPath = request.Attachments[0].LocalPath = path;
                break;
            case "both-digests":
                request.CharacterReferenceDigest = pin.CharacterReferenceDigest = pin.CharacterReferenceDigests![1] = Digest(OtherNeutralPng);
                break;
            case "prompt": request.Content = "Place the mascot by a desk lamp."; break;
            case "request-id": request.MessageId = Id(); break;
            case "reply-id": reply.MessageId = Id(); break;
            case "duplicate-pin": owner.Messages.Add(new() { MessageId = pin.MessageId }); break;
            case "duplicate-reply": owner.Messages.Add(new() { MessageId = reply.MessageId }); break;
            case "different-file-name": request.Attachments[0].FileName = "another.png"; break;
            case "other-chat": request.CharacterReferenceOwnerId = Id(); break;
            case "shadow-request": owner.Messages.Insert(owner.Messages.IndexOf(reply), new() { Role = "user", Content = "Other request" }); break;
            case "incognito": owner.IsIncognito = true; break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
        Assert.NotEqual(original, ChatCharacterReferencePolicy.CapturePinnedImageEdit(owner, reply, 1024));
        Assert.Equal(BenignEdit, original.Input.Prompt);
    }

    [Fact]
    public void Pinned_edit_restart_and_generic_retry_do_not_replay_without_receipt()
    {
        var (owner, _, request, reply) = Build();
        Assert.True(ChatCharacterReferencePolicy.HasPinnedImageEditBinding(owner, reply));
        Assert.False(ChatCharacterReferencePolicy.CanRecoverMedia(owner, reply));
        Assert.Null(ChatCharacterReferencePolicy.PlanRenderRetry(owner, reply, 1024).Plan);
        var fork = ConversationBranching.Duplicate(owner);
        Assert.Null(ChatCharacterReferencePolicy.CapturePinnedImageEditInput(fork, BenignEdit, 1024));
        Assert.False(ChatCharacterReferencePolicy.CanRecoverMedia(fork, fork.Messages[^1]));
        request.CharacterStoryLifecycleParentId = reply.CharacterStoryLifecycleParentId = null;
        Assert.False(ChatCharacterReferencePolicy.HasPinnedImageEditBinding(owner, reply));
        Assert.True(ChatCharacterReferencePolicy.CanRecoverMedia(owner, reply)); // Existing ordinary character edit.
    }

    [Fact]
    public void Output_requires_a_supported_bounded_image_payload_not_a_server_file_path()
    {
        Assert.True(ChatCharacterReferencePolicy.IsPinnedImageEditOutput(OtherNeutralPng, "image/png"));
        Assert.False(ChatCharacterReferencePolicy.IsPinnedImageEditOutput(OtherNeutralPng, "video/mp4"));
        Assert.False(ChatCharacterReferencePolicy.IsPinnedImageEditOutput(OtherNeutralPng, "image/jpeg"));
        Assert.False(ChatCharacterReferencePolicy.IsPinnedImageEditOutput(OtherNeutralPng[..^1], "image/png"));
        Assert.False(ChatCharacterReferencePolicy.IsPinnedImageEditOutput(FramedButMissingImageData(), "image/png"));
        byte[] oversized = OtherNeutralPng.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(oversized.AsSpan(16), 8193);
        Assert.False(ChatCharacterReferencePolicy.IsPinnedImageEditOutput(oversized, "image/png"));
        Assert.False(ChatCharacterReferencePolicy.IsPinnedImageEditOutput([], "image/png"));
    }

    internal static byte[] FramedButMissingImageData()
    {
        byte[] framed = OtherNeutralPng.ToArray();
        int idat = framed.AsSpan().IndexOf("IDAT"u8);
        Assert.True(idat >= 0);
        "JUNK"u8.CopyTo(framed.AsSpan(idat, 4));
        Assert.True(framed.AsSpan().StartsWith(OtherNeutralPng.AsSpan(0, 8)));
        Assert.True(framed.AsSpan().EndsWith(OtherNeutralPng.AsSpan(^12)));
        return framed;
    }

    internal (Conversation Owner, ChatMessage Pin, ChatMessage Request, ChatMessage Reply) Build()
    {
        var owner = new Conversation();
        var first = Save(OtherNeutralPng);
        var current = Save(NeutralPng);
        string digest = Digest(NeutralPng);
        var pin = new ChatMessage
        {
            MessageId = Id(), Role = "user", CharacterReferenceAction = "pin", CharacterReferenceOwnerId = owner.Id,
            CharacterReferenceIndex = 2, CharacterReferenceDigest = digest,
            CharacterReferenceDigests = [Digest(OtherNeutralPng), digest], Attachments = [first, current]
        };
        var request = new ChatMessage
        {
            MessageId = Id(), Role = "user", Content = BenignEdit, CharacterReferenceAction = "edit",
            CharacterReferenceOwnerId = owner.Id, CharacterReferenceDigest = digest,
            CharacterStoryLifecycleParentId = pin.MessageId, Attachments = [new()
            {
                Id = current.Id, FileName = current.FileName, LocalPath = current.LocalPath, MediaType = current.MediaType, SizeBytes = current.SizeBytes
            }]
        };
        var reply = new ChatMessage
        {
            MessageId = Id(), Role = "assistant", CharacterReferenceAction = "render", CharacterReferenceOwnerId = owner.Id,
            CharacterStoryLifecycleParentId = pin.MessageId, MediaJobKind = "edit", MediaJobState = "failed"
        };
        owner.Messages.AddRange([pin, request, reply]);
        return (owner, pin, request, reply);
    }

    private ChatAttachment Save(byte[] bytes)
    {
        string name = Id() + ".png", path = Path.Combine(Root, name);
        File.WriteAllBytes(path, bytes);
        return new() { Id = Id(), FileName = name, LocalPath = path, MediaType = "image/png", SizeBytes = bytes.Length };
    }

    private static string Id() => Guid.NewGuid().ToString("N");
    internal static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    public void Dispose() => Directory.Delete(Root, recursive: true);
}
