using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ReviewedCutoutTransportTests
{
    private static readonly WorkflowQueueIdentity Core = new(new("http://127.0.0.1:12345/"),
        "fixture-only", 11, 12, 13, "fixture", "fixture");

    [Theory]
    [InlineData("ordinary", 1, 1, true)]
    [InlineData("chunked", 1, 1, true)]
    [InlineData("stale-core", 0, 0, false)]
    [InlineData("stale-visit", 0, 0, false)]
    [InlineData("stale-core-after-read", 1, 0, false)]
    [InlineData("aba-after-read", 1, 0, false)]
    [InlineData("same-size-replacement", 1, 0, false)]
    [InlineData("retired-at-response", 1, 1, false)]
    [InlineData("replaced-core-at-response", 1, 1, false)]
    [InlineData("unknown-after-post", 1, 1, false)]
    [InlineData("partial", 1, 1, false)]
    [InlineData("ranged", 1, 1, false)]
    [InlineData("wrong-type", 1, 1, false)]
    [InlineData("wrong-body-type", 1, 1, false)]
    [InlineData("payload-path", 1, 1, false)]
    [InlineData("wrong-width", 1, 1, false)]
    [InlineData("wrong-png-size", 1, 1, false)]
    [InlineData("bad-crc", 1, 1, false)]
    [InlineData("short-declared-body", 1, 1, false)]
    [InlineData("extra-declared-body", 1, 1, false)]
    [InlineData("ambiguous-property", 1, 1, false)]
    public async Task Original_post_uses_only_exact_reviewed_input_and_current_Core_then_accepts_exact_PNG(
        string scenario, int expectedReads, int expectedPosts, bool accepted)
    {
        byte[] source = Png(2, 1);
        var snapshot = InpaintSourceSnapshot.Capture("reviewed.png", 9, source)!;
        long visit = scenario == "stale-visit" ? 11 : 10;
        WorkflowQueueIdentity current = scenario == "stale-core" ? Core with { ProcessStartUtcTicks = 99 } : Core;
        int reads = 0, posts = 0;
        using var http = new HttpClient(new Fake(async (request, ct) =>
        {
            posts++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/api/v1/cutout/remove", request.RequestUri!.AbsolutePath);
            CutoutRemoveRequest? sent = await request.Content!.ReadFromJsonAsync<CutoutRemoveRequest>(cancellationToken: ct);
            Assert.NotNull(sent);
            Assert.Equal(source, Convert.FromBase64String(sent.ImageBase64));
            Assert.Equal("reviewed-image", sent.FileName);
            if (scenario == "unknown-after-post") throw new HttpRequestException("Fixture lost an accepted reply.");
            if (scenario == "retired-at-response") visit += 2;
            if (scenario == "replaced-core-at-response") current = Core with { ProcessId = 99 };
            byte[] png = scenario == "wrong-png-size" ? Png(1, 2) : (byte[])source.Clone();
            if (scenario == "bad-crc") png[^1] ^= 1;
            var payload = new MediaAsset
            {
                Base64Data = Convert.ToBase64String(png),
                FilePath = scenario == "payload-path" ? "fixture.png" : null,
                Width = scenario == "wrong-width" ? 1 : 2, Height = 1,
                MediaType = scenario == "wrong-body-type" ? "image/jpeg" : "image/png"
            };
            string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (scenario == "ambiguous-property") json = json.Insert(1, "\"Width\":2,");
            byte[] body = Encoding.UTF8.GetBytes(json);
            var result = new HttpResponseMessage(scenario == "partial" ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body) { Headers = { ContentType = new(scenario == "wrong-type" ? "text/plain" : "application/json"),
                    ContentLength = body.Length + (scenario == "short-declared-body" ? 1 : scenario == "extra-declared-body" ? -1 : 0) } }
            };
            if (scenario == "ranged") result.Content.Headers.TryAddWithoutValidation("Content-Range", "bytes 0-23/40");
            if (scenario == "chunked")
            {
                result.Content = new StreamContent(new MemoryStream(body));
                result.Content.Headers.ContentType = new("application/json") { CharSet = "utf-8" };
                result.Headers.TransferEncodingChunked = true;
            }
            return result;
        }));
        Task<byte[]?> Run() => ReviewedCutoutTransport.SendAsync(snapshot, Core, () => current, () => visit == 10, _ =>
        {
            reads++;
            if (scenario == "stale-core-after-read") current = Core with { ProcessId = 99 };
            if (scenario == "aba-after-read") visit += 2;
            byte[] replacement = (byte[])source.Clone();
            if (scenario == "same-size-replacement") replacement[^1] ^= 1;
            return Task.FromResult(replacement);
        }, http, default);
        if (scenario == "unknown-after-post") await Assert.ThrowsAsync<HttpRequestException>(Run);
        else if (scenario == "ambiguous-property") await Assert.ThrowsAsync<JsonException>(Run);
        else if (scenario is "same-size-replacement" or "extra-declared-body")
            await Assert.ThrowsAsync<InvalidDataException>(Run);
        else
        {
            byte[]? result = await Run();
            Assert.Equal(accepted, result is not null);
            if (accepted) Assert.Equal(source, result);
        }
        Assert.Equal(expectedReads, reads);
        Assert.Equal(expectedPosts, posts);
    }

    internal static byte[] Png(int width, int height)
    {
        using var output = new MemoryStream();
        output.Write([0x89, 80, 78, 71, 13, 10, 26, 10]);
        byte[] header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; header[9] = 6;
        Chunk("IHDR"u8, header);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen:true))
            zlib.Write(new byte[(width * 4 + 1) * height]);
        Chunk("IDAT"u8, compressed.ToArray());
        Chunk("IEND"u8, []);
        return output.ToArray();

        void Chunk(ReadOnlySpan<byte> tag, ReadOnlySpan<byte> payload)
        {
            Span<byte> word = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(word, payload.Length);
            output.Write(word); output.Write(tag); output.Write(payload);
            uint crc = uint.MaxValue;
            foreach (byte value in tag.ToArray().Concat(payload.ToArray()))
            {
                crc ^= value;
                for (int bit=0; bit<8; bit++)
                    crc = (crc & 1) == 1 ? (crc >> 1) ^ 0xedb88320u : crc >> 1;
            }
            BinaryPrimitives.WriteUInt32BigEndian(word, ~crc);
            output.Write(word);
        }
    }

    private sealed class Fake(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
    }
}
