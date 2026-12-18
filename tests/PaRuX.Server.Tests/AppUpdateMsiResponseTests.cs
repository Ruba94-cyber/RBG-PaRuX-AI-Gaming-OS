using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AppUpdateMsiResponseTests
{
    [Theory]
    [InlineData(200, 8, false, true)]
    [InlineData(200, null, false, true)]
    [InlineData(200, 7, false, false)]
    [InlineData(200, 8, true, false)]
    [InlineData(206, 8, true, false)]
    [InlineData(206, 8, false, false)]
    [InlineData(201, 8, false, false)]
    [InlineData(204, null, false, false)]
    [InlineData(404, 8, false, false)]
    public void Msi_transport_requires_a_whole_response_before_streaming(int status, int? length,
        bool hasRange, bool accepted)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StreamContent(Stream.Null)
        };
        response.Content.Headers.ContentLength = length;
        if (hasRange) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 7, 9);
        if (accepted)
            AppUpdateClient.RequireWholeMsiResponse(response, 8);
        else
            Assert.Throws<InvalidDataException>(() => AppUpdateClient.RequireWholeMsiResponse(response, 8));
    }
}
