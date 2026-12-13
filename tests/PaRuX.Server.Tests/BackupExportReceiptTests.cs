using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BackupExportReceiptTests
{
    [Theory]
    [InlineData("valid", true)]
    [InlineData("zip-comment", true)]
    [InlineData("stream-without-length", true)]
    [InlineData("case-compatible", true)]
    [InlineData("accepted", false)]
    [InlineData("no-content", false)]
    [InlineData("partial", false)]
    [InlineData("range-under-200", false)]
    [InlineData("json-under-200", false)]
    [InlineData("no-type", false)]
    [InlineData("wrong-type", false)]
    [InlineData("truncated", false)]
    [InlineData("truncated-with-matching-length", false)]
    [InlineData("short-declared", false)]
    [InlineData("long-declared", false)]
    [InlineData("extra-after-end", false)]
    [InlineData("over-budget", false)]
    public async Task OnlyACompleteBackupResponseReturnsBytes(string scenario, bool accepted)
    {
        byte[] zip = CreateZip(scenario == "zip-comment");
        var status = scenario switch
        {
            "accepted" => HttpStatusCode.Accepted,
            "no-content" => HttpStatusCode.NoContent,
            "partial" => HttpStatusCode.PartialContent,
            _ => HttpStatusCode.OK
        };
        byte[] data = scenario switch
        {
            "no-content" => [],
            "json-under-200" => "{\"error\":\"not a backup\"}"u8.ToArray(),
            "truncated" or "truncated-with-matching-length" => zip[..^1],
            "extra-after-end" => [.. zip, 1],
            _ => zip
        };
        using var content = new FixtureContent(data, scenario == "stream-without-length");
        if (scenario != "no-type")
            content.Headers.ContentType = new MediaTypeHeaderValue(scenario switch
            {
                "json-under-200" => "application/json",
                "wrong-type" => "application/octet-stream",
                "case-compatible" => "Application/ZIP",
                _ => "application/zip"
            });
        if (scenario == "range-under-200") content.Headers.ContentRange = new(0, data.Length - 1, data.Length * 2);
        if (scenario == "truncated") content.Headers.ContentLength = zip.Length;
        if (scenario == "short-declared") content.Headers.ContentLength = data.Length - 1;
        if (scenario == "long-declared") content.Headers.ContentLength = data.Length + 1;
        using var client = Client((_, _) => Task.FromResult(new HttpResponseMessage(status) { Content = content }));
        if (scenario == "over-budget") client.MaxResponseContentBufferSize = zip.Length - 1;
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1/api/v2/backup/export");
        if (accepted)
            Assert.Equal(zip, await BackupClient.SendExportForArchiveAsync(client, request, CancellationToken.None));
        else
            await Assert.ThrowsAsync<LocalAiException>(() => BackupClient.SendExportForArchiveAsync(client, request, CancellationToken.None));

        if (scenario is "accepted" or "no-content" or "partial" or "range-under-200" or
            "json-under-200" or "no-type" or "wrong-type" or "over-budget")
            Assert.Equal(0, content.Reads);
        Assert.True(content.Disposed);
    }

    [Fact]
    public async Task RejectionDoesNotReadOrEchoItsBody()
    {
        using var content = new FixtureContent("PRIVATE DETAIL"u8.ToArray());
        using var client = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = content }));
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1/api/v2/backup/export");
        var error = await Assert.ThrowsAsync<LocalAiException>(() => BackupClient.SendExportForArchiveAsync(client, request, CancellationToken.None));
        Assert.DoesNotContain("PRIVATE DETAIL", error.Message);
        Assert.Equal(0, content.Reads);
    }

    [Fact]
    public async Task CallerCancellationDuringBodyDoesNotReturnBytes()
    {
        using var cts = new CancellationTokenSource();
        using var content = new FixtureContent(CreateZip(false), onRead: cts.Cancel);
        content.Headers.ContentType = new("application/zip");
        using var client = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1/api/v2/backup/export");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BackupClient.SendExportForArchiveAsync(client, request, cts.Token));
        Assert.Equal(1, content.Reads);
    }

    [Fact]
    public async Task UndeclaredOversizeBodyCannotReturnBytes()
    {
        byte[] zip = CreateZip(false);
        using var content = new FixtureContent(zip, withoutLength: true);
        content.Headers.ContentType = new("application/zip");
        using var client = Client((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content }));
        client.MaxResponseContentBufferSize = zip.Length - 1;
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1/api/v2/backup/export");
        await Assert.ThrowsAsync<HttpRequestException>(() => BackupClient.SendExportForArchiveAsync(client, request, CancellationToken.None));
        Assert.Equal(1, content.Reads);
    }

    private static byte[] CreateZip(bool comment)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (comment) zip.Comment = "Synthetic ZIP comment";
            using var entry = zip.CreateEntry("manifest.json").Open();
            entry.Write("{}"u8);
        }
        return output.ToArray();
    }

    private static HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new InertHandler(send));

    private sealed class InertHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class FixtureContent(byte[] bytes, bool withoutLength = false, Action? onRead = null) : HttpContent
    {
        public int Reads { get; private set; }
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Disposed = true;
            base.Dispose(disposing);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return !withoutLength;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            Reads++;
            onRead?.Invoke();
            await stream.WriteAsync(bytes, cancellationToken);
        }
    }
}
