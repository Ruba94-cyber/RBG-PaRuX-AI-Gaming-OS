using System.Net;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Scope for the existing static catalog checks, not authority to start a runtime or submit a prompt.</summary>
internal sealed record StandardVideoPreflightLease(MediaExecutionCoordinator Coordinator, MediaExecutionCoordinator.Lease Writer)
{
    internal static bool Eligible(bool exactDesktopJob, string owner, string type, string lane,
        bool hasSourceImage, bool storyboard, int clips) =>
        exactDesktopJob && owner == "desktop" && type == "video" && lane == MediaContentLanes.Standard
        && !hasSourceImage && !storyboard && clips == 1;

    internal bool IsCurrent() => Writer.Name == "media:video"
        && Coordinator.IsCurrentMediaWriter(Writer, "media:video");
}

internal sealed record OwnedComfyVideoLaunch(ExpectedPeerIdentity Peer,
    ComfyRuntimeStore.ActiveMediaOfferPackage Package, Uri Endpoint);

/// <summary>Read-only preflight against one positively recorded exact launch. No prompt, output, or loaded-model attestation.</summary>
internal sealed record OwnedComfyVideoPreflight(OwnedComfyVideoLaunch Launch, Func<bool> IsCurrent)
{
    internal static OwnedComfyVideoPreflight? TrySelect(Uri reviewedEndpoint, Func<Uri> currentEndpoint,
        Func<OwnedComfyVideoLaunch?> currentLaunch, Func<bool> ownsStandardWriter, Func<OwnedComfyVideoLaunch, bool> matchesLaunch)
    {
        if (currentLaunch() is not { } exact || reviewedEndpoint != exact.Endpoint) return null;
        bool IsExact() => ownsStandardWriter() && currentEndpoint() == exact.Endpoint
            && ReferenceEquals(currentLaunch(), exact) && matchesLaunch(exact)
            && ReferenceEquals(currentLaunch(), exact) && currentEndpoint() == exact.Endpoint && ownsStandardWriter();
        return IsExact() ? new(exact, IsExact) : null;
    }

    internal static bool MatchesBoundedLaunchFiles(Stream identityStream, Stream pidStream, ExpectedPeerIdentity peer)
    {
        // Keep the existing identity/PID parsers, but do not use the unbounded
        // legacy readers for repeated observations on the socket request path.
        string? identity = ReadSmallText(identityStream, 16 * 1024);
        string? pidText = ReadSmallText(pidStream, 64);
        return identity is not null && pidText is not null
            && JsonSerializer.Deserialize<LocalAiProcessManager.ManagedProcessRecord>(identity) is { } record
            && record.ProcessId == peer.ProcessId && record.StartTimeUtcTicks == peer.StartTimeUtcTicks
            && string.Equals(record.ImagePath, peer.ImagePath, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(pidText.Trim(), out int pid) && pid == record.ProcessId;
    }

    private static string? ReadSmallText(Stream source, int maxBytes)
    {
        byte[] bytes = new byte[maxBytes + 1];
        int count = source.ReadAtLeast(bytes, bytes.Length, false);
        if (count is 0 || count > maxBytes) return null;
        using var buffer = new MemoryStream(bytes, 0, count, writable: false);
        using var reader = new StreamReader(buffer);
        return reader.ReadToEnd();
    }

    internal HttpClient CreateCatalogClient()
    {
        var inner = AttestedLoopbackHttp.CreateHandler(
            target => target.Address.Equals(IPAddress.Loopback) && target.Port == Launch.Endpoint.Port && IsCurrent()
                ? new[] { Launch.Peer } : Array.Empty<ExpectedPeerIdentity>(),
            allowUnattestedWhenPlatformUnsupported: false,
            connectedPeerCheck: ManagedListenerOwnership.IsConnectedPeerStrictlyOwnedBy);
        return new HttpClient(new CatalogHandler(Launch.Endpoint, IsCurrent, inner))
        { Timeout = Timeout.InfiniteTimeSpan };
    }

    // Only the two GETs already issued by ComfyLivePreflight can traverse this
    // transport. In particular it cannot submit or send cancellation.
    internal sealed class CatalogHandler(Uri endpoint, Func<bool> isCurrent, HttpMessageHandler inner)
        : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!isCurrent() || request.Method != HttpMethod.Get || request.Content != null
                || request.RequestUri is not { IsAbsoluteUri: true } uri
                || (uri != new Uri(endpoint, "object_info") && uri != new Uri(endpoint, "system_stats")))
                throw new HttpRequestException("The selected managed media catalogue is no longer available.");
            HttpResponseMessage response = await base.SendAsync(request, ct).ConfigureAwait(false);
            if (isCurrent()) return response;
            response.Dispose();
            throw new HttpRequestException("The selected managed media catalogue is no longer available.");
        }
    }
}
