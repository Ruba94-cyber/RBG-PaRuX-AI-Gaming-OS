using System.Security.Cryptography;

namespace PaRuX.Server;

/// <summary>Body of POST /api/v1/media/checkpoints/misplaced/migrate.</summary>
internal sealed class MigrateMisplacedCheckpointsRequest
{
    public bool IncludeUserManaged { get; set; }
}

/// <summary>One media checkpoint found in the text-model folder, with what was (or would be) done about it.</summary>
internal sealed record MisplacedMediaCheckpoint(
    string FileName, string FamilyId, string FamilyName, string TargetFolder, long SizeBytes, bool PaRuXManaged, string Status, string Message);

/// <summary>Finds old media checkpoints and copies them into ComfyUI only on explicit owner request.
/// The original is always preserved. A stale basename receipt grants no authority.</summary>
internal static class MediaCheckpointMigration
{
    private static readonly SemaphoreSlim CopyGate = new(1, 1);
    private const FileAttributes NotLocal = FileAttributes.ReparsePoint | FileAttributes.Offline
        | (FileAttributes)0x40000 | (FileAttributes)0x400000;

    internal static IReadOnlyList<MisplacedMediaCheckpoint> Find(string? modelsDirectory = null) =>
        Scan(modelsDirectory, CancellationToken.None).Select(entry =>
        {
            bool reportedManaged = MetadataMatches(entry);
            return Row(entry, reportedManaged, "found", reportedManaged
                ? entry.Name + " has a PaRuX download record. An explicit copy verifies its bytes before placement in ComfyUI " + entry.FolderName + "."
                : entry.Name + " looks like a " + entry.Family.DisplayName + " model in the text-model folder. PaRuX can copy it into ComfyUI " + entry.FolderName + " and keep the original.");
        }).ToList();

    internal static async Task<IReadOnlyList<MisplacedMediaCheckpoint>> MigrateAsync(bool includeUserManaged,
        string? modelsDirectory = null, CancellationToken ct = default)
    {
        await CopyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = new List<MisplacedMediaCheckpoint>();
            foreach (FoundCheckpoint entry in Scan(modelsDirectory, ct))
            {
                ct.ThrowIfCancellationRequested();
                if (!MetadataMatches(entry) && !includeUserManaged)
                {
                    result.Add(Offer(entry));
                    continue;
                }
                if (!Directory.Exists(LocalAiPaths.ComfyApp))
                {
                    result.Add(Row(entry, false, "waiting_for_comfyui", "Install ComfyUI before copying this checkpoint. The original was left in place."));
                    continue;
                }

                string? currentSha = await ReadLocalDigestAsync(entry, ct).ConfigureAwait(false);
                bool managed = currentSha is not null && MetadataMatches(entry)
                    && string.Equals(entry.Receipt?.ComputedSha256, currentSha, StringComparison.OrdinalIgnoreCase);
                if (!managed && !includeUserManaged)
                {
                    result.Add(Offer(entry));
                    continue;
                }
                if (currentSha is null)
                {
                    result.Add(Row(entry, false, "failed", "The source could not be verified for copying. The original was left in place."));
                    continue;
                }

                try
                {
                    string destination = Path.Combine(entry.Folder, entry.Name);
                    if (File.Exists(destination) && (File.GetAttributes(destination) & NotLocal) != 0)
                        throw new IOException("The installed checkpoint is not a local file.");
                    bool alreadyInPlace = await MediaCheckpointPlacement.IsVerifiedFilePresentAsync(
                        destination, entry.Size, currentSha, ct).ConfigureAwait(false);
                    if (!alreadyInPlace)
                        await MediaCheckpointPlacement.CopyVerifiedIntoPlaceAsync(
                            entry.Path, destination, entry.Size, currentSha, ct).ConfigureAwait(false);
                    result.Add(Row(entry, managed, alreadyInPlace ? "already_installed" : "copied",
                        alreadyInPlace ? "The verified bytes are already installed. The original was left in place."
                            : "The verified checkpoint was copied into ComfyUI. The original was left in place."));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    result.Add(Row(entry, managed, "failed", "The verified copy could not be placed. No existing file was replaced."));
                }
            }
            return result;
        }
        finally { CopyGate.Release(); }
    }

    private static MisplacedMediaCheckpoint Offer(FoundCheckpoint entry) =>
        Row(entry, false, "offered", entry.Name + " was not confirmed as the recorded PaRuX download and was left in place. "
            + "Confirm to copy your file into ComfyUI " + entry.FolderName + " (the original stays).");

    private sealed record FoundCheckpoint(string Path, string Name, long Size, RegistryFamily Family, string Folder,
        PaRuX.Contracts.ModelDownloadProvenance? Receipt)
    {
        internal string FolderName => System.IO.Path.GetFileName(Folder);
    }

    private static MisplacedMediaCheckpoint Row(FoundCheckpoint entry, bool managed, string status, string message) =>
        new(entry.Name, entry.Family.Id, entry.Family.DisplayName, entry.Folder, entry.Size, managed, status, message);

    private static IEnumerable<FoundCheckpoint> Scan(string? modelsDirectory, CancellationToken ct)
    {
        string dir = modelsDirectory ?? ModelDownloadService.ModelsDirectory;
        if (!Directory.Exists(dir)) yield break;
        MediaCompanionRegistry registry = MediaCompanionRegistry.Shipped;
        List<string> files;
        try { files = Directory.EnumerateFiles(dir, "*.safetensors", SearchOption.TopDirectoryOnly).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }

        foreach (string path in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            string name = Path.GetFileName(path);
            // Inventory and explicit copy share this access check. Never open a header from
            // an offline placeholder or reparse leaf just to decide whether it can be listed.
            if (ReadLocalInventory(path) is not { } inventory) continue;
            MediaFamilyDetection detection = MediaFamilyDetector.DetectFile(path, registry);
            RegistryFamily? family = detection.FamilyId is null ? null : registry.FindFamily(detection.FamilyId);
            if (family is not { IsSupported: true, MainLoader: not null }) continue;

            yield return new FoundCheckpoint(path, name, inventory.Size, family, LocalAiPaths.MainModelFolderPath(family.MainLoader.Folder),
                ModelDownloadProvenanceManifestStore.Get(dir, name));
        }
    }

    private static bool MetadataMatches(FoundCheckpoint entry) =>
        entry.Receipt is { ComputedSha256: { } sha, SizeBytes: > 0 } receipt
        && VerifiedDownload.IsValidSha256(sha) && receipt.SizeBytes == entry.Size
        && CurrentLocalStamp(entry) == receipt.FileLastWriteUtc;

    private static DateTime? CurrentLocalStamp(FoundCheckpoint entry) =>
        ReadLocalInventory(entry.Path) is { } inventory && inventory.Size == entry.Size
            ? inventory.Stamp : null;

    private static (long Size, DateTime Stamp)? ReadLocalInventory(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || (info.Attributes & NotLocal) != 0) return null;
            long length = info.Length;
            return length is > 0 and <= MediaDiscoveryPolicy.MaxFileBytes
                ? (length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static async Task<string?> ReadLocalDigestAsync(FoundCheckpoint entry, CancellationToken ct)
    {
        if (CurrentLocalStamp(entry) is not { } before) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            await using var file = new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (file.Length != entry.Size) return null;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[128 * 1024];
            long remaining = entry.Size;
            while (remaining > 0)
            {
                int read = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), budget.Token)
                    .ConfigureAwait(false);
                if (read == 0) return null;
                hash.AppendData(buffer, 0, read);
                remaining -= read;
            }
            return await file.ReadAsync(buffer.AsMemory(0, 1), budget.Token).ConfigureAwait(false) == 0
                && file.Length == entry.Size && CurrentLocalStamp(entry) == before
                ? Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
