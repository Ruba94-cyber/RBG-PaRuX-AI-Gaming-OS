using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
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
    public async Task Discovery_uses_the_attested_connection_and_does_not_follow_a_redirect()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        ExpectedPeerIdentity peer = SyntheticPeer();
        var ownership = new ExpectedBrowserOwner(peer, port);
        var attestation = new ConnectedPeerAttestation(ownership, ownership);

        using var handler = BrowserCdpLoopbackEndpoint.CreateControlHandler(port, peer, attestation);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.False(handler.UseCookies);
        Assert.Null(handler.Credentials);
        Assert.NotNull(handler.ConnectCallback);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var client = BrowserCdpLoopbackEndpoint.CreateDiscoveryClient(handler);
        var request = client.GetByteArrayAsync(BrowserCdpLoopbackEndpoint.ListUri(port), deadline.Token);

        using var sender = await listener.AcceptTcpClientAsync(deadline.Token);
        using NetworkStream stream = sender.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Assert.Equal("GET /json/list HTTP/1.1", await reader.ReadLineAsync(deadline.Token));
        Assert.Equal(2, ownership.Samples);
        for (int line = 0; line < 16; line++)
            if (string.IsNullOrEmpty(await reader.ReadLineAsync(deadline.Token))) break;
        await stream.WriteAsync(
            "HTTP/1.1 302 Found\r\nLocation: /not-the-admitted-path\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(),
            deadline.Token);
        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => request);
        Assert.Equal(HttpStatusCode.Found, refused.StatusCode);
    }

    [Fact]
    public async Task Websocket_upgrade_uses_an_independently_attested_control_connection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        ExpectedPeerIdentity peer = SyntheticPeer();
        var ownership = new ExpectedBrowserOwner(peer, port);
        using var transport = new HttpMessageInvoker(
            BrowserCdpLoopbackEndpoint.CreateControlHandler(port, peer, new(ownership, ownership)));
        using var socket = new ClientWebSocket();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        Task connect = socket.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/devtools/page/{Id}"), transport, deadline.Token);

        using var sender = await listener.AcceptTcpClientAsync(deadline.Token);
        using NetworkStream stream = sender.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Assert.Equal($"GET /devtools/page/{Id} HTTP/1.1", await reader.ReadLineAsync(deadline.Token));
        Assert.Equal(2, ownership.Samples);
        string? key = null;
        for (int line = 0; line < 20 && await reader.ReadLineAsync(deadline.Token) is { Length: > 0 } header; line++)
            if (header.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                key = header["Sec-WebSocket-Key:".Length..].Trim();
        Assert.False(string.IsNullOrEmpty(key));
        // RFC 6455 handshake formatting, not a security hash.
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        byte[] answer = Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\n"
            + "Connection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n");
        await stream.WriteAsync(answer, deadline.Token);
        await connect;
        Assert.Equal(WebSocketState.Open, socket.State);
        socket.Abort();
    }

    [Fact]
    public async Task Discovery_handler_rejects_a_request_not_using_the_literal_launch_endpoint()
    {
        ExpectedPeerIdentity peer = SyntheticPeer();
        var ownership = new ExpectedBrowserOwner(peer, Port);
        using var client = BrowserCdpLoopbackEndpoint.CreateDiscoveryClient(
            BrowserCdpLoopbackEndpoint.CreateControlHandler(Port, peer, new(ownership, ownership)));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));

        var refused = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetByteArrayAsync("http://localhost:9333/json/list", deadline.Token));

        Assert.Contains("exact IPv4 loopback endpoint", refused.GetBaseException().Message, StringComparison.Ordinal);
        Assert.Equal(0, ownership.Samples);
    }

    private static ExpectedPeerIdentity SyntheticPeer() =>
        new(12345, 987654, Path.GetFullPath(Path.Combine(Path.GetTempPath(), "synthetic-browser.exe")));

    private sealed class ExpectedBrowserOwner(ExpectedPeerIdentity identity, int port)
        : IPeerOwnershipSource, IPeerProcessInspector
    {
        private int _samples;
        internal int Samples => Volatile.Read(ref _samples);

        public bool TryReadEstablishedOwners(IPEndPoint serverSide, IPEndPoint clientSide, out IReadOnlyList<int> owners)
        {
            bool expected = serverSide.Address.Equals(IPAddress.Loopback) && serverSide.Port == port
                && clientSide.Address.Equals(IPAddress.Loopback) && clientSide.Port > 0;
            if (expected) Interlocked.Increment(ref _samples);
            owners = expected ? [identity.ProcessId] : [];
            return expected;
        }

        public bool TryOpen(int processId, out IPeerProcessLease lease)
        {
            lease = new SyntheticLease(identity);
            return processId == identity.ProcessId;
        }

        private sealed class SyntheticLease(ExpectedPeerIdentity peer) : IPeerProcessLease
        {
            public long StartTimeUtcTicks => peer.StartTimeUtcTicks;
            public string ImagePath => peer.ImagePath;
            public bool HasExited => false;
            public void Dispose() { }
        }
    }

    private static object Page(string websocket, string url = "about:blank")
        => new { type = "page", id = Id, url, webSocketDebuggerUrl = websocket };
}
