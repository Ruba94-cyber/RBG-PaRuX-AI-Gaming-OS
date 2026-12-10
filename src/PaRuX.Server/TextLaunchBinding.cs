namespace PaRuX.Server;

/// <summary>One publication of a managed text process and the descriptor passed to that launch.</summary>
internal sealed class TextLaunchBinding(ExpectedPeerIdentity identity, TextLaunchDescriptor? descriptor,
    IReadOnlyList<HotModelPoolCatalog.Entry>? launchedPoolEntries = null)
{
    internal ExpectedPeerIdentity Identity { get; } = identity;
    internal TextLaunchDescriptor? Descriptor { get; } = descriptor;
    // Router identity must come from the exact launch, not from a missing descriptor or a cached pool.
    internal IReadOnlyList<HotModelPoolCatalog.Entry> LaunchedPoolEntries { get; } =
        Array.AsReadOnly(launchedPoolEntries?.ToArray() ?? []);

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
