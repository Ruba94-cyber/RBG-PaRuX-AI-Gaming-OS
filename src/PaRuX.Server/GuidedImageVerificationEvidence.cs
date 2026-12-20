using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Local evidence from explicit guided Image Verify. Nothing here resolves a graph or permits generation.</summary>
internal sealed class GuidedImageVerificationEvidence : IDisposable
{
    internal sealed record Selection(GuidedMediaDiscoveryPin Main, IReadOnlyList<MediaCompanionActivationLease.Pin> Companions)
    {
        internal static Selection? Observe(GuidedMediaDiscoveryPin pin, MediaCompanionPlan plan) =>
            plan.Type == "image" && plan.FamilyId == pin.RegistryFamily && plan.MainFileName == pin.FileName
            && MediaCompanionActivationLease.ReadPins(plan) is { } companions
            ? new(pin, Array.AsReadOnly(companions)) : null;

        internal bool Matches(Selection? other) =>
            other is not null && Main == other.Main && Companions.SequenceEqual(other.Companions);
    }

    internal sealed record Receipt(Selection Selected, IReadOnlyList<string> LocalFileStamps);
    internal delegate LocalDepthPackStorage.VerifiedHeldAsset HoldAsset(string folder, LocalDepthAsset asset,
        byte[] domain, Action<Stream>? verifyStructure, CancellationToken ct);
    private sealed record Held(Selection Selected, List<LocalDepthPackStorage.VerifiedHeldAsset> Assets, Action RequirePaths);
    private Held? _held;

    private GuidedImageVerificationEvidence(Selection selected, List<LocalDepthPackStorage.VerifiedHeldAsset> held, Action requirePaths) =>
        _held = new(selected, held, requirePaths);

    internal static GuidedImageVerificationEvidence Verify(string modelsRoot, Selection selected,
        HoldAsset hold, CancellationToken ct, Action<GuidedMediaCheckpointIdentity, string, string>? requirePaths = null)
    {
        var owned = new List<LocalDepthPackStorage.VerifiedHeldAsset>();
        bool success = false;
        try
        {
            var pin = selected.Main;
            var identity = GuidedMediaCheckpointIdentity.Require(pin.RegistryFamily, pin.FileName, "image", MediaCompanionRegistry.Shipped);
            string directory = Path.Combine(modelsRoot, identity.Folder);
            string other = Path.Combine(modelsRoot, identity.Folder == "checkpoints" ? "diffusion_models" : "checkpoints");
            void CheckMainPaths()
            {
                ct.ThrowIfCancellationRequested();
                if (requirePaths is not null) { requirePaths(identity, directory, other); return; }
                if (!InstalledMediaTemplateInspection.HasOrdinaryDirectoryChain(directory, GuidedMediaCheckpointIdentity.IsOrdinaryLocalDirectory, ct: ct)
                    || !InstalledMediaTemplateInspection.HasOrdinaryDirectoryChain(other, GuidedMediaCheckpointIdentity.IsOrdinaryLocalDirectory,
                        allowMissingLeaf: true, ct: ct)) throw Refused();
                identity.RequireUnambiguousLoaderPaths(directory, other, requireExisting: true);
            }

            var domain = "parux-guided-image-held-verification-v1\0"u8.ToArray();
            CheckMainPaths();
            owned.Add(hold(directory, new LocalDepthAsset(pin.FileName, pin.SizeBytes, pin.Sha256, true),
                domain, identity.RequireHeader, ct));
            foreach (var companion in selected.Companions)
            {
                ct.ThrowIfCancellationRequested();
                owned.Add(hold(Path.Combine(modelsRoot, companion.Folder),
                    new LocalDepthAsset(companion.FileName, companion.Size, companion.Sha256, true),
                    domain, null, ct));
            }
            CheckMainPaths();
            ct.ThrowIfCancellationRequested();
            var evidence = new GuidedImageVerificationEvidence(selected, owned, CheckMainPaths);
            success = true;
            return evidence;
        }
        finally
        {
            if (!success) foreach (var file in owned) file.Lease.Dispose();
        }
    }

    internal Receipt? TrySeal(Selection? current, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_held is not { } held || !held.Selected.Matches(current)) return null;
        held.RequirePaths();
        if (held.Assets.Any(file => !VerifiedDownload.IsValidSha256(file.Stamp) || !file.Lease.StillMatches())) return null;
        ct.ThrowIfCancellationRequested();
        return new(held.Selected, Array.AsReadOnly(held.Assets.Select(file => file.Stamp).ToArray()));
    }

    public void Dispose()
    {
        Held? held = _held;
        _held = null;
        if (held is not null) foreach (var file in held.Assets) file.Lease.Dispose();
    }

    internal static InvalidDataException Refused() =>
        new("The exact guided Image checkpoint and companions could not be verified together. Nothing was changed.");
}
