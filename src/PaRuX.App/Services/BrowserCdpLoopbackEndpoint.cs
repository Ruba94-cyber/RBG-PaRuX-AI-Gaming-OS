using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using PaRuX.Server;

namespace PaRuX.Services;

/// <summary>Local bootstrap and connected-peer proof for the dedicated developer browser.
/// This does not prove browser network isolation.</summary>
internal static class BrowserCdpLoopbackEndpoint
{
    internal const int MaximumListBytes = 256 * 1024;
    private const int MaximumTargets = 32;

    internal static SocketsHttpHandler CreateControlHandler(int port, ExpectedPeerIdentity peer,
        ConnectedPeerAttestation? attestation = null)
    {
        _ = CanonicalPort(port);
        if (peer.ProcessId <= 0 || peer.StartTimeUtcTicks <= 0 || string.IsNullOrWhiteSpace(peer.ImagePath))
            throw new ArgumentException("A captured browser process identity is required.", nameof(peer));
        ExpectedPeerIdentity[] expected = [peer];
        var handler = AttestedLoopbackHttp.CreateHandler(endpoint =>
            endpoint.Port == port && endpoint.Address.Equals(IPAddress.Loopback) ? expected : [],
            attestation, allowUnattestedWhenPlatformUnsupported: false);
        var connect = handler.ConnectCallback!;
        handler.ConnectCallback = (context, ct) =>
            context.DnsEndPoint.Port == port && context.DnsEndPoint.Host == "127.0.0.1"
                ? connect(context, ct)
                : ValueTask.FromException<Stream>(new HttpRequestException(
                    "Developer browser control requires its exact IPv4 loopback endpoint."));
        return Configure(handler);
    }

    private static SocketsHttpHandler Configure(SocketsHttpHandler handler)
    {
        // Loopback-only attestation already disables proxies and redirects.
        handler.AutomaticDecompression = DecompressionMethods.None;
        handler.UseCookies = false;
        handler.Credentials = null;
        handler.MaxResponseHeadersLength = 8;
        handler.ConnectTimeout = TimeSpan.FromSeconds(2);
        return handler;
    }

    internal static HttpClient CreateDiscoveryClient(HttpMessageHandler handler) => new(handler)
    {
        MaxResponseContentBufferSize = MaximumListBytes,
        Timeout = TimeSpan.FromSeconds(4)
    };

    internal static Uri ListUri(int port) =>
        new("http://127.0.0.1:" + CanonicalPort(port) + "/json/list");

    private static string CanonicalPort(int port) => port is >= 1 and <= 65535
        ? port.ToString(CultureInfo.InvariantCulture)
        : throw new ArgumentOutOfRangeException(nameof(port));

    internal static Uri? ReadSinglePage(ReadOnlyMemory<byte> utf8, int port)
    {
        if (utf8.Length is 0 or > MaximumListBytes) return null;
        string portText = CanonicalPort(port);
        try
        {
            using JsonDocument document = JsonDocument.Parse(utf8,
                new JsonDocumentOptions { MaxDepth = 12, AllowDuplicateProperties = false });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() > MaximumTargets) return null;
            Uri? selected = null;
            foreach (JsonElement descriptor in root.EnumerateArray())
            {
                if (descriptor.ValueKind != JsonValueKind.Object || !String(descriptor, "type", out var type))
                    return null;
                if (type != "page") continue;
                if (selected is not null || !String(descriptor, "id", out var id) || !IsTargetId(id)
                    || !String(descriptor, "url", out var url) || url != "about:blank"
                    || !String(descriptor, "webSocketDebuggerUrl", out var observed))
                    return null;

                string suffix = ":" + portText + "/devtools/page/" + id;
                string canonical = "ws://127.0.0.1" + suffix;
                // Some Chromium builds advertise localhost. Never resolve that
                // hostname: reconstruct the one numeric address opened at launch.
                if (observed != canonical && observed != "ws://localhost" + suffix) return null;
                selected = new Uri(canonical);
            }
            return selected;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private static bool String(JsonElement item, string field, out string value)
    {
        value = string.Empty;
        if (!item.TryGetProperty(field, out JsonElement property) || property.ValueKind != JsonValueKind.String
            || property.GetString() is not { } text) return false;
        value = text;
        return true;
    }

    private static bool IsTargetId(string id)
    {
        if (id.Length is < 1 or > 128) return false;
        foreach (char ch in id)
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_')) return false;
        return true;
    }
}
