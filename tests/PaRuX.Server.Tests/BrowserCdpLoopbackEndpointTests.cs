using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class BrowserCdpLoopbackEndpointTests
{
    private const int Port = 9333;
    private const string Id = "1234ABCDEF1234ABCDEF1234ABCDEF";
    private const string Expected = "ws://127.0.0.1:9333/devtools/page/" + Id;

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    public void TheOneBlankPageIsBoundToTheNumericLaunchPort(string host)
    {
        byte[] list = JsonSerializer.SerializeToUtf8Bytes(new object[]
        {
            new { type = "service_worker" },
            Page($"ws://{host}:9333/devtools/page/{Id}")
        });
        Assert.Equal(Expected, BrowserCdpLoopbackEndpoint.ReadSinglePage(list, Port)?.OriginalString);
        Assert.Equal("http://127.0.0.1:9333/json/list", BrowserCdpLoopbackEndpoint.ListUri(Port).OriginalString);
    }

    [Theory]
    [InlineData("ws://fixture.invalid:9333/devtools/page/" + Id)]
    [InlineData("ws://127.0.0.1:9334/devtools/page/" + Id)]
    [InlineData("wss://127.0.0.1:9333/devtools/page/" + Id)]
    [InlineData("ws://127.0.0.1:9333/devtools/browser/" + Id)]
    [InlineData("ws://127.0.0.1:9333/devtools/page/another-id")]
    [InlineData(Expected + "?fixture=extra")]
    [InlineData(Expected + "#extra")]
    public void MetadataCannotExpandLocalAuthority(string descriptor)
    {
        // These are inert descriptors, never sent through a network client.
        byte[] list = JsonSerializer.SerializeToUtf8Bytes(new[] { Page(descriptor) });
        Assert.Null(BrowserCdpLoopbackEndpoint.ReadSinglePage(list, Port));
    }

    [Fact]
    public void AmbiguousUnboundedOrNonBlankDiscoveryIsRefused()
    {
        Assert.Null(BrowserCdpLoopbackEndpoint.ReadSinglePage(
            JsonSerializer.SerializeToUtf8Bytes(new[] { Page(Expected), Page(Expected) }), Port));
        Assert.Null(BrowserCdpLoopbackEndpoint.ReadSinglePage(
            JsonSerializer.SerializeToUtf8Bytes(new[] { Page(Expected, "https://fixture.invalid/") }), Port));
        Assert.Null(BrowserCdpLoopbackEndpoint.ReadSinglePage(
            new byte[BrowserCdpLoopbackEndpoint.MaximumListBytes + 1], Port));
        Assert.Null(BrowserCdpLoopbackEndpoint.ReadSinglePage(
            """[{"type":"page","type":"worker"}]"""u8.ToArray(), Port));
    }

    [Fact]
    public async Task DiscoveryTransportDoesNotFollowEvenALoopbackRedirect()
    {
        using var conditions = BrowserCdpLoopbackEndpoint.CreateDirectHandler();
        Assert.False(conditions.AllowAutoRedirect);
        Assert.False(conditions.UseProxy);
        Assert.False(conditions.UseCookies);
        Assert.Null(conditions.Credentials);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var client = BrowserCdpLoopbackEndpoint.CreateDiscoveryClient();
        var request = client.GetByteArrayAsync(BrowserCdpLoopbackEndpoint.ListUri(port), deadline.Token);

        using var sender = await listener.AcceptTcpClientAsync(deadline.Token);
        using NetworkStream stream = sender.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Assert.Equal("GET /json/list HTTP/1.1", await reader.ReadLineAsync(deadline.Token));
        for (int line = 0; line < 16; line++)
            if (string.IsNullOrEmpty(await reader.ReadLineAsync(deadline.Token))) break;
        await stream.WriteAsync(
            "HTTP/1.1 302 Found\r\nLocation: /not-the-admitted-path\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(),
            deadline.Token);
        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => request);
        Assert.Equal(HttpStatusCode.Found, refused.StatusCode);
    }

    private static object Page(string websocket, string url = "about:blank")
        => new { type = "page", id = Id, url, webSocketDebuggerUrl = websocket };
}
