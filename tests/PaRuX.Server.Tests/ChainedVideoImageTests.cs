using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Models;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChainedVideoImageTests
{
    [Fact]
    public async Task Same_visit_reads_only_original_bytes_and_never_reopens_retry_authority()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".png");
        byte[] source = [11, 22, 33];
        try
        {
            await File.WriteAllBytesAsync(path, source);
            var (owner, reply, image) = CompletedImage(path, source.Length);
            reply.ChainedVideoImage = Assert.IsType<ChainedVideoImageReceipt>(
                ChainedVideoImage.Issue(owner, reply, image, image.MediaJobId!, 7, source));
            ChatMediaJobReconciler.BeginStep(reply, "video", true);
            ChatMediaJobReconciler.ApplyFailure(reply, "Synthetic renderer did not run");
            var reopened = JsonSerializer.Deserialize<Conversation>(JsonSerializer.Serialize(owner))!;
            Assert.Null(ChainedVideoImage.Capture(reopened, reopened.Messages[1], 7));
            Assert.Null(ChainedVideoImage.Capture(owner, reply, 8));
            var captured = Assert.IsType<ChainedVideoImage>(ChainedVideoImage.Capture(owner, reply, 7));
            int checks = 0;
            Assert.Equal(Convert.ToBase64String(source), await captured.ReadAsync(() => checks++, default, File.OpenRead));
            Assert.Equal(2, checks);

            await File.WriteAllBytesAsync(path, [11, 22, 34]);
            await Assert.ThrowsAsync<InvalidDataException>(() => captured.ReadAsync(() => { }, default, File.OpenRead));
            using (var oversized = File.OpenWrite(path))
                oversized.SetLength(ChatMediaRetryPlanner.MaximumRetainedVideoSourceBytes + 1L);
            await Assert.ThrowsAsync<InvalidDataException>(() => captured.ReadAsync(() => { }, default, File.OpenRead));
            File.Delete(path);
            await Assert.ThrowsAsync<FileNotFoundException>(() => captured.ReadAsync(() => { }, default, File.OpenRead));
            await File.WriteAllBytesAsync(path, source);
            using var cancel = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => captured.ReadAsync(() => { }, cancel.Token,
                value => { var handle = File.OpenRead(value); cancel.Cancel(); return handle; }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => captured.ReadAsync(() =>
            {
                if (++checks > 3) throw new InvalidOperationException();
            }, default, File.OpenRead));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("chat")]
    [InlineData("original-turn")]
    [InlineData("prompt")]
    [InlineData("reply")]
    [InlineData("job")]
    [InlineData("id")]
    [InlineData("path")]
    [InlineData("media-type")]
    [InlineData("duplicate")]
    public void No_unproved_or_rebound_source_is_admitted(string mutation)
    {
        var path = Path.Combine(Path.GetTempPath(), "fixture-generated.png");
        byte[] source = [11, 22, 33];
        var (owner, reply, image) = CompletedImage(path, source.Length);
        reply.ChainedVideoImage = Assert.IsType<ChainedVideoImageReceipt>(
            ChainedVideoImage.Issue(owner, reply, image, image.MediaJobId!, 7, source));
        ChatMediaJobReconciler.BeginStep(reply, "video", true);
        ChatMediaJobReconciler.ApplyFailure(reply, "Synthetic renderer did not run");
        switch (mutation)
        {
            case "legacy": reply.ChainedVideoImage = null; break;
            case "chat": owner.Id = "another-chat"; break;
            case "original-turn": owner.Messages[0].MessageId = "another-turn"; break;
            case "prompt": owner.Messages[0].Content = "another prompt"; break;
            case "reply": reply.MessageId = "another-reply"; break;
            case "job": image.MediaJobId = Guid.NewGuid().ToString("N"); break;
            case "id": image.Id = "different-image"; break;
            case "path": image.LocalPath += ".png"; break;
            case "media-type": image.MediaType = "image/jpeg"; break;
            case "duplicate": reply.Attachments.Add(new ChatAttachment()); break;
        }
        Assert.Null(ChainedVideoImage.Capture(owner, reply, 7));
    }

    [Theory]
    [InlineData("unsent")]
    [InlineData("confirmed")]
    [InlineData("legacy")]
    [InlineData("wrong-receipt")]
    [InlineData("changed-peer")]
    [InlineData("cancelled")]
    [InlineData("unconfirmed")]
    public void Only_known_unsent_or_current_exact_failed_video_can_retry(string scenario)
    {
        byte[] source = [11, 22, 33];
        var (owner, reply, image) = CompletedImage(Path.Combine(Path.GetTempPath(), "fixture-generated.png"), source.Length);
        reply.ChainedVideoImage = ChainedVideoImage.Issue(owner, reply, image, image.MediaJobId!, 7, source);
        var peer = new ChainedVideoPeerEvidence(1, 2, 3, "synthetic-endpoint", "synthetic-image", "synthetic-bootstrap");
        if (scenario == "unsent")
        {
            Assert.NotNull(ChainedVideoImage.CaptureRetry(owner, reply, 7, peer));
            return;
        }

        string videoJobId = Guid.NewGuid().ToString("N");
        ChatMediaJobReconciler.BeginStep(reply, "video", true);
        if (scenario != "unconfirmed") ChatMediaJobReconciler.SetJobId(reply, videoJobId);
        if (scenario == "legacy") reply.ChainedVideoImage = null;
        if (scenario is "confirmed" or "wrong-receipt" or "changed-peer" or "cancelled")
            ChainedVideoImage.RecordInitialNegative(owner, reply, 7, scenario == "wrong-receipt" ? image.MediaJobId! : videoJobId,
                scenario == "cancelled" ? "cancelled" : "failed", peer);
        ChatMediaJobReconciler.ApplyFailure(reply, "Synthetic video outcome");
        var retry = ChainedVideoImage.CaptureRetry(owner, reply, 7,
            scenario == "changed-peer" ? peer with { BootstrapUtcTicks = 99 } : peer);
        Assert.Equal(scenario == "confirmed", retry is not null);
    }

    [Fact]
    public void Undetermined_create_does_not_offer_or_plan_another_retry()
    {
        var path = Path.Combine(Path.GetTempPath(), "fixture-generated.png");
        byte[] source = [11, 22, 33];
        var (owner, reply, _) = CompletedImage(path, source.Length);
        ChatMediaJobReconciler.BeginStep(reply, "video", true);
        ChatMediaJobReconciler.ApplyFailure(reply, "Exact result unconfirmed");
        reply.MediaJobState = ChatMediaJobReconciler.RetainedImageVideoUnconfirmed;
        Assert.False(ChatMediaJobReconciler.Present(reply).ShowRetry);
        Assert.Equal("Exact result unconfirmed", ChatMediaJobReconciler.Present(reply).CancelledText);
        Assert.Null(ChatMediaRetryPlanner.Plan(owner.Messages, reply));
        Assert.Single(reply.Attachments);
    }

    private static (Conversation, ChatMessage, ChatAttachment) CompletedImage(string path, long length)
    {
        var request = new ChatMessage { MessageId = "request", Role = "user", Content = "Draw a lighthouse then animate it" };
        var reply = new ChatMessage { MessageId = "reply", Role = "assistant" };
        var owner = new Conversation();
        owner.Messages.Add(request);
        owner.Messages.Add(reply);
        var image = new ChatAttachment { LocalPath = path, SizeBytes = length, MediaType = "image/png" };
        string job = Guid.NewGuid().ToString("N");
        ChatMediaJobReconciler.BeginStep(reply, "image", true);
        ChatMediaJobReconciler.SetJobId(reply, job);
        ChatMediaJobReconciler.ApplyCompleted(reply, image, job, "Image ready");
        return (owner, reply, image);
    }
}
