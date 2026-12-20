namespace PaRuX.Server;

/// <summary>One publication of a managed text process and its exact launch descriptor outcome.</summary>
internal sealed class TextLaunchBinding(ExpectedPeerIdentity identity, TextLaunchDescriptor? descriptor,
    IReadOnlyList<HotModelPoolCatalog.Entry>? launchedPoolEntries = null, string? descriptorRefusal = null,
    int contextProbePort = 0, object? contextProbeWitness = null, VisionTextLaunchProof? vision = null,
    bool mediaAssistantLaunch = false)
{
    internal ExpectedPeerIdentity Identity { get; } = identity;
    internal TextLaunchDescriptor? Descriptor { get; } = descriptor;
    internal VisionTextLaunchProof? Vision { get; } = vision;
    // The dedicated launch path supplies this immutable role; a local profile
    // label read later cannot make another PaRuX text launch a media helper.
    internal bool IsOwnedMediaAssistantLaunch { get; } = mediaAssistantLaunch;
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


/// <summary>Exact single vision process argv bindings, not a comparable text fingerprint or proof of model bytes.</summary>
internal sealed record VisionTextLaunchProof(string ModelPath, string ProjectorPath, string ModelAlias, int Port)
{
    internal static VisionTextLaunchProof? Capture(string? backend, IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string> environment)
    {
        if (args.Count is <= 0 or > 256) return null;
        string? projector = null, mediaDirectory = null;
        var comparableText = new List<string>(args.Count);
        for (int i = 0; i < args.Count; i++)
        {
            string flag = args[i];
            if (flag is not ("--mmproj" or "--media-path"))
            {
                comparableText.Add(flag);
                if (TextLaunchDescriptor.TakesArgumentValue(flag))
                {
                    if (++i >= args.Count || args[i].StartsWith("--", StringComparison.Ordinal)) return null;
                    comparableText.Add(args[i]);
                }
                continue;
            }

            // Only these two known file bindings are extracted. The existing strict validator
            // still rejects alternate/duplicate model flags, routers and file-valued environment.
            if (++i >= args.Count || !QualifiedPath(args[i])) return null;
            if (flag == "--mmproj")
            {
                if (projector is not null) return null;
                projector = args[i];
            }
            else
            {
                if (mediaDirectory is not null) return null;
                mediaDirectory = args[i];
            }
        }
        if (projector is null
            || TextLaunchDescriptor.Create(backend, comparableText, environment).Descriptor is not { } exact
            || !QualifiedPath(exact.ModelPath) || exact.ModelAlias is not { Length: > 0 and <= 128 } alias
            || ReadValue("--host") != "127.0.0.1"
            || !int.TryParse(ReadValue("--port"),
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int port)
            || port is <= 0 or > 65535) return null;
        return new(exact.ModelPath, projector, alias, port);

        string? ReadValue(string flag)
        {
            int index = comparableText.IndexOf(flag);
            return index >= 0 && index + 1 < comparableText.Count ? comparableText[index + 1] : null;
        }

        static bool QualifiedPath(string value) => value.Length is > 0 and <= 4096
            && !value.Any(char.IsControl) && Path.IsPathFullyQualified(value);
    }
}
