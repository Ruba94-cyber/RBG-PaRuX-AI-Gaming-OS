using System.Security.Cryptography;

namespace PaRuX.Server;

/// <summary>Body of POST /api/v1/media/checkpoints/misplaced/migrate.</summary>
internal sealed class MigrateMisplacedCheckpointsRequest
{
    public bool IncludeUserManaged { get; set; }
}

internal sealed record PrepareLegacyCheckpointCopyRequest(string FileName, long SizeBytes);
internal sealed record ConfirmLegacyCheckpointCopyRequest(string ReviewId);
internal sealed record LegacyCheckpointCopyReview(string ReviewId, string FileName, long SizeBytes,
    string Sha256, string Family, string DestinationFolder);
internal sealed record LegacyCheckpointCopyOutcome(string Status, string Reason);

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

    private const int MaximumReviewDirectoryEntries = 8192;
    private static readonly TimeSpan ReviewLifetime = TimeSpan.FromMinutes(10);
    private sealed record PendingReview(LegacyCheckpointCopyReview Review, FoundCheckpoint Source, long CreatedAt,
        CancellationToken Gaming);
    private static PendingReview? _latestReview; // Accessed only under CopyGate. No durable capability or local paths leave Core.

    internal static async Task<LegacyCheckpointCopyReview?> PrepareCopyAsync(PrepareLegacyCheckpointCopyRequest request,
        CancellationToken gaming, CancellationToken ct)
    {
        if (!ModelDownloadProvenanceManifestStore.IsSafeFileName(request.FileName)
            || !request.FileName.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
            || request.SizeBytes is <= 0 or > MediaDiscoveryPolicy.MaxFileBytes) return null;
        if (!await CopyGate.WaitAsync(0, ct).ConfigureAwait(false)) return null;
        try
        {
            _latestReview = null; // Another explicit review replaces the old UI permit.
            ct.ThrowIfCancellationRequested();
            FoundCheckpoint? source = FindExactSource(request.FileName, ct);
            if (source is null || source.Size != request.SizeBytes || !Directory.Exists(LocalAiPaths.ComfyApp)) return null;
            string? sha = await ReadLocalDigestAsync(source, ct).ConfigureAwait(false);
            if (sha is null) return null;
            ct.ThrowIfCancellationRequested();
            gaming.ThrowIfCancellationRequested();
            var review = new LegacyCheckpointCopyReview(Guid.NewGuid().ToString("N"), source.Name, source.Size,
                sha, source.Family.Id, source.FolderName);
            _latestReview = new(review, source, System.Diagnostics.Stopwatch.GetTimestamp(), gaming);
            return review;
        }
        finally { CopyGate.Release(); }
    }

    internal static async Task<LegacyCheckpointCopyOutcome> ConfirmCopyAsync(ConfirmLegacyCheckpointCopyRequest request,
        CancellationToken gaming, CancellationToken ct)
    {
        if (request.ReviewId is not { Length: 32 } || !Guid.TryParseExact(request.ReviewId, "N", out _))
            return new("refused", "invalid_review");
        if (!await CopyGate.WaitAsync(0, ct).ConfigureAwait(false)) return new("busy", "copy_in_progress");
        try
        {
            ct.ThrowIfCancellationRequested();
            PendingReview? pending = _latestReview;
            if (pending is null || pending.Review.ReviewId != request.ReviewId)
                return new("refused", "review_unavailable");
            _latestReview = null; // One confirm. A refusal requires fresh review; never rebind it to another file.
            if (pending.Gaming.IsCancellationRequested || pending.Gaming != gaming
                || System.Diagnostics.Stopwatch.GetElapsedTime(pending.CreatedAt) >= ReviewLifetime)
                return new("refused", "review_expired");

            FoundCheckpoint? source = FindExactSource(pending.Review.FileName, ct);
            if (source is null || source.Path != pending.Source.Path || source.Folder != pending.Source.Folder
                || source.Family.Id != pending.Review.Family || source.Size != pending.Review.SizeBytes
                || !Directory.Exists(LocalAiPaths.ComfyApp))
                return new("refused", "source_or_destination_changed");

            string? currentSha = await ReadLocalDigestAsync(source, ct).ConfigureAwait(false);
            if (currentSha != pending.Review.Sha256) return new("refused", "source_or_destination_changed");
            try
            {
                if (!DestinationSpellingIsExact(source, ct))
                    return new("refused", "destination_not_available");
                bool already = await CopyReviewedBytesAsync(source, currentSha, ct).ConfigureAwait(false);
                return already ? new("already_installed", "exact_bytes_already_present") : new("copied", "original_preserved");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { return new("refused", "destination_not_available"); }
        }
        finally { CopyGate.Release(); }
    }

    private static bool DestinationSpellingIsExact(FoundCheckpoint source, CancellationToken ct)
    {
        if (!Directory.Exists(source.Folder)) return true;
        if ((File.GetAttributes(source.Folder) & NotLocal) != 0) return false;
        int scanned = 0;
        foreach (string path in Directory.EnumerateFiles(source.Folder))
        {
            ct.ThrowIfCancellationRequested();
            if (++scanned > MaximumReviewDirectoryEntries) return false;
            string fileName = Path.GetFileName(path);
            if (string.Equals(fileName, source.Name, StringComparison.OrdinalIgnoreCase) && fileName != source.Name)
                return false;
        }
        return true;
    }

    private static FoundCheckpoint? FindExactSource(string name, CancellationToken ct)
    {
        string directory = ModelDownloadService.ModelsDirectory;
        string? match = null;
        int scanned = 0;
        try
        {
            if ((File.GetAttributes(directory) & NotLocal) != 0) return null;
            foreach (string path in Directory.EnumerateFiles(directory))
            {
                ct.ThrowIfCancellationRequested();
                if (++scanned > MaximumReviewDirectoryEntries) return null;
                string fileName = Path.GetFileName(path);
                if (!string.Equals(fileName, name, StringComparison.OrdinalIgnoreCase)) continue;
                if (match is not null || fileName != name) return null; // Refuse ambiguous or substituted spelling.
                match = path;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        return match is null ? null : Probe(match, directory, includeReceipt: false);
    }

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
                    bool alreadyInPlace = await CopyReviewedBytesAsync(entry, currentSha, ct).ConfigureAwait(false);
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

    private static async Task<bool> CopyReviewedBytesAsync(FoundCheckpoint entry, string sha, CancellationToken ct)
    {
        string destination = Path.Combine(entry.Folder, entry.Name);
        ct.ThrowIfCancellationRequested();
        if (File.Exists(destination) && (File.GetAttributes(destination) & NotLocal) != 0)
            throw new IOException("The installed checkpoint is not a local file.");
        bool already = await MediaCheckpointPlacement.IsVerifiedFilePresentAsync(destination, entry.Size, sha, ct).ConfigureAwait(false);
        if (!already)
            await MediaCheckpointPlacement.CopyVerifiedIntoPlaceAsync(entry.Path, destination, entry.Size, sha, ct).ConfigureAwait(false);
        return already;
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
        List<string> files;
        try { files = Directory.EnumerateFiles(dir, "*.safetensors", SearchOption.TopDirectoryOnly).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }

        foreach (string path in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (Probe(path, dir, includeReceipt: true) is { } source) yield return source;
        }
    }

    private static FoundCheckpoint? Probe(string path, string directory, bool includeReceipt)
    {
        // Never open a header from an offline placeholder or reparse leaf.
        if (ReadLocalInventory(path) is not { } inventory) return null;
        MediaCompanionRegistry registry = MediaCompanionRegistry.Shipped;
        MediaFamilyDetection detection = MediaFamilyDetector.DetectFile(path, registry);
        RegistryFamily? family = detection.FamilyId is null ? null : registry.FindFamily(detection.FamilyId);
        if (family is not { IsSupported: true, MainLoader: not null }) return null;

        string name = Path.GetFileName(path);
        return new(path, name, inventory.Size, family, LocalAiPaths.MainModelFolderPath(family.MainLoader.Folder),
            includeReceipt ? ModelDownloadProvenanceManifestStore.Get(directory, name) : null);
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
