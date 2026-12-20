using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ReviewedImageVideoWireTests
{
    [Theory]
    [InlineData(",\"status\":\"failed\"")]
    [InlineData(",\"Status\":\"failed\"")]
    [InlineData(",\"\\u0073tatus\":\"failed\"")]
    [InlineData(",\"Id\":\"contradictory\"")]
    [InlineData(",\"TYPE\":\"image\"")]
    public async Task Canonical_status_never_accepts_a_duplicate_or_case_aliased_property(string conflicting)
    {
        using var response = Json("{\"id\":\"" + Guid.NewGuid().ToString("N") + "\",\"type\":\"video\",\"status\":\"running\"" + conflicting + "}");
        await Assert.ThrowsAsync<JsonException>(() => ReviewedImageVideoWire.ReadReceiptAsync(response, HttpStatusCode.OK, default));
    }

    [Fact]
    public async Task Receipt_cannot_supply_a_default_terminal_observation_or_buffer_unbounded_content()
    {
        string prefix = "{\"id\":\"" + Guid.NewGuid().ToString("N") + "\",\"type\":\"video\"";
        using var missing = Json(prefix + "}");
        using var full = Json(prefix + ",\"status\":\"running\"}");
        using var over = Json(new string(' ', ReviewedImageVideoWire.MaximumReceiptBytes + 1));
        using var mixed = Json(prefix + ",\"status\":\"running\"} {}");
        Assert.Equal("running", (await ReviewedImageVideoWire.ReadReceiptAsync(full, HttpStatusCode.OK, default)).Status);
        await Assert.ThrowsAsync<JsonException>(() => ReviewedImageVideoWire.ReadReceiptAsync(missing, HttpStatusCode.OK, default));
        await Assert.ThrowsAnyAsync<Exception>(() => ReviewedImageVideoWire.ReadReceiptAsync(over, HttpStatusCode.OK, default));
        await Assert.ThrowsAsync<JsonException>(() => ReviewedImageVideoWire.ReadReceiptAsync(mixed, HttpStatusCode.OK, default));
    }

    [Theory]
    [InlineData("video/mp4")]
    [InlineData("video/webm")]
    public async Task Exact_binary_retains_supported_types_and_rejects_transformed_or_incomplete_delivery(string mime)
    {
        byte[] source = [11, 22, 33];
        var metadata = new MediaJobStatus
        {
            Status = "completed", Type = "video", Id = Guid.NewGuid().ToString("N"),
            Asset = new MediaAsset { MediaType = mime },
            MobileContentAvailability = MobileContentAvailability.Inline
        };
        using var complete = Binary(source, mime, source.Length);
        using var missing = Binary(source, mime, source.Length + 1);
        using var extra = Binary(source, mime, source.Length - 1);
        using var partial = Binary(source, mime, source.Length);
        partial.StatusCode = HttpStatusCode.PartialContent;
        using var encoded = Binary(source, mime, source.Length);
        encoded.Content.Headers.ContentEncoding.Add("gzip");
        using var over = Binary(source, mime, ReviewedImageVideoWire.MaximumInlineBytes + 1);
        Assert.Equal(source, await ReviewedImageVideoWire.ReadBinaryAsync(complete, metadata, default));
        await Assert.ThrowsAnyAsync<EndOfStreamException>(() => ReviewedImageVideoWire.ReadBinaryAsync(missing, metadata, default));
        foreach (var refused in new[] { extra, partial, encoded, over })
            await Assert.ThrowsAsync<LocalAiException>(() => ReviewedImageVideoWire.ReadBinaryAsync(refused, metadata, default));

        metadata.MobileContentAvailability = MobileContentAvailability.DesktopOnly;
        await Assert.ThrowsAsync<LocalAiException>(() => ReviewedImageVideoWire.ReadBinaryAsync(complete, metadata, CancellationToken.None));
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Binary(byte[] data, string mediaType, long length)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        response.Content.Headers.ContentLength = length;
        return response;
    }
}
