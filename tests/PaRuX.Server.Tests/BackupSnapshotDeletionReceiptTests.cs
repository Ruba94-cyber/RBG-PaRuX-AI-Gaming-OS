using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BackupSnapshotDeletionReceiptTests
{
    [Theory]
    [InlineData(200, "{\"removed\":0}", 0)]
    [InlineData(200, "{\"removed\":2,\"future\":true}", 2)]
    [InlineData(200, "{\"removed\":1,\"error\":null}", 1)]
    [InlineData(200, "{}", -1)]
    [InlineData(200, "{\"Removed\":0}", -1)]
    [InlineData(200, "{\"removed\":-1}", -1)]
    [InlineData(200, "{\"removed\":0,\"REMOVED\":1}", -1)]
    [InlineData(200, "{\"removed\":0,\"removed\":1}", -1)]
    [InlineData(200, "{\"removed\":3,\"error\":\"private reply\"}", -1)]
    [InlineData(200, "{\"removed\":2147483648}", -1)]
    [InlineData(200, "{\"removed\":\"3\"}", -1)]
    [InlineData(200, "{\"removed\":3,\"success\":false}", -1)]
    [InlineData(204, "", -1)]
    [InlineData(202, "{\"removed\":3}", -1)]
    [InlineData(206, "{\"removed\":3}", -1)]
    [InlineData(500, "private reply", -1)]
    [InlineData(200, "not json", -1)]
    public async Task OnlyExactReceiptConfirmsDeletion(int status, string body, int expected)
    {
        using var handler = new InertHandler(() => Reply(status, body));
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Delete, "http://localhost/unused");
        var task = BackupClient.SendSnapshotDeletionForReceiptAsync(client, request, CancellationToken.None);
        if (expected >= 0) Assert.Equal(expected, await task);
        else
        {
            var ex = await Assert.ThrowsAsync<BackupSnapshotDeletionUnconfirmedException>(() => task);
            Assert.DoesNotContain("private reply", ex.ToString(), StringComparison.Ordinal);
        }
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("media")]
    [InlineData("range")]
    [InlineData("oversized")]
    [InlineData("undeclared-oversized")]
    [InlineData("length")]
    [InlineData("transport")]
    public async Task InvalidOrUnavailableReceiptDoesNotReplay(string defect)
    {
        using var handler = new InertHandler(() =>
        {
            if (defect == "transport") throw new HttpRequestException("private reply");
            var response = Reply(200, "{\"removed\":2}");
            switch (defect)
            {
                case "media": response.Content.Headers.ContentType = new("text/plain"); break;
                case "range": response.Content.Headers.ContentRange = new(0, 7, 9); break;
                case "oversized": response.Content.Headers.ContentLength = 4097; break;
                case "undeclared-oversized":
                    response.Content.Dispose();
                    response.Content = new UndeclaredReceipt("{\"removed\":2}" + new string(' ', 4096));
                    response.Content.Headers.ContentType = new("application/json");
                    break;
                case "length": response.Content.Headers.ContentLength = 1; break;
            }
            return response;
        });
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Delete, "http://localhost/unused");
        var ex = await Assert.ThrowsAsync<BackupSnapshotDeletionUnconfirmedException>(() =>
            BackupClient.SendSnapshotDeletionForReceiptAsync(client, request, CancellationToken.None));
        Assert.DoesNotContain("private reply", ex.ToString(), StringComparison.Ordinal);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task PreCanceledRequestIsNotDispatched()
    {
        using var handler = new InertHandler(() => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Delete, "http://localhost/unused");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BackupClient.SendSnapshotDeletionForReceiptAsync(client, request, new CancellationToken(true)));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task CancellationAfterDispatchLeavesResultUnconfirmed()
    {
        using var cts = new CancellationTokenSource();
        using var handler = new InertHandler(() =>
        {
            cts.Cancel();
            return Reply(200, "{\"removed\":2}");
        });
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Delete, "http://localhost/unused");
        await Assert.ThrowsAsync<BackupSnapshotDeletionUnconfirmedException>(() =>
            BackupClient.SendSnapshotDeletionForReceiptAsync(client, request, cts.Token));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task KnownRefusalNeverReadsRawBody()
    {
        using var handler = new InertHandler(() => Reply(403, "private reply"));
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Delete, "http://localhost/unused");
        var ex = await Assert.ThrowsAsync<LocalAiException>(() =>
            BackupClient.SendSnapshotDeletionForReceiptAsync(client, request, CancellationToken.None));
        Assert.DoesNotContain("private reply", ex.ToString(), StringComparison.Ordinal);
    }

    private static HttpResponseMessage Reply(int status, string body) => new((HttpStatusCode)status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed class InertHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond());
        }
    }

    private sealed class UndeclaredReceipt(string body) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(Encoding.UTF8.GetBytes(body)).AsTask();

    }
}
