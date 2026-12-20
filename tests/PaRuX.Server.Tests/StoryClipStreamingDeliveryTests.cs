using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryClipStreamingDeliveryTests
{
    [Theory]
    [InlineData(true, "desktop", "video", true)]
    [InlineData(false, "desktop", "video", false)]
    [InlineData(true, "device:test", "video", false)]
    [InlineData(true, "desktop", "image", false)]
    public void Streamed_delivery_requires_the_existing_exact_desktop_story_admission(
        bool bound, string owner, string type, bool shouldAdmit)
    {
        StoryClipBinding? binding = bound ? new(Id(), Id()) : null;
        var request = new MediaJobRequest
        {
            Type = type, StoryClip = binding, StoryClipPreferStreaming = true, SourceImageBase64 = "synthetic"
        };
        if (shouldAdmit) Assert.Equal(binding, StoryClipProvenance.Admit(request, owner, type));
        else Assert.Throws<InvalidDataException>(() => StoryClipProvenance.Admit(request, owner, type));
    }

    [Fact]
    public async Task Existing_exact_transfer_reads_the_same_completed_streaming_receipt_after_journal_reopen()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-stream-story-");
        try
        {
            string folder = temp.CreateSubdirectory("owned").FullName, journal = temp.CreateSubdirectory("journal").FullName;
            string path = Path.Combine(folder, "synthetic.mp4");
            byte[] frame = SyntheticMp4(512 * 1024);
            await File.WriteAllBytesAsync(path, frame);
            var witness = Assert.IsType<StoryCoreOutput>(await StoryClipProvenance.CaptureForStreamingAsync(path, folder, frame.Length, default));
            Assert.Equal(Convert.ToHexString(SHA256.HashData(frame)), witness.Sha256);
            var completed = new MediaAsset { FileName = "synthetic.mp4", MediaType = "video/mp4" };
            StoryClipProvenance.RecordStreamedOutput(completed, witness);
            Assert.Empty(completed.Base64Data);
            Assert.Null(completed.FilePath);
            Assert.Equal(witness, StoryClipProvenance.TakeOutput(completed));
            Assert.DoesNotContain(path, JsonSerializer.Serialize(completed));

            var binding = new StoryClipBinding(Id(), Id());
            string start = new('A', 64), jobId = Id();
            new MediaJobStore(journal).Save(() => [new MediaJobRecord
            {
                Id = jobId, Owner = "desktop", Type = "video", Status = "completed",
                StoryClip = new(binding, start, witness, PreferStreaming: true)
            }]);
            var reopened = new MediaJobStore(journal);
            var persisted = Assert.IsType<StoryCoreClip>(Assert.Single(reopened.Load()).StoryClip);
            Assert.True(persisted.PreferStreaming);
            Assert.Equal(Convert.ToBase64String(frame).Length, StoryClipProvenance.LegacyTerminalCharge(completed, persisted));
            Assert.Equal(0, StoryClipProvenance.LegacyTerminalCharge(completed, persisted with { PreferStreaming = false }));
            var request = new StoryClipRecoveryRequest(binding.ScopeId, jobId, binding.RevisionId, start);
            var exact = (await StoryClipProvenance.RecoverCurrentAsync(reopened.Load, request, folder, default))!.Value;
            await using (var stream = exact.Stream)
            using (var bytes = new MemoryStream())
            {
                await stream.CopyToAsync(bytes);
                Assert.Equal(frame, bytes.ToArray());
            }
            Assert.Null(await StoryClipProvenance.RecoverCurrentAsync(reopened.Load,
                request with { RevisionId = Id() }, folder, default));
            frame[^1] ^= 0x7f;
            await File.WriteAllBytesAsync(path, frame);
            Assert.Null(await StoryClipProvenance.RecoverCurrentAsync(reopened.Load, request, folder, default));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public async Task Streaming_witness_refuses_incomplete_changed_outside_budget_and_cancelled_outputs()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-stream-story-invalid-");
        try
        {
            string root = temp.CreateSubdirectory("owned").FullName;
            string path = Path.Combine(root, "synthetic.mp4");
            byte[] bytes = SyntheticMp4(512);
            await File.WriteAllBytesAsync(path, bytes);
            await Assert.ThrowsAsync<InvalidDataException>(() => StoryClipProvenance.CaptureForStreamingAsync(path, root, bytes.Length - 1, default));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => StoryClipProvenance.CaptureForStreamingAsync(
                path, root, bytes.Length, new CancellationToken(canceled: true)));
            string outside = Path.Combine(temp.FullName, "outside.mp4");
            await File.WriteAllBytesAsync(outside, bytes);
            await Assert.ThrowsAsync<InvalidDataException>(() => StoryClipProvenance.CaptureForStreamingAsync(outside, root, bytes.Length, default));
            await File.WriteAllBytesAsync(path, bytes[..^1]);
            await Assert.ThrowsAsync<InvalidDataException>(() => StoryClipProvenance.CaptureForStreamingAsync(path, root, bytes.Length, default));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void Normal_story_tail_reuses_exact_transfer_and_does_not_requeue_or_accept_a_path()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string session = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Services", "ChatSession.cs"));
        int tail = session.IndexOf("scopedStoryboardTailHandled = true", StringComparison.Ordinal);
        int visible = session.IndexOf("ChatMediaJobReconciler.ApplyCompleted(reply, committed.Reply.Attachments.Single()", tail, StringComparison.Ordinal);
        string handoff = session[tail..visible];
        Assert.Contains("string.IsNullOrEmpty(video.FilePath)", handoff, StringComparison.Ordinal);
        Assert.Contains("StoryNarrationWav.OpenOrdinaryWindowsStageRead(still.LocalPath)", handoff, StringComparison.Ordinal);
        Assert.Contains("StoryMediaClient.RecoverClipAsync(storyDeliveryCore,", handoff, StringComparison.Ordinal);
        Assert.Contains("StoryClipRecoveryRequest(exact.Binding.ScopeId, jobId, exact.Binding.RevisionId, digest)", handoff, StringComparison.Ordinal);
        Assert.Contains("HistoryStore.SaveTrackedStoryboardClip(", handoff, StringComparison.Ordinal);
        Assert.Contains("TryMarkUnconfirmedStoryboardVideo", handoff, StringComparison.Ordinal);
        Assert.DoesNotContain("RunTrackedMediaJobAsync(", handoff, StringComparison.Ordinal);
    }

    private static byte[] SyntheticMp4(int payload)
    {
        byte[] bytes = new byte[48 + payload];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, 24);
        "ftyp"u8.CopyTo(bytes.AsSpan(4));
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(24), 16);
        "moov"u8.CopyTo(bytes.AsSpan(28));
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(40), (uint)(8 + payload));
        "mdat"u8.CopyTo(bytes.AsSpan(44));
        return bytes;
    }

    private static string Id() => Guid.NewGuid().ToString("N");
}
