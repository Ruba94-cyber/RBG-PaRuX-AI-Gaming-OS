using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDownloadResponseFramingTests
{
    [Theory]
    [InlineData(true, "bytes 4-9/10", null, "\"saved\"", null, true)]
    [InlineData(true, "ByTeS 4-9/10", null, null, null, true)]
    [InlineData(true, "bytes 4-9/10", "bytes 5-9/10", null, null, false)]
    [InlineData(true, "bytes 4-9/10", "bytes 4-9/10", null, null, false)]
    [InlineData(true, "bytes 4-9/10", "malformed", null, null, false)]
    [InlineData(true, "bytes 4-9/10, bytes 4-9/10", null, null, null, false)]
    [InlineData(true, "bytes 4-9/10", null, "\"saved\"", "\"changed\"", false)]
    [InlineData(true, "bytes 4-9/10", null, "\"saved\"", "malformed", false)]
    [InlineData(true, "bytes 4-9/10", null, "malformed", null, false)]
    [InlineData(true, "bytes 4-9/10", null, "\"changed\"", null, false)]
    [InlineData(true, "bytes 4-8/10", null, null, null, false)]
    [InlineData(true, "bytes 3-9/10", null, null, null, false)]
    [InlineData(true, "bytes 4-9/*", null, null, null, false)]
    [InlineData(false, "bytes 4-9/10", null, null, null, false)]
    public void Complete_tail_requires_one_range_and_an_unambiguous_present_saved_validator(
        bool correctLength, string range, string? otherRange, string? tag, string? otherTag, bool expected)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        { Content = new ByteArrayContent(new byte[correctLength ? 6 : 5]) };
        Assert.True(response.Content.Headers.TryAddWithoutValidation("Content-Range", range));
        if (otherRange is not null)
            Assert.True(response.Content.Headers.TryAddWithoutValidation("Content-Range", otherRange));
        if (tag is not null)
            Assert.True(response.Headers.TryAddWithoutValidation("ETag", tag));
        if (otherTag is not null)
            Assert.True(response.Headers.TryAddWithoutValidation("ETag", otherTag));

        Assert.Equal(expected, ModelDownloadService.TryReadCompleteModelTail(
            response, 4, new EntityTagHeaderValue("\"saved\""), out long total));
        Assert.Equal(expected ? 10L : 0L, total);
    }

    [Fact]
    public void Whole_status_with_an_exact_tail_header_cannot_be_accepted_as_partial()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new ByteArrayContent(new byte[6]) };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(4, 9, 10);
        Assert.False(ModelDownloadService.TryReadCompleteModelTail(response, 4, null, out long total));
        Assert.Equal(0L, total);
    }

    [Theory]
    [InlineData(200, null, true)]
    [InlineData(200, "malformed", false)]
    [InlineData(200, "bytes 0-5/6", false)]
    [InlineData(206, null, false)]
    public void Fresh_whole_response_admits_only_200_without_any_range_field(
        int status, string? range, bool expected)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)status)
        { Content = new ByteArrayContent(new byte[6]) };
        if (range is not null)
            Assert.True(response.Content.Headers.TryAddWithoutValidation("Content-Range", range));
        Assert.Equal(expected, ModelDownloadService.IsWholeModelResponse(response));
    }
}
