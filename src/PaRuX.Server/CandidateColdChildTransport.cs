using System.ComponentModel;
using System.Diagnostics;
using System.Net;

namespace PaRuX.Server;

/// <summary>Cold diagnostics use the one exact owned child's HTTP lifetime, not an ambient loopback listener.
/// This binds the transport only; no claim is made about the GPU or model file used by that child.</summary>
internal static class CandidateColdChildTransport
{
    internal sealed class Refusal : InvalidOperationException
    {
        internal Refusal() : base("Could not verify the exact private cold diagnostic child.") { }
    }

    internal static HttpClient Create(Process owned, string plannedExecutable, int port)
    {
        int pid;
        long start;
        try
        {
            if (owned.HasExited) throw new Refusal();
            pid = owned.Id;
            start = owned.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            throw new Refusal();
        }
        if (port is <= 0 or > 65535 || !StillCurrent()
            || Pin(pid, start, plannedExecutable, ConnectedPeerAttestation.TryCaptureIdentity(pid)) is not { } expected
            || !StillCurrent())
            throw new Refusal();

        var sockets = AttestedLoopbackHttp.CreateHandler(endpoint => StillCurrent()
            ? SelectPeer(endpoint, port, expected) : Array.Empty<ExpectedPeerIdentity>(),
            allowUnattestedWhenPlatformUnsupported: false,
            connectedPeerCheck: ManagedListenerOwnership.IsConnectedPeerStrictlyOwnedBy);
        return new HttpClient(Guard(port, StillCurrent, sockets)) { Timeout = Timeout.InfiniteTimeSpan };

        bool StillCurrent()
        {
            try { return !owned.HasExited && owned.Id == pid && owned.StartTime.ToUniversalTime().Ticks == start; }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
            { return false; }
        }
    }

    internal static ExpectedPeerIdentity? Pin(int pid, long start, string expectedImage, ExpectedPeerIdentity? observation)
    {
        if (pid <= 0 || start <= 0 || observation is not { } actual
            || actual.ProcessId != pid || actual.StartTimeUtcTicks != start)
            return null;
        try
        {
            return Path.IsPathFullyQualified(expectedImage) && Path.IsPathFullyQualified(actual.ImagePath)
                && CandidateLaunchScope.SamePath(expectedImage, actual.ImagePath) ? actual : null;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    internal static IReadOnlyList<ExpectedPeerIdentity> SelectPeer(IPEndPoint endpoint, int port, ExpectedPeerIdentity expected) =>
        endpoint.Address.Equals(IPAddress.Loopback) && endpoint.Port == port ? [expected] : [];

    internal static HttpMessageHandler Guard(int port, Func<bool> current, HttpMessageHandler transport) =>
        new RequestGuard(port, current, transport);

    // This applies even when HttpClient can reuse a previously attested socket.
    // A new socket independently rechecks the current expected Windows owner, and
    // a pooled socket is never retargeted to a different process or listener.
    private sealed class RequestGuard(int port, Func<bool> current, HttpMessageHandler transport) : DelegatingHandler(transport)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.RequestUri is not { IsAbsoluteUri: true } uri || uri.Scheme != Uri.UriSchemeHttp
                || uri.Host != "127.0.0.1" || uri.Port != port || uri.UserInfo.Length != 0 || !current())
                throw new Refusal();
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (current()) return response;
            response.Dispose();
            throw new Refusal();
        }
    }

    internal static bool IsRefusal(Exception error)
    {
        Exception? cause = error;
        for (int depth = 0; cause is not null && depth < 12; depth++, cause = cause.InnerException)
            if (cause is Refusal or PeerAttestationException) return true;
        return false;
    }
}
