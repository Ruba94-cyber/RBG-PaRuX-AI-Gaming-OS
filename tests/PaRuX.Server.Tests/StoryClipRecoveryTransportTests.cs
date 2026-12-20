using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryClipRecoveryTransportTests
{
    private static readonly string Job = Guid.NewGuid().ToString("N");

    [Theory]
    [InlineData("complete")]
    [InlineData("206")]
    [InlineData("201")]
    [InlineData("range")]
    [InlineData("encoding")]
    [InlineData("no-length")]
    [InlineData("duplicate-length")]
    [InlineData("combined-length")]
    [InlineData("oversized-length")]
    [InlineData("bad-length")]
    [InlineData("chunked")]
    [InlineData("changed-peer")]
    [InlineData("wrong-job")]
    [InlineData("duplicate-receipt")]
    public void Recovery_demands_an_exact_full_framed_response_from_the_reviewed_peer(string mode)
    {
        byte[] bytes = Envelope();
        using var message = Build(bytes, mode);
        var receipt = StoryClipRecoveryBody.ReadReceipt(message, Job, () => mode != "changed-peer");
        if (mode == "complete") Assert.Equal(bytes.Length, receipt?.Length);
        else Assert.Null(receipt);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("short")]
    [InlineData("retired-after-copy")]
    [InlineData("retired-before-copy")]
    public async Task Adoption_retains_the_exact_peer_across_the_streamed_copy(string mode)
    {
        byte[] bytes = Envelope();
        using var message = Build(bytes);
        var receipt = StoryClipRecoveryBody.ReadReceipt(message, Job, () => true)!;
        if (mode == "short")
        {
            message.Content.Dispose();
            message.Content = new ByteArrayContent(bytes[..^1]);
        }
        int observations = 0;
        bool Peer() => ++observations < (mode == "retired-after-copy" ? 3 : mode == "retired-before-copy" ? 1 : 50);
        using var staged = new MemoryStream();
        bool accepted = await StoryClipRecoveryBody.CopyAsync(message, staged, receipt, Peer, default);
        Assert.Equal(mode == "complete", accepted);
        if (mode is "complete" or "retired-after-copy") Assert.Equal(bytes, staged.ToArray());
        if (mode == "retired-before-copy") Assert.Empty(staged.ToArray());
    }

    private static HttpResponseMessage Build(byte[] bytes, string mode = "complete")
    {
        var message = new HttpResponseMessage(mode switch
        {
            "201" => HttpStatusCode.Created,
            "206" => HttpStatusCode.PartialContent,
            _ => HttpStatusCode.OK
        }) { Content = new ByteArrayContent(bytes) };
        message.Content.Headers.TryAddWithoutValidation("Content-Type", "video/mp4");
        if (mode != "no-length")
            message.Content.Headers.TryAddWithoutValidation("Content-Length", mode switch
            {
                "duplicate-length" => ["52", "52"],
                "combined-length" => ["52, 52"],
                "oversized-length" => ["134217729"],
                "bad-length" => ["+52"],
                _ => ["52"]
            });
        if (mode == "range") message.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-51/52");
        if (mode == "encoding") message.Content.Headers.TryAddWithoutValidation("Content-Encoding", "identity");
        if (mode == "chunked") message.Headers.TryAddWithoutValidation("Transfer-Encoding", "chunked");
        message.Headers.TryAddWithoutValidation("X-PaRuX-Story-Job", mode == "wrong-job" ? Guid.NewGuid().ToString("N") : Job);
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        message.Headers.TryAddWithoutValidation("X-PaRuX-Story-SHA256",
            mode == "duplicate-receipt" ? new[] { digest, digest } : new[] { digest });
        return message;
    }

    private static byte[] Envelope()
    {
        byte[] bytes = new byte[52];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, 24);
        "ftyp"u8.CopyTo(bytes.AsSpan(4));
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(24), 16);
        "moov"u8.CopyTo(bytes.AsSpan(28));
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(40), 12);
        "mdat"u8.CopyTo(bytes.AsSpan(44));
        return bytes;
    }
}
