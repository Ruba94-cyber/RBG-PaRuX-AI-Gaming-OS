using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>List-time companion evidence only. Neither a launch grant nor a hash of current local bytes.</summary>
internal static class ManagedProjectorAdvisory
{
    internal readonly record struct Observation(string Name, ModelDownloadProvenance? Record, bool CurrentOrdinaryFile);

    internal static string? Choose(VisionProjectorManifest manifest, IReadOnlyList<Observation> modelParts,
        IEnumerable<Observation> projectors, bool complete = true)
    {
        return Choose(manifest, modelParts, projectors, out _, complete);
    }

    internal static string? Choose(VisionProjectorManifest manifest, IReadOnlyList<Observation> modelParts,
        IEnumerable<Observation> projectors, out bool observedRecordedPair, bool complete = true)
    {
        observedRecordedPair = false;
        if (modelParts.Count == 0) return null;
        Observation first = modelParts[0];
        // An exact source record that has since lost its size/time match is not
        // an unrecorded legacy model. It must not inherit another repo's projector.
        bool hasRecordedPin = modelParts.Any(item => HasSourcePin(item.Record));
        if (!hasRecordedPin)
        {
            VisionFamily? legacyFamily = manifest.FamilyFor(first.Name);
            return legacyFamily is null ? null : manifest.ChooseProjector(projectors
                .Where(item => GgufFileNaming.IsProjector(item.Name) && manifest.FamilyFor(item.Name)?.Id == legacyFamily.Id)
                .Select(item => item.Name));
        }

        if (!complete || CurrentVerifiedPin(first) is not { } origin) return null;
        foreach (Observation part in modelParts.Skip(1))
        {
            if (CurrentVerifiedPin(part) is not { } pin || !SameOrigin(origin, pin)
                || RepositoryDirectory(origin.RepoFilePath!) != RepositoryDirectory(pin.RepoFilePath!))
                return null;
        }

        VisionFamily? family = manifest.FamilyFor(origin.RepoFilePath) ?? manifest.FamilyFor(origin.RepoId);
        if (family is null) return null;
        string? match = null;
        foreach (Observation projector in projectors)
        {
            if (!GgufFileNaming.IsProjector(projector.Name) || CurrentVerifiedPin(projector) is not { } pin
                || !SameOrigin(origin, pin) || manifest.FamilyFor(pin.RepoFilePath)?.Id != family.Id)
                continue;
            // The manifest does not persist which plan selected a companion.
            // Do not choose between independently recorded eligible variants.
            if (match is not null) return null;
            match = projector.Name;
        }
        observedRecordedPair = match is not null;
        return match;
    }

    private static string RepositoryDirectory(string filePath) => filePath[..(filePath.LastIndexOf('/') + 1)];

    private static bool SameOrigin(ModelDownloadProvenance a, ModelDownloadProvenance b) =>
        a.RepoId == b.RepoId && ModelRevisionIdentity.Normalize(a.Revision) == ModelRevisionIdentity.Normalize(b.Revision);

    private static bool HasSourcePin(ModelDownloadProvenance? record) =>
        record is { RepoFilePath.Length: > 0, PinnedSourceUrl.Length: > 0 }
        && ModelRevisionIdentity.Normalize(record.Revision) is not null;

    private static ModelDownloadProvenance? CurrentVerifiedPin(Observation file)
    {
        if (!file.CurrentOrdinaryFile || file.Record is not { IntegrityStatus: "verified", SizeBytes: > 0 } pin
            || ModelRevisionIdentity.Normalize(pin.Revision) is not { } revision
            || !ModelDiscoveryIdentity.IsSafeRepoId(pin.RepoId)
            || !ModelDiscoveryIdentity.IsSafeRepoFilePath(pin.RepoFilePath)
            || pin.RepoFilePath!.Split('/')[^1] != file.Name
            || pin.PinnedSourceUrl != ModelDiscoveryIdentity.PinnedUrl(pin.RepoId, revision, pin.RepoFilePath)
            || ModelDiscoveryIdentity.NormalizeSha256(pin.ExpectedSha256) is not { } digest
            || ModelDiscoveryIdentity.NormalizeSha256(pin.ComputedSha256) != digest)
            return null;
        return pin;
    }
}
