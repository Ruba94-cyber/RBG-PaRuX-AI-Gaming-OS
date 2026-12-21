using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class StoryClipStartComparisonTests
{
    internal static readonly byte[] Png = Convert.FromHexString("89504E470D0A1A0A0000000D4948445200000040000000400806000000AA6971DE0000009849444154789CEDD03111002010C0B097834EC462036464A043F65EE7EC757F363A406B800ED01AA003B406E800AD013A406B800ED01AA003B406E800AD013A406B800ED01AA003B406E800AD013A406B800ED01AA003B406E800AD013A406B800ED01AA003B406E800AD013A406B800ED01AA003B406E800AD013A406B800ED01AA003B406E800AD013A406B800ED01AA003B406E800ED01CB85F259FB12C9600000000049454E44AE426082");

    [Fact]
    public async Task The_only_compared_input_is_the_exact_current_clip_request_png_never_the_active_pin()
    {
        using var sample = new ChatStoryExportSelectionTests();
        var (owner, selected, source, _) = Prepare(sample);
        var pin = owner.Messages.First(row => row.CharacterReferenceAction == Pin).Attachments.Single();
        Assert.NotEqual(pin.Id, source.Id);
        var review = Assert.IsType<StoryClipStartComparison.Choice>(StoryClipStartComparison.Capture(owner, selected, StoryMissingCopyTests.Limit));
        Assert.Equal(source.Id, review.Source.Id);
        Assert.Equal(source.LocalPath, review.Source.Path);
        Assert.Equal(selected.Receipt.StartImageSha256, review.Source.Sha256, ignoreCase: true);
        Assert.Equal(selected.RenderRowId, review.Evidence.ReplyId);
        using var ready = await StoryClipStartComparison.ReadAsync(review, sample.Root, () => true, default, File.OpenRead);
        Assert.NotNull(ready);
        Assert.Equal(Png, ready.Bytes);
        Assert.Equal(Png, File.ReadAllBytes(source.LocalPath));
    }

    [Theory]
    [InlineData("old-revision")]
    [InlineData("private")]
    [InlineData("fork")]
    [InlineData("ambiguous")]
    [InlineData("later")]
    [InlineData("substitute-pin")]
    [InlineData("different-source-digest")]
    [InlineData("different-start-receipt")]
    [InlineData("protected")]
    public void Unrelated_old_or_unconfirmed_receipts_do_not_open_a_comparison(string mode)
    {
        using var sample = new ChatStoryExportSelectionTests();
        var (owner, saved, _, request) = Prepare(sample);
        switch (mode)
        {
            case "old-revision": saved = saved with { PreviousEdit = StoryMissingCopyTests.Id() }; break;
            case "private": owner.IsIncognito = true; break;
            case "fork": owner.ParentMessageId = StoryMissingCopyTests.Id(); break;
            case "ambiguous": owner.Messages.Add(new ChatMessage { MessageId = request.MessageId!.ToUpperInvariant() }); break;
            case "later": owner.Messages.Add(new ChatMessage
            {
                MessageId = StoryMissingCopyTests.Id(), CharacterReferenceOwnerId = owner.Id,
                CharacterReferenceAction = Video, CharacterStorySceneId = saved.Receipt.RevisionId,
                CharacterStoryScopeId = saved.Scope, Role = "user", Content = "Later attempt"
            }); break;
            case "substitute-pin": request.Attachments = owner.Messages.First(row => row.CharacterReferenceAction == Pin).Attachments.ToList(); break;
            case "different-source-digest": request.CharacterReferenceDigest = new string('C', 64); break;
            case "different-start-receipt": saved = saved with { Receipt = saved.Receipt with { StartImageSha256 = new string('E', 64) } }; break;
            case "protected": request.SwitchedToUncensored = true; break;
        }
        Assert.Null(StoryClipStartComparison.Capture(owner, saved, StoryMissingCopyTests.Limit));
    }

    [Fact]
    public async Task Missing_changed_corrupt_and_retired_inputs_refuse_non_substituting_byte_reads()
    {
        using var sample = new ChatStoryExportSelectionTests();
        var (owner, preview, source, request) = Prepare(sample);
        var choice = StoryClipStartComparison.Capture(owner, preview, StoryMissingCopyTests.Limit)!;
        byte[] changed = Png.ToArray();
        changed[changed.Length / 2] ^= 1;
        await File.WriteAllBytesAsync(source.LocalPath, changed);
        Assert.Null(await StoryClipStartComparison.ReadAsync(choice, sample.Root, () => true, default, File.OpenRead));
        request.CharacterReferenceDigest = Convert.ToHexString(SHA256.HashData(changed));
        owner.Messages[owner.Messages.IndexOf(request) - 1].CharacterReferenceDigest = request.CharacterReferenceDigest;
        var corruptPreview = CaptureStoryClipPreview(owner, 4, StoryMissingCopyTests.Limit)!;
        var corrupt = StoryClipStartComparison.Capture(owner, corruptPreview, StoryMissingCopyTests.Limit)!;
        Assert.NotNull(corrupt);
        Assert.Null(await StoryClipStartComparison.ReadAsync(corrupt, sample.Root, () => true, default, File.OpenRead));
        await File.WriteAllBytesAsync(source.LocalPath, Png);
        bool owns = true;
        Assert.Null(await StoryClipStartComparison.ReadAsync(choice, sample.Root, () => owns, default, path =>
        {
            owns = false;
            return File.OpenRead(path);
        }));
        File.Delete(source.LocalPath);
        int reads = 0;
        try
        {
            Assert.Null(await StoryClipStartComparison.ReadAsync(choice, sample.Root, () => true, default, path =>
            {
                reads++;
                return File.OpenRead(path);
            }));
        }
        catch (FileNotFoundException) { } // The real local UI catches this; no fallback is possible.
        Assert.Equal(0, reads);
    }

    internal static (Conversation Chat, StoryClipPreview Clip, ChatAttachment Still, ChatMessage Request) Prepare(ChatStoryExportSelectionTests sample)
    {
        var (owner, _, clip) = StoryMissingCopyTests.Fixture(sample);
        var reply = owner.Messages.Single(row => row.MediaJobId == clip.MediaJobId);
        int output = owner.Messages.IndexOf(reply);
        var request = owner.Messages[output - 1]; var source = request.Attachments.Single();
        byte[] clipBytes = Convert.FromHexString("00000018667479706D703432000000006D70343269736F6D");
        File.WriteAllBytes(clip.LocalPath, clipBytes);
        clip.SizeBytes = clipBytes.LongLength;
        reply.CharacterReferenceDigest = Convert.ToHexString(SHA256.HashData(clipBytes));
        File.WriteAllBytes(source.LocalPath, Png);
        source.SizeBytes = Png.LongLength;
        var stillReply = owner.Messages[output - 2];
        stillReply.Attachments.Single().SizeBytes = Png.LongLength;
        request.CharacterReferenceDigest = stillReply.CharacterReferenceDigest = Convert.ToHexString(SHA256.HashData(Png));
        return (owner, CaptureStoryClipPreview(owner, 4, StoryMissingCopyTests.Limit)!, source, request);
    }
}
