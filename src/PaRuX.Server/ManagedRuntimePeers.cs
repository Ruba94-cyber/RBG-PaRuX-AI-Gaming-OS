using System.Net;

namespace PaRuX.Server;

/// <summary>Expected peers for the PaRuX-managed text runtime.</summary>
internal static class ManagedRuntimePeers
{
    private static readonly Lazy<ExpectedPeerIdentity?> Core = new(
        () => ConnectedPeerAttestation.TryCaptureIdentity(Environment.ProcessId),
        LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// The runtime PaRuX launched: the identity recorded by LocalAiProcessManager at Process.Start
    /// (PID + creation time + image path), never a PID read back from a file. Empty when nothing
    /// has been launched in this Core session, which makes attestation refuse.
    /// </summary>
    internal static IReadOnlyList<ExpectedPeerIdentity> Current() =>
        LocalAiProcessManager.TryGetTextLaunchIdentity(out ExpectedPeerIdentity launched)
            ? new[] { launched }
            : Array.Empty<ExpectedPeerIdentity>();

    /// <summary>
    /// Fresh on every connection. Core's own identity is added only when Core itself is the sole
    /// listener on that exact port (the in-process benchmark/test runtime), because only then is
    /// "Core answered" the same thing as "PaRuX answered". The connection owner must still equal
    /// the identity; Core is never a trusted peer for a port somebody else listens on.
    /// </summary>
    internal static IReadOnlyList<ExpectedPeerIdentity> ForEndpoint(IPEndPoint server)
    {
        IReadOnlyList<ExpectedPeerIdentity> launched = Current();
        if (Core.Value is not { } core || !ManagedListenerOwnership.IsOwnedByThisProcess(server.Port))
            return launched;
        return new List<ExpectedPeerIdentity>(launched) { core };
    }

    /// <summary>Core ships Windows-only, so a platform without OS attestation refuses rather than passes through.</summary>
    /// <remarks>SEC-F01: the runtime key is attached outside the attested handler, so it is written only on a connection already attested to the launched process.</remarks>
    internal static HttpMessageHandler CreateHandler() => new ManagedRuntimeKeyHandler(AttestedLoopbackHttp.CreateHandler(
        ForEndpoint, allowUnattestedWhenPlatformUnsupported: false,
        connectedPeerCheck: ManagedListenerOwnership.IsConnectedPeerStrictlyOwnedBy));
}
