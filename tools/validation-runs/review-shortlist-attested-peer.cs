using System;
using System.Net;
using System.Net.Http;
using PaRuX.Server;

namespace PaRuX.LocalValidation;

// Compiled alongside the actual managed runtime attachment code. This tiny
// bridge does not receive or handle the owner credential.
public static class ReviewedShortlistAttestedPeer
{
    public static long CaptureStartUtcTicks(int processId, long bootstrapUtcTicks, string executable)
    {
        if (ConnectedPeerAttestation.TryCaptureIdentity(processId) is not { } identity ||
            identity.StartTimeUtcTicks > bootstrapUtcTicks ||
            !ConnectedPeerAttestation.SameImage(executable, identity.ImagePath))
            throw new InvalidOperationException("The selected Core process could not be verified.");
        return identity.StartTimeUtcTicks;
    }

    public static RetainedAssistant ObserveAssistant(int processId, long startedUtcTicks, string executable)
    {
        if (!new WindowsPeerProcessInspector().TryOpen(processId, out IPeerProcessLease lease))
            throw new InvalidOperationException("The selected assistant process could not be opened.");
        if (lease.StartTimeUtcTicks != startedUtcTicks
            || !ConnectedPeerAttestation.SameImage(executable, lease.ImagePath)
            || WindowsPeerProcessInspector.ReadPositiveExit(lease) is not false)
        {
            lease.Dispose();
            throw new InvalidOperationException("The selected live assistant process could not be verified.");
        }
        return new RetainedAssistant(lease);
    }

    public sealed class RetainedAssistant : IDisposable
    {
        private readonly IPeerProcessLease _lease;
        internal RetainedAssistant(IPeerProcessLease lease) => _lease = lease;
        public bool? ReadPositiveExit() => WindowsPeerProcessInspector.ReadPositiveExit(_lease);
        public void Dispose() => _lease.Dispose();
    }

    public static SocketsHttpHandler CreateHandler(int port, int processId, long processStartUtcTicks, string executable)
    {
        if (port is < 1 or > 65535 || processId <= 0 || processStartUtcTicks <= 0 || string.IsNullOrWhiteSpace(executable))
            throw new ArgumentException("The reviewed Core identity is incomplete.");
        var expected = new ExpectedPeerIdentity(processId, processStartUtcTicks, executable);
        var handler = AttestedLoopbackHttp.CreateHandler(
            target => target.Address.Equals(IPAddress.Loopback) && target.Port == port ? new[] { expected } : Array.Empty<ExpectedPeerIdentity>(),
            allowUnattestedWhenPlatformUnsupported: false);
        handler.UseCookies = false;
        return handler;
    }
}
