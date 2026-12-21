using System.Buffers.Binary;
using System.Security.Cryptography;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class ChatWavNarrationHandoffTests
{
    [Theory]
    [InlineData("exact")]
    [InlineData("same-size-other-samples")]
    [InlineData("truncated")]
    [InlineData("junk-metadata")]
    [InlineData("cancelled")]
    public async Task Held_PCM_review_binds_exact_current_bytes_and_refuses_conversion(string mode)
    {
        var (owner,row,asset) = Fixture();
        byte[] raw = Tone(700);
        if (mode == "junk-metadata")
        {
            raw = [.. raw.AsSpan(0, 12), .. "JUNK"u8, 2, 0, 0, 0, 3, 4, .. raw.AsSpan(12)];
            BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(4,4), raw.Length-8);
            asset.SizeBytes = raw.Length;
        }
        var source = ChatWavNarrationHandoff.CaptureSource(owner,row,asset)!;
        if (mode == "cancelled")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                ChatWavNarrationHandoff.VerifyAsync(source,new MemoryStream(raw),()=>true,new CancellationToken(true)));
            return;
        }
        var original = await ChatWavNarrationHandoff.VerifyAsync(source,
            new MemoryStream(mode=="truncated"?raw[..^1]:raw),()=>true,default);
        if (mode is "truncated" or "junk-metadata")
        {
            Assert.Null(original);
            return;
        }
        Assert.NotNull(original);
        Assert.Equal(raw,original.Value.Audio.Bytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(raw)),original.Value.Review.Sha256);
        if(mode=="same-size-other-samples")
        {
            var other = await ChatWavNarrationHandoff.VerifyAsync(source,new MemoryStream(Tone(500)),()=>true,default);
            Assert.NotNull(other);
            Assert.Equal(original.Value.Review.Size,other.Value.Review.Size);
            Assert.NotEqual(original.Value.Review,other.Value.Review);
        }
    }

    [Theory]
    [InlineData("previously-detached")]
    [InlineData("occupied")]
    [InlineData("orphan-voice")]
    [InlineData("ambiguous-file")]
    [InlineData("private")]
    [InlineData("fork")]
    public void Ambiguous_or_private_source_and_any_old_voice_do_not_qualify(string mode)
    {
        var (owner,row,asset) = Fixture();
        var target = ChatWavNarrationHandoff.CaptureTarget(owner, 1)!;
        Assert.NotNull(target);
        var source = ChatWavNarrationHandoff.CaptureSource(owner,row,asset)!;
        Assert.NotNull(source);
        if (mode is "previously-detached" or "occupied" or "orphan-voice")
        {
            var pcm = StoryNarrationWav.Parse(Tone(620));
            var existing = Marker(owner,target,pcm.Receipt(Id()));
            owner.Messages.Add(existing);
            if (mode == "previously-detached") owner.Messages.Add(new ChatMessage {Role="assistant",MessageId=Id(),
                CharacterReferenceOwnerId=owner.Id, CharacterReferenceAction=StoryNarrationClear,
                CharacterStoryScopeId=target.Scene.ScopeId, CharacterStorySceneId=target.Scene.RevisionId});
            if (mode == "orphan-voice") existing.CharacterStoryScopeId = Id();
            Assert.Null(ChatWavNarrationHandoff.CaptureTarget(owner,1));
            return;
        }
        if (mode == "ambiguous-file") owner.Messages.Add(new ChatMessage {Role="assistant",Attachments=[asset]});
        if (mode == "private") owner.IsIncognito = true;
        if (mode == "fork") owner.ParentConversationId = Id();
        Assert.False(ChatWavNarrationHandoff.MatchesSource(owner,source));
    }

    [Fact]
    public void The_card_confirmation_only_publishes_the_same_held_WAV_with_exact_current_SQLite_evidence()
    {
        DirectoryInfo? root=new(AppContext.BaseDirectory);
        while(root is not null && !File.Exists(Path.Combine(root.FullName,"PaRuX.sln"))) root=root.Parent;
        Assert.NotNull(root);
        string Read(string relative)=>File.ReadAllText(Path.Combine(root!.FullName,"src","PaRuX.App",relative));
        string view=Read("Views/ChatView.AudioAttachments.cs");
        int held=view.IndexOf("OpenOrdinaryWindowsStageRead(source.Path)",StringComparison.Ordinal);
        int check=view.IndexOf("VerifyAsync(source, heldSource, OwnsSource, ct)",StringComparison.Ordinal);
        int confirm=view.IndexOf("await dialog.ShowAsync()",StringComparison.Ordinal);
        int save=view.IndexOf("CommitReviewedChatWavNarrationAsync(owner, checkpoint, source, exact",StringComparison.Ordinal);
        Assert.True(held>=0 && check>held && confirm>check && save>confirm);
        Assert.Contains("DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = false",view);
        Assert.Contains("confirmed is not { } exact || !OwnsTarget(exact)",view);
        string session=Read("Services/ChatSession.StoryNarration.cs");
        Assert.Contains("verified.Review != proof",session);
        Assert.Contains("VerifyWindowsHandle(heldSource.SafeFileHandle, source.Path)",session);
        string stage=Read("Services/StoryNarrationWav.cs").Split("CommitReviewedWaveCopyAsync")[1].Split("internal static bool IsReceipt")[0];
        Assert.Contains("OpenWindowsStage(staging, needRead: true)",stage);
        Assert.Contains("RenameWindowsStage(output.SafeFileHandle, final)",stage);
        Assert.Contains("DiscardWindowsStage(output.SafeFileHandle)",stage);
        Assert.DoesNotContain("File.Delete",stage);
        string history=Read("Services/HistoryStore.cs").Split("SaveReviewedChatWavNarration")[1].Split("SaveNamedStoryboardSceneEdit")[0];
        Assert.Contains("Matches(durable)",history);
        Assert.Contains("requireNoStoryRenderResume: true",history);
    }

    internal static (Conversation Owner,ChatMessage Row,ChatAttachment Asset) Fixture()
    {
        var owner = new Conversation();
        var pin = Edit(Pin,"Reference");
        pin.CharacterReferenceDigest = new('A',64);
        pin.Attachments = [new ChatAttachment {LocalPath=Path.Combine(Path.GetTempPath(),Id()+".png"),
            FileName="reference.png",MediaType="image/png",SizeBytes=80}];
        var board = Edit(StoryStart,"Lighthouse");
        Edit(StoryScene,"Porch | Dawn | Pan",board.MessageId);
        Edit(StoryScene,"Roof | Dusk | Hold",board.MessageId);
        var asset=new ChatAttachment {LocalPath=Path.Combine(Path.GetTempPath(),Id()+".wav"),MediaType="audio/wav",
            SizeBytes=Tone(700).Length,FileName="story-source.wav"};
        var row=new ChatMessage {Role="assistant",MessageId=Id(),Attachments=[asset]};
        owner.Messages.Add(row);
        return (owner,row,asset);

        ChatMessage Edit(string action,string text,string? scope=null)
        {
            var marker=new ChatMessage {Role="user",MessageId=Id(),CharacterReferenceOwnerId=owner.Id,
                CharacterReferenceAction=action,CharacterStoryScopeId=scope,Content=text};
            owner.Messages.Add(marker);
            return marker;
        }
    }

    internal static ChatMessage Marker(Conversation owner,ChatWavNarrationHandoff.Target target,StoryNarrationReceipt receipt) =>
        new() {Role="assistant",MessageId=Id(),Content="Reviewed local WAV copy",CharacterReferenceOwnerId=owner.Id,
            CharacterReferenceAction=StoryNarration,CharacterStoryScopeId=target.Scene.ScopeId,
            CharacterStorySceneId=target.Scene.RevisionId,CharacterStoryNarration=receipt};

    internal static string Id()=>Guid.NewGuid().ToString("N");

    internal static byte[] Tone(int frequency)
    {
        const int rate=16_000, frames=1600;
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write("RIFF"u8); writer.Write(36+frames*2); writer.Write("WAVEfmt "u8); writer.Write(16);
        writer.Write((short)1); writer.Write((short)1); writer.Write(rate); writer.Write(rate*2);
        writer.Write((short)2); writer.Write((short)16); writer.Write("data"u8); writer.Write(frames*2);
        for (int i=0;i<frames;i++) writer.Write((short)(8000*Math.Sin(2*Math.PI*frequency*i/rate)));
        return buffer.ToArray();
    }
}
