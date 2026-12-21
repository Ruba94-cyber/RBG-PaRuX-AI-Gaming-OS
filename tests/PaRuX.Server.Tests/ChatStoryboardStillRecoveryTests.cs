using System.Security.Cryptography;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Server.Tests.ChatStoryboardMotionStillReuseTests;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class ChatStoryboardStillRecoveryTests
{
    [Theory]
    [InlineData("ordinary")]
    [InlineData("optional-row-ids")]
    [InlineData("other-scene")]
    [InlineData("foreign-owner")]
    [InlineData("pending")]
    [InlineData("newer-attempt")]
    [InlineData("adopted")]
    [InlineData("ambiguous")]
    [InlineData("wrong-extension")]
    [InlineData("private")]
    [InlineData("fork")]
    public void Only_the_exact_direct_saved_attempt_can_be_reviewed_at_the_current_scene(string mode)
    {
        using var root = new Scratch();
        var owner = mode == "adopted" ? CreateAdoptedStory(root.Path) : CreateStory(root.Path);
        var render=owner.Messages.Single(row=>row.CharacterReferenceAction==Render);
        var source=render.Attachments.Single();
        string recorded = source.LocalPath;
        // Real historical writer generated an independent name, not the attachment ID.
        source.Id = mode == "adopted" ? source.Id : Guid.NewGuid().ToString("N");
        File.Delete(recorded);
        if (mode=="optional-row-ids")
        {
            owner.Messages.Single(row=>row.CharacterReferenceAction==Pin).MessageId=null;
            owner.Messages[owner.Messages.IndexOf(render)-1].MessageId=null;
            render.MessageId=null;
        }
        if (mode=="foreign-owner") render.CharacterReferenceOwnerId=Guid.NewGuid().ToString("N");
        if (mode=="pending") render.MediaJobState=ChatMediaJobReconciler.Running;
        if (mode=="newer-attempt")
        {
            var board=ReadStoryboard(owner)!;
            owner.Messages.Add(new ChatMessage {Role="user",CharacterReferenceAction=Edit,CharacterReferenceOwnerId=owner.Id,
                CharacterStoryScopeId=board.ScopeId, CharacterStorySceneId=board.Scenes[0].RevisionId});
        }
        if (mode=="ambiguous") owner.Messages.Add(new ChatMessage {Role="assistant", MediaJobId=render.MediaJobId});
        if (mode=="wrong-extension") source.LocalPath=Path.ChangeExtension(recorded,".PNG");
        if (mode=="private") owner.IsIncognito=true;
        if (mode=="fork") owner.ParentConversationId=Guid.NewGuid().ToString("N");
        var selected=CaptureMissingStoryboardStill(owner,mode is "adopted" or "other-scene"?2:1,Limit);
        Assert.Equal(mode is "ordinary" or "optional-row-ids",selected is not null);
        if (selected is not null)
        {
            Assert.Equal(Path.GetFileName(recorded), selected.Leaf);
            Assert.Equal(source.Id, selected.Asset.AttachmentId);
            Assert.NotEqual(source.Id + ".png", selected.Leaf);
            Assert.Equal(render.CharacterReferenceDigest,selected.Asset.Sha256);
        }
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("same-size-wrong")]
    [InlineData("truncated")]
    [InlineData("bad-crc-even-with-exact-digest")]
    [InlineData("retired")]
    [InlineData("cancelled")]
    public async Task Held_PNG_must_match_exact_length_digest_and_complete_checked_structure(string mode)
    {
        using var root = new Scratch();
        var owner=CreateStory(root.Path);
        var target=CaptureMissingStoryboardStill(owner,1,Limit)!;
        Assert.NotNull(target);
        byte[] bytes=Png.ToArray();
        if (mode is "same-size-wrong" or "bad-crc-even-with-exact-digest") bytes[^1]^=1;
        if (mode=="truncated") bytes=bytes[..^1];
        if (mode=="bad-crc-even-with-exact-digest")
            target=target with {Asset=target.Asset with {Sha256=Convert.ToHexString(SHA256.HashData(bytes))}};
        using var held=new MemoryStream(bytes,writable:false);
        if (mode=="cancelled")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>VerifyMissingStoryboardStillAsync(held,target,()=>true,new(true)));
            return;
        }
        int checks=0;
        var exact=await VerifyMissingStoryboardStillAsync(held,target,()=>mode!="retired" || ++checks<2,default);
        if(mode=="exact") Assert.Equal(Png,exact);
        else Assert.Null(exact);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("reappeared")]
    [InlineData("unexpected-entry")]
    [InlineData("unreadable")]
    [InlineData("wrong-folder")]
    public void Only_a_confirmed_absent_exact_PNG_leaf_qualifies_without_opening_it(string mode)
    {
        using var root = new Scratch();
        string leaf = Guid.NewGuid().ToString("N");
        string path = Path.Combine(root.Path, leaf + ".png");
        if (mode == "wrong-folder") path = Path.Combine(root.Path, "unmanaged", leaf + ".png");
        int reads = 0;
        var absent = StoryMissingCopyPath.PositivelyAbsent(path, leaf, root.Path, _ => { }, _ =>
        {
            if (mode == "unreadable") throw new UnauthorizedAccessException();
            if (++reads == 2 && mode == "reappeared") return FileAttributes.Normal;
            throw new FileNotFoundException();
        }, (_, _) => mode == "unexpected-entry" ? [path] : [], extension: ".png");
        Assert.Equal(mode == "missing", absent);
        if (mode == "wrong-folder") Assert.Equal(0, reads);
    }

    [Fact]
    public void The_general_Chat_command_uses_simple_exact_ordinals_without_arguments_or_model_dispatch()
    {
        Assert.Equal(1,MissingStoryboardStillNumber("Restore the missing image for storyboard scene 1"));
        Assert.Equal(12,MissingStoryboardStillNumber("Ripristina l’immagine mancante della scena 12 dello storyboard"));
        Assert.Equal(0,MissingStoryboardStillNumber("Restore the missing image for storyboard scene 01"));
        Assert.Null(MissingStoryboardStillNumber("Restore the missing image for storyboard scene 1 and run"));
        DirectoryInfo? root=new(AppContext.BaseDirectory);
        while(root is not null && !File.Exists(Path.Combine(root.FullName,"PaRuX.sln"))) root=root.Parent;
        Assert.NotNull(root);
        string Read(string part)=>File.ReadAllText(Path.Combine(root!.FullName,"src","PaRuX.App",part));
        string view=Read("Views/ChatView.StoryStillRecovery.cs");
        int held=view.IndexOf("OpenOrdinaryWindowsStageRead(source)",StringComparison.Ordinal);
        int check=view.IndexOf("await ChatCharacterReferencePolicy.VerifyMissingStoryboardStillAsync",StringComparison.Ordinal);
        int confirm=view.IndexOf("await consent.ShowAsync()",StringComparison.Ordinal);
        int restore=view.IndexOf("await session.RestoreMissingStoryboardStillAsync",StringComparison.Ordinal);
        Assert.True(held>=0 && check>held && confirm>check && restore>confirm);
        Assert.Contains("DefaultButton = ContentDialogButton.Close",view);
        string session=Read("Services/ChatSession.StoryStillRecovery.cs");
        Assert.Contains("TryOpenExistingLocalReadDirectory(review.Directory",session);
        Assert.Contains("OpenWindowsStage(working, needRead: true)",session);
        Assert.Contains("HistoryStore.PublishMissingStoryboardStill",session);
        Assert.Contains("RenameWindowsStage(output.SafeFileHandle, review.Destination)",session);
        Assert.Contains("DiscardWindowsStage(output.SafeFileHandle)",session);
        Assert.DoesNotContain("File.Delete",session);
        Assert.DoesNotContain("RunTrackedMediaJob",session);
    }

    internal sealed class Scratch : IDisposable
    {
        private readonly DirectoryInfo _root=Directory.CreateTempSubdirectory("px-story-still-restore-");
        public string Path => _root.FullName;
        public void Dispose()=>_root.Delete(true);
    }
}
