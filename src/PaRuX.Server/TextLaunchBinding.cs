namespace PaRuX.Server;

/// <summary>One publication of a managed text process and its exact launch descriptor outcome.</summary>
internal sealed class TextLaunchBinding(ExpectedPeerIdentity identity, TextLaunchDescriptor? descriptor,
    IReadOnlyList<HotModelPoolCatalog.Entry>? launchedPoolEntries = null, string? descriptorRefusal = null,
    int contextProbePort = 0, object? contextProbeWitness = null)
{
    internal ExpectedPeerIdentity Identity { get; } = identity;
    internal TextLaunchDescriptor? Descriptor { get; } = descriptor;
    // A diagnostic is not evidence that the unsupported configuration (e.g. a projector)
    // is eligible for any route. It only explains why this owned launch could not be described.
    private string? DescriptorRefusal { get; } = descriptor is null ? descriptorRefusal : null;
    internal bool HasDescriptorRefusal => !string.IsNullOrEmpty(DescriptorRefusal);

    internal string? ReadCurrentDescriptorRefusal(int? recordedProcessId,
        Func<TextLaunchBinding?> readPublished, IPeerProcessInspector? inspector = null) =>
        recordedProcessId == Identity.ProcessId && HasDescriptorRefusal
            && VerifyStillCurrent(readPublished, inspector) ? DescriptorRefusal : null;

    // Router identity must come from the exact launch, not from a missing descriptor or a cached pool.
    internal IReadOnlyList<HotModelPoolCatalog.Entry> LaunchedPoolEntries { get; } =
        Array.AsReadOnly(launchedPoolEntries?.ToArray() ?? []);

    // No raw key is stored on the launch binding. Its opaque in-process witness
    // can authorize only the credential issued for that child and port.
    internal bool OwnsContextProbeCredential(int port) => port == contextProbePort && contextProbeWitness is not null
        && ManagedRuntimeCredentials.IsCurrentContextProbeCredential(port, contextProbeWitness);

    internal bool AuthorizeContextProbe(HttpClient client, int port) =>
        port == contextProbePort && contextProbeWitness is not null
        && ManagedRuntimeCredentials.TryAuthorizeContextProbe(client, port, contextProbeWitness);

    /// <summary>
    /// Query the OS for the captured process, then verify that the same launch is still published.
    /// Reference identity matters: even an equal descriptor or peer does not renew an old binding.
    /// A snapshot is not a process lease or permission to send; callers must still bind the
    /// connected peer, check the selected model, and revalidate at the use boundary.
    /// </summary>
    internal bool VerifyStillCurrent(
        Func<TextLaunchBinding?> readPublished, IPeerProcessInspector? inspector = null)
    {
        if (!ReferenceEquals(this, readPublished())) return false;
        ExpectedPeerIdentity? live = ConnectedPeerAttestation.TryCaptureIdentity(Identity.ProcessId, inspector);
        return live is { } now
            && now.StartTimeUtcTicks == Identity.StartTimeUtcTicks
            && ConnectedPeerAttestation.SameImage(Identity.ImagePath, now.ImagePath)
            && ReferenceEquals(this, readPublished());
    }
}
