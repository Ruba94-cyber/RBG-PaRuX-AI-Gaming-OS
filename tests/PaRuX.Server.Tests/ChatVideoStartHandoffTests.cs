using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoStartHandoffTests
{
    internal static string Id() => Guid.NewGuid().ToString("N");

    [Theory]
    [InlineData("ordinary edited copy",true)]
    [InlineData("private",false)]
    [InlineData("fork",false)]
    [InlineData("foreign row",false)]
    [InlineData("duplicate id",false)]
    [InlineData("duplicate path",false)]
    [InlineData("protected",false)]
    [InlineData("interrupted",false)]
    [InlineData("unsupported",false)]
    public void The_source_is_one_exact_owned_ordinary_saved_image(string scenario,bool accept)
    {
        var (owner,row,image)=Sample();
        switch(scenario)
        {
            case "private": owner.IsIncognito=true; break;
            case "fork": owner.ParentMessageId=Id(); break;
            case "foreign row": row.CharacterReferenceOwnerId=Id(); break;
            case "duplicate id": owner.Messages.Add(new ChatMessage {Attachments=[new ChatAttachment {Id=image.Id,LocalPath=image.LocalPath+".png"}]}); break;
            case "duplicate path": owner.Messages.Add(new ChatMessage {Attachments=[new ChatAttachment {Id=Id(),LocalPath=image.LocalPath}]}); break;
            case "protected": row.SwitchedToUncensored=true; break;
            case "interrupted": row.IsStreaming=true; break;
            case "unsupported": image.MediaType="image/bmp"; break;
        }
        var actual=ChatVideoStartHandoff.Capture(owner,image);
        Assert.Equal(accept,actual is not null);
        if(actual is null)return;
        Assert.Null(actual.MessageId); // Ordinary verified edit-copy rows need not yet have a message ID.
        Conversation saved=JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(owner))!;
        Assert.True(ChatVideoStartHandoff.Matches(saved,actual));
        saved.Messages[0].Attachments[0].FileName="newer file label.png";
        Assert.False(ChatVideoStartHandoff.Matches(saved,actual));
    }

    [Theory]
    [InlineData("exact",true)]
    [InlineData("short",false)]
    [InlineData("malformed",false)]
    [InlineData("wrong-type",false)]
    [InlineData("retired",false)]
    public async Task The_review_uses_bounded_valid_pixels_and_freezes_the_existing_Generate_fingerprint(string scenario,bool accept)
    {
        var (owner,_,image)=Sample();
        if(scenario=="wrong-type") image.MediaType="image/jpeg";
        var exact=ChatVideoStartHandoff.Capture(owner,image)!;
        Assert.NotNull(exact);
        byte[] bytes=Png(0);
        if (scenario=="malformed") bytes[^1]^=1;
        if (scenario=="short") bytes=bytes[..^1];
        int calls=0;
        var review=await ChatVideoStartHandoff.ReadAsync(exact,new MemoryStream(bytes),
            ()=>scenario!="retired"||++calls<2,default);
        Assert.Equal(accept,review is not null);
        if (review is null) return;
        Assert.Equal(64,review.Header.Width);
        Assert.Equal(64,review.Header.Height);
        Assert.True(review.Fingerprint.Matches(bytes));
        var changed=(byte[])bytes.Clone(); changed[^1]^=1;
        Assert.False(review.Fingerprint.Matches(changed));
        using var display=review.OpenPreview();
        using var captured=new MemoryStream();
        await display.CopyToAsync(captured);
        Assert.Equal(bytes,captured.ToArray());
    }

    [Fact]
    public void Handoff_only_stages_cached_hidden_Create_and_revalidates_exact_held_bytes_before_Generate()
    {
        string shell=Source("MainWindow.Workspaces.cs",null);
        int start=shell.IndexOf("internal bool CanStageReviewedChatVideoStart()",StringComparison.Ordinal);
        string handoff=shell[start..shell.IndexOf("public void ShowMusicCreate()",start,StringComparison.Ordinal)];
        Assert.Contains("PeekPage(StudioWorkspace.Create)",handoff);
        Assert.Contains("TryStageReviewedChatVideoStart(start, Allowed)",handoff);
        Assert.DoesNotContain("EnsurePage(",handoff);
        Assert.DoesNotContain("ShowStudioWorkspace(",handoff);
        string viewer=Source("ChatView.xaml.cs","Views");
        Assert.Contains("ReferenceEquals(viewerImage.Source, reviewed.Preview)",viewer);
        Assert.Contains("TryStageReviewedChatVideoStart(transfer.Source, OwnsTransfer)",viewer);
        string create=Source("CreateWorkspaceView.cs","Views");
        int held=create.IndexOf("await ChatSession.Current.ReadPreparedChatVideoStartAsync(chatStart, ticket.Token)",StringComparison.Ordinal);
        int digest=create.IndexOf("pickedReview?.Matches(reviewedVideoReference)",held,StringComparison.Ordinal);
        int enhance=create.IndexOf("await ApplyPromptEnhancementAsync(_enhanceVideo",digest,StringComparison.Ordinal);
        Assert.True(held>=0&&digest>held&&enhance>digest);
        Assert.Contains("exactVideoSource?.Invoke() == false",create);
        Assert.Contains("ConversationChanged += OnChatVideoStartOwnerChanged",create);
        string lifecycle=Source("CreateWorkspaceView.VideoGallery.cs","Views");
        Assert.Contains("!ReferenceEquals(_stagedChatVideoStart, exact)",lifecycle);
        Assert.Contains("IsChatVideoStartVisitCurrent(exact)",lifecycle);
    }

    internal static (Conversation Owner,ChatMessage Row,ChatAttachment Image) Sample()
    {
        byte[] bytes=Png(0);
        var owner=new Conversation();
        string id=Id();
        var image=new ChatAttachment {Id=id,LocalPath=Path.Combine(Path.GetTempPath(),id+".png"),
            FileName="reviewed copy.png",MediaType="image/png",SizeBytes=bytes.Length};
        var row=new ChatMessage {Role="assistant",Content="Separate edited image copy",Attachments=[image]};
        owner.Messages.Add(row);
        return (owner,row,image);
    }

    internal static byte[] Png(byte shade)
    {
        using var png=new MemoryStream();
        png.Write([137,80,78,71,13,10,26,10]);
        byte[] header=new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header,64);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4),64);
        header[8]=8; // Eight-bit grayscale PNG.
        Write("IHDR"u8,header);
        using var compressed=new MemoryStream();
        using(var z=new ZLibStream(compressed,CompressionLevel.NoCompression,leaveOpen:true))
        {
            byte[] pixels=new byte[64*65];
            pixels[1]=shade;
            z.Write(pixels);
        }
        Write("IDAT"u8,compressed.ToArray());
        Write("IEND"u8,[]);
        return png.ToArray();

        void Write(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
        {
            Span<byte> size=stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(size,data.Length); png.Write(size);
            png.Write(type); png.Write(data);
            uint crc=0xffff_ffff;
            foreach(byte b in type) Step(b);
            foreach(byte b in data) Step(b);
            BinaryPrimitives.WriteUInt32BigEndian(size,~crc); png.Write(size);
            void Step(byte value)
            {
                crc^=value;
                for(int bit=0;bit<8;bit++) crc=(crc>>1)^((crc&1)!=0?0xedb8_8320u:0);
            }
        }
    }

    private static string Source(string name,string? folder)
    {
        for (DirectoryInfo? root=new(AppContext.BaseDirectory); root is not null; root=root.Parent)
        {
            string path=Path.Combine(root.FullName,"src","PaRuX.App",folder??string.Empty,name);
            if(File.Exists(path))return File.ReadAllText(path);
        }
        throw new FileNotFoundException(name);
    }
}
