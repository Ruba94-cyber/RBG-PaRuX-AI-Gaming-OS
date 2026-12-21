using System.Buffers.Binary;
using System.Security.Cryptography;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;
using static PaRuX.Services.ChatCharacterReferencePolicy;

namespace PaRuX.Server.Tests;

public sealed class ChatFullStoryNarrationCopyTests
{
    [Theory]
    [InlineData(44_100, 2)]
    [InlineData(24_000, 1)]
    [InlineData(48_000, 2)]
    public async Task Entire_canonical_wave_is_retained_byte_for_byte_at_its_original_rate_and_channels(int rate, int channels)
    {
        byte[] source = Wave(rate, channels, rate * 2 + 17);
        var witness = StoryNarrationWav.Parse(source).Receipt(Id());
        Assert.Equal(rate, witness.SampleRate);
        Assert.Equal(channels, witness.Channels);
        Assert.Equal(rate * 2 + 17, witness.Frames);
        using var held = new MemoryStream(source, writable: false);
        var copy = await ChatFullStoryNarrationCopy.ReadHeldAsync(held, witness, () => true, default);
        Assert.Equal(source, copy);
        Assert.NotSame(source, copy);
        Assert.True(ChatFullStoryNarrationCopy.MatchesBytes(copy!, witness));
    }

    [Theory]
    [InlineData("changed-sample")]
    [InlineData("extra-byte")]
    [InlineData("truncated")]
    [InlineData("wrong-digest")]
    [InlineData("same-size-wrong-frames-and-channels")]
    [InlineData("noncanonical-header-even-with-matching-digest")]
    [InlineData("retired")]
    [InlineData("retired-mid-read")]
    public async Task Unconfirmed_bytes_or_retired_review_cannot_produce_a_copy(string mode)
    {
        byte[] source = Wave(44_100, 2, 1000);
        var witness = StoryNarrationWav.Parse(source).Receipt(Id());
        byte[] read = mode switch
        {
            "extra-byte" => [.. source, 0],
            "truncated" => source[..^1],
            _ => source.ToArray()
        };
        if (mode == "changed-sample") read[55] ^= 0x7f;
        if (mode == "wrong-digest") witness = witness with { Sha256 = new('0', 64) };
        if (mode == "same-size-wrong-frames-and-channels") witness = witness with { Frames = 2000, Channels = 1 };
        if (mode == "noncanonical-header-even-with-matching-digest")
        {
            "JUNK"u8.CopyTo(read.AsSpan(36));
            witness = witness with { Sha256 = Convert.ToHexString(SHA256.HashData(read)) };
        }

        int checks = 0;
        using var held = new MemoryStream(read, writable: false);
        Assert.Null(await ChatFullStoryNarrationCopy.ReadHeldAsync(held, witness,
            () => mode != "retired" && (++checks == 1 || mode != "retired-mid-read"), default));
    }

    [Fact]
    public async Task Canceled_review_never_delivers_bytes()
    {
        byte[] input = Wave(24_000, 1, 23);
        var witness = StoryNarrationWav.Parse(input).Receipt(Id());
        using var held = new MemoryStream(input, writable: false);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ChatFullStoryNarrationCopy.ReadHeldAsync(held, witness, () => true, canceled.Token));
        Assert.Equal(0, held.Position);
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("incognito")]
    [InlineData("fork")]
    [InlineData("stale-scene")]
    [InlineData("other-scope")]
    [InlineData("duplicate-id")]
    [InlineData("wrong-owner")]
    [InlineData("cleared")]
    [InlineData("streaming")]
    [InlineData("pending-render")]
    public void Strict_copy_identity_distinguishes_the_current_scene_and_ordinary_custody(string mode)
    {
        var (owner, marker, bytes) = Fixture();
        var original = Assert.IsType<ChatFullStoryNarrationCopy.Exact>(ChatFullStoryNarrationCopy.Capture(owner, 1));
        Assert.Equal(marker.MessageId, original.MarkerId);
        Assert.True(ChatFullStoryNarrationCopy.MatchesBytes(bytes, original.Receipt));
        switch (mode)
        {
            case "incognito": owner.IsIncognito = true; break;
            case "fork": owner.ParentMessageId = Id(); break;
            case "stale-scene":
                Row(owner, StoryEdit, "Second | Dawn | Walk", original.Target.ScopeId, original.Target.SceneId);
                break;
            case "other-scope": Row(owner, StoryNarration, "Foreign", Id(), original.Target.RevisionId,
                original.Receipt).Role = "assistant"; break;
            case "duplicate-id": owner.Messages.Add(new ChatMessage { MessageId = marker.MessageId }); break;
            case "wrong-owner": marker.CharacterReferenceOwnerId = Id(); break;
            case "cleared": Row(owner, StoryNarrationClear, "Detached", original.Target.ScopeId, original.Target.RevisionId)
                    .Role = "assistant"; break;
            case "streaming": marker.IsStreaming = true; break;
            case "pending-render":
                var render = Row(owner, VideoRender, "Pending", original.Target.ScopeId, original.Target.RevisionId);
                render.Role = "assistant";
                render.MediaJobState = ChatMediaJobReconciler.Running;
                break;
        }
        Assert.Equal(mode == "exact" ? original : null, ChatFullStoryNarrationCopy.Capture(owner, 1));
    }

    internal static (Conversation Owner, ChatMessage Marker, byte[] Bytes) Fixture()
    {
        var owner = new Conversation();
        var pin = Row(owner, Pin, "Reference");
        pin.CharacterReferenceDigest = new('A', 64);
        pin.Attachments = [new ChatAttachment { LocalPath = "fixture.png", FileName = "fixture.png", MediaType = "image/png", SizeBytes = 8 }];
        var start = Row(owner, StoryStart, "Local fixture");
        Row(owner, StoryScene, "First | Still | Motion", start.MessageId);
        var board = Assert.IsType<Storyboard>(ReadStoryboard(owner));
        var scene = Assert.Single(board.Scenes);
        byte[] source = Wave(44_100, 2, 47);
        var marker = Row(owner, StoryNarration, "Synthetic narration", board.ScopeId, scene.RevisionId,
            StoryNarrationWav.Parse(source).Receipt(Id()));
        marker.Role = "assistant";
        return (owner, marker, source);
    }

    private static ChatMessage Row(Conversation owner, string action, string content, string? scope = null,
        string? revision = null, StoryNarrationReceipt? receipt = null)
    {
        var entry = new ChatMessage
        {
            MessageId = Id(), Role = "user", Content = content, CharacterReferenceAction = action,
            CharacterReferenceOwnerId = owner.Id, CharacterStoryScopeId = scope,
            CharacterStorySceneId = revision, CharacterStoryNarration = receipt
        };
        owner.Messages.Add(entry);
        return entry;
    }

    private static string Id() => Guid.NewGuid().ToString("N");

    internal static byte[] Wave(int rate, int channels, int frames)
    {
        var wav = new byte[44 + channels * frames * 2];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(4), (uint)wav.Length - 8);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(22), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(24), (uint)rate);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(28), (uint)(rate * channels * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(32), (ushort)(channels * 2));
        BinaryPrimitives.WriteUInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40), (uint)wav.Length - 44);
        for (int i = 44; i < wav.Length; i += 2)
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(i), (short)(i * 13 + 19));
        return wav;
    }
}
