using PaRuX.Contracts;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatNumberedPinnedVideoTests
{
    [Theory]
    [InlineData("Animate the pinned character reference 2: Slow pan.", "2: Slow pan.")]
    [InlineData("Anima il riferimento fissato del personaggio 2: Lento.", "2: Lento.")]
    [InlineData("Animate the pinned character reference 02: Slow pan.", "")]
    [InlineData("Animate the pinned character reference 9: Slow pan.", "")]
    [InlineData("Animate the pinned character reference 2: first\nsecond", "")]
    [InlineData("Animate the pinned character reference 2: first\u2029second", "")]
    public void Only_explicit_canonical_numbered_command_provides_motion(string text, string expected) =>
        Assert.Equal(("animate-numbered-pinned-reference", expected),
            ChatCharacterReferencePolicy.Parse(text, RouteKind.Video, hasPin: true));

    [Theory]
    [InlineData("exact", true)]
    [InlineData("fork", false)]
    [InlineData("private", false)]
    [InlineData("duplicate-id", false)]
    [InlineData("other-ordinal", false)]
    [InlineData("duplicate-pin", false)]
    [InlineData("same-pin-new-roster", false)]
    [InlineData("active-command", false)]
    [InlineData("no-number-witness", false)]
    [InlineData("old-version", false)]
    [InlineData("reordered", false)]
    public void Saved_numbered_receipt_can_only_rebind_the_original_ordinary_reference(string change, bool accepted)
    {
        var (owner, pin, request, reply, receipt) = Build();
        Assert.Equal(1,pin.CharacterReferenceIndex);
        Assert.Equal(pin.Attachments[0].Id, ChatCharacterReferencePolicy.ChoosePinnedVideoReference(owner, 10_000)!.Image.Id);
        Assert.NotEqual(pin.Attachments[0].Id, receipt.SourceId);
        Assert.Equal(pin.Attachments[1].Id, receipt.SourceId);
        Assert.Equal(2, receipt.ReferenceNumber);
        Assert.Equal(2, receipt.Version);
        switch (change)
        {
            case "fork": owner.ParentConversationId = Guid.NewGuid().ToString("N"); break;
            case "private": owner.IsIncognito = true; break;
            case "duplicate-id": pin.Attachments[0].Id = pin.Attachments[1].Id; break;
            case "other-ordinal": request.CharacterReferenceIndex = reply.CharacterReferenceIndex = 1; break;
            case "duplicate-pin": owner.Messages.Insert(0, ConversationBranching.CloneMessage(pin)); break;
            case "same-pin-new-roster": pin.Attachments[0].FileName = "another.png"; break;
            case "active-command": reply.CharacterReferenceIndex = request.CharacterReferenceIndex = null; break;
            case "no-number-witness": reply.PinnedVideoGeneration = receipt with { ReferenceSetSha256 = null }; break;
            case "old-version": reply.PinnedVideoGeneration = receipt with { Version = 1 }; break;
            case "reordered": pin.Attachments.Reverse(); pin.CharacterReferenceDigests!.Reverse(); pin.CharacterReferenceIndex = 2; break;
        }
        var copy = System.Text.Json.JsonSerializer.Deserialize<Conversation>(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(owner))!;
        Assert.Equal(accepted, ChatCharacterReferencePolicy.MatchSavedNumberedPinnedVideo(copy, receipt, 10_000) is not null);
    }

    [Fact]
    public async Task Selected_local_png_bytes_pass_the_existing_core_start_image_admission()
    {
        var root = Directory.CreateTempSubdirectory("numbered-pin-bytes");
        try
        {
            var (owner, pin, _, _, _) = Build();
            byte[] alternate = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAoAAAAFoAQAAAADvSXf8AAAAMklEQVR42u3BAQ0AAADCoPdP7ewBFAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA3cegAATDOVLsAAAAASUVORK5CYII=");
            byte[][] source = [ChatPinnedReferenceVideoTests.NeutralLandscape, alternate];
            for (int i = 0; i < source.Length; i++)
            {
                var image = pin.Attachments[i];
                image.LocalPath = Path.Combine(root.FullName, image.Id + ".png");
                image.SizeBytes = source[i].Length;
                await File.WriteAllBytesAsync(image.LocalPath, source[i]);
                pin.CharacterReferenceDigests![i] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(source[i]));
            }
            pin.CharacterReferenceDigest = pin.CharacterReferenceDigests![0];
            var selection = Assert.IsType<ChatCharacterReferencePolicy.NumberedPinnedVideoReference>(
                ChatCharacterReferencePolicy.ChooseNumberedPinnedVideoReference(owner, 2, 1024));
            byte[] held = Convert.FromBase64String(await ChatCharacterReferencePolicy.ReadSourceAsync(
                selection.Source.Image, selection.Source.Digest, 1024, default));
            Assert.Equal(alternate, held);
            Assert.False(held.SequenceEqual(source[0]));
            Assert.Equal(360, MediaStartImageValidator.ValidateForVideo(held, 640, 360).Height);
            await File.WriteAllBytesAsync(selection.Source.Image.LocalPath, source[0]);
            await Assert.ThrowsAsync<IOException>(() => ChatCharacterReferencePolicy.ReadSourceAsync(
                selection.Source.Image, selection.Source.Digest, 1024, default));
            Assert.Equal(1, pin.CharacterReferenceIndex);
        }
        finally { root.Delete(true); }
    }

    internal static (Conversation Owner, ChatMessage Pin, ChatMessage Request, ChatMessage Reply,
        PinnedVideoGenerationRequest Receipt) Build()
    {
        Conversation owner = new() { Title = "Ordinary synthetic fixture" };
        var first = new ChatAttachment { Id = Guid.NewGuid().ToString("N"), LocalPath = Path.GetFullPath("fixture-one.png"), FileName = "one.png", MediaType = "image/png", SizeBytes = 20 };
        var second = new ChatAttachment { Id = Guid.NewGuid().ToString("N"), LocalPath = Path.GetFullPath("fixture-two.png"), FileName = "two.png", MediaType = "image/png", SizeBytes = 24 };
        string pinId = Guid.NewGuid().ToString("N"), one = new('a',64), two = new('b',64);
        ChatMessage pin = new()
        {
            Role="user", MessageId=pinId, CharacterReferenceAction=ChatCharacterReferencePolicy.Pin,
            CharacterReferenceOwnerId=owner.Id, CharacterReferenceDigest=one,
            CharacterReferenceDigests=[one,two], CharacterReferenceIndex=1, Attachments=[first,second]
        };
        ChatMessage request = new()
        {
            Role="user", Content="Slow pan.", MessageId=Guid.NewGuid().ToString("N"), Attachments=[second],
            CharacterReferenceAction=ChatCharacterReferencePolicy.Video, CharacterReferenceOwnerId=owner.Id,
            CharacterReferenceDigest=two, CharacterReferenceIndex=2, CharacterStoryLifecycleParentId=pinId
        };
        ChatMessage reply = new()
        {
            Role="assistant", MessageId=Guid.NewGuid().ToString("N"), MediaJobKind="video",
            CharacterReferenceAction=ChatCharacterReferencePolicy.VideoRender, CharacterReferenceOwnerId=owner.Id,
            CharacterReferenceIndex=2, CharacterStoryLifecycleParentId=pinId
        };
        owner.Messages.AddRange([pin,request,reply]);
        var chosen = Assert.IsType<ChatCharacterReferencePolicy.NumberedPinnedVideoReference>(
            ChatCharacterReferencePolicy.ChooseNumberedPinnedVideoReference(owner, 2, 10_000));
        request.CharacterReferenceSetSha256 = reply.CharacterReferenceSetSha256 = chosen.SetSha256;
        var snapshot = Assert.IsType<ChatCharacterReferencePolicy.PinnedVideoSnapshot>(
            ChatCharacterReferencePolicy.CapturePinnedVideo(owner,reply,10_000));
        var receipt = Assert.IsType<PinnedVideoGenerationRequest>(ChatCharacterReferencePolicy.CapturePinnedVideoGeneration(snapshot,
            new MediaJobRequest { Type="video", Prompt=ChatCharacterReferencePolicy.VideoPrompt(request.Content),
                Width=640,Height=352,DurationSeconds=2,Fps=16,Steps=20,Seed=-1 }));
        reply.PinnedVideoGeneration=receipt;
        return (owner,pin,request,reply,receipt);
    }
}
