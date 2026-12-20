using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Retains the exact verified companion read handles through guided selection.
/// This is not a promise about a later ComfyUI loader open.</summary>
internal sealed class MediaCompanionActivationLease : IDisposable
{
    private const int MaximumCompanions = 16;

    internal sealed record Pin(string Role, string Folder, string FileName, long Size, string Sha256,
        string Repository, string RepositoryPath, string Revision, string? ClipType);
    private readonly string _type, _family, _file;
    private readonly Pin[] _pins;
    private readonly List<FileStream> _files;
    private bool _disposed;

    private MediaCompanionActivationLease(string type, string family, string file, Pin[] pins, List<FileStream> files) =>
        (_type, _family, _file, _pins, _files) = (type, family, file, pins, files);

    internal static async Task<(string Stamp, MediaCompanionActivationLease Lease)> VerifyForActivationAsync(
        MediaCompanionPlan plan, string expectedCheckpoint, string modelsRoot, Func<MediaCompanionPlan, string?> inventoryStamp,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (plan.MainFileName != expectedCheckpoint || ReadPins(plan) is not { } pins
            || inventoryStamp(plan) is not { } stamp)
            throw Invalid();

        var lease = new MediaCompanionActivationLease(plan.Type, plan.FamilyId!, plan.MainFileName, pins, []);
        bool complete = false;
        try
        {
            if (pins.Length > 0 && !GuidedMediaCheckpointIdentity.IsOrdinaryLocalDirectory(modelsRoot))
                throw Invalid();
            foreach (Pin pin in pins)
            {
                ct.ThrowIfCancellationRequested();
                string folder = Path.Combine(modelsRoot, pin.Folder);
                if (!GuidedMediaCheckpointIdentity.IsOrdinaryLocalDirectory(folder)) throw Invalid();
                FileStream stream = await MediaCheckpointPlacement.OpenVerifiedFileAsync(
                    Path.Combine(folder, pin.FileName), pin.Size, pin.Sha256, ct, requireOrdinaryLocalFile: true)
                    .ConfigureAwait(false) ?? throw Invalid();
                lease._files.Add(stream);
            }
            ct.ThrowIfCancellationRequested();
            if (!lease.Matches(plan) || !string.Equals(stamp, inventoryStamp(plan), StringComparison.Ordinal))
                throw Invalid();
            ct.ThrowIfCancellationRequested();
            complete = true;
            return (stamp, lease);
        }
        finally
        {
            if (!complete) lease.Dispose();
        }
    }

    internal bool Matches(MediaCompanionPlan plan) =>
        !_disposed && _files.Count == _pins.Length && plan.Type == _type && plan.FamilyId == _family
        && plan.MainFileName == _file && ReadPins(plan) is { } pins && _pins.SequenceEqual(pins);

    internal static Pin[]? ReadPins(MediaCompanionPlan plan)
    {
        if (plan.Support != "supported" || plan.Type is not ("image" or "edit" or "video")
            || string.IsNullOrWhiteSpace(plan.FamilyId) || plan.Missing is not { Count: 0 }
            || plan.Companions is not { Count: <= MaximumCompanions }) return null;
        var result = new List<Pin>(plan.Companions.Count);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (MediaCompanionItem item in plan.Companions)
        {
            if (item is not { State: "installed", Fetchable: true, PinnedSizeBytes: > 0,
                    Repository: { } repository, RepositoryPath: { } repositoryPath, Revision: { } revision }
                || !MediaCompanionRegistry.IsCompanionFolder(item.Folder)
                || !PaRuXPathSafety.IsSimpleFileName(item.FileName)
                || !paths.Add(item.Folder + "/" + item.FileName)
                || !ModelDiscoveryIdentity.IsSafeRepoId(repository) || !ModelDiscoveryIdentity.IsSafeRepoFilePath(repositoryPath)
                || !ModelRevisionIdentity.IsValid(revision) || !VerifiedDownload.IsValidSha256(item.Sha256)
                || item.InstalledSizeBytes != item.PinnedSizeBytes) return null;
            result.Add(new(item.Role, item.Folder, item.FileName, item.PinnedSizeBytes!.Value,
                item.Sha256!.ToLowerInvariant(), repository, repositoryPath, revision, item.ClipType));
        }
        return result.OrderBy(pin => pin.Folder, StringComparer.Ordinal)
            .ThenBy(pin => pin.FileName, StringComparer.Ordinal).ToArray();
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (FileStream file in _files)
        {
            try { file.Dispose(); }
            catch (IOException) { /* Read-only cleanup cannot invalidate a settled selection. */ }
        }
        _files.Clear();
    }

    private static InvalidDataException Invalid() =>
        new("The complete pinned companion inventory could not be bound to guided selection.");
}
