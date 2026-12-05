using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server.Orchestration.Gaming.Downloads;

/// <summary>Private restart evidence only; none of these states authorizes recovery writes or deletion.</summary>
internal static class PortableGameInstallIntentJournal
{
    internal enum RecoveryState
    {
        UnknownPreserve, PreparedNoFilesystemObserved, StagingObservedPreserve,
        PublishedUnregisteredOrMetadataRemovedPreserve, ReferencedPreserve, CompletedPreserve
    }

    internal sealed record ReviewEntry(string OperationId, string State);
    internal sealed record ReviewResult(IReadOnlyList<ReviewEntry> Entries, bool Truncated);

    internal sealed record Intent(Guid Id, string PreparedFileSha256)
    {
        internal string StagingLeaf => PortableGameInstallIntentJournal.StagingLeaf(Id);
        internal string InstalledLeaf => PortableGameInstallIntentJournal.InstalledLeaf(Id);
    }

    private sealed record Prepared(int Version, Guid Id, string RootSha256, string ZipSha256,
        long ZipBytes, string RelativeExecutable);
    private sealed record Finished(int Version, Guid Id, string PreparedFileSha256, string LibraryId);

    private const int MaximumRecordBytes = 4096;
    private const string JournalLeaf = ".parux-portable-intents";
    private const string PreparedSuffix = ".prepared.json", CompletedSuffix = ".completed.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 6, AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true
    };

    /// <summary>Call under the existing install-root lease, before creating either candidate leaf.</summary>
    internal static Intent Prepare(string managedRoot, Guid operationId, string verifiedZipSha256,
        long verifiedZipBytes, string normalizedRelativeExecutable, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string root = CheckRoot(managedRoot);
        var record = new Prepared(1, operationId, RootDigest(root),
            verifiedZipSha256?.ToLowerInvariant() ?? "", verifiedZipBytes, normalizedRelativeExecutable);
        ValidatePrepared(record, operationId, root);
        if (ObserveDirectory(Path.Combine(root, StagingLeaf(operationId))) ||
            ObserveDirectory(Path.Combine(root, InstalledLeaf(operationId))))
            throw Unknown();

        string journal = JournalDirectory(root, create: true);
        if (AttributesOrMissing(CompletedPath(journal, operationId)).HasValue) throw Unknown();
        string hash = Publish(PreparedPath(journal, operationId), record, ct);
        return new(operationId, hash);
    }

    /// <summary>Record actual Add success and final install checks. The marker is not a library transaction.</summary>
    internal static void Complete(string managedRoot, Intent intent, string registeredLibraryId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(intent);
        try
        {
            if (!IsLibraryId(registeredLibraryId)) throw Unknown();
            string root = CheckRoot(managedRoot);
            string journal = JournalDirectory(root, create: false);
            var (prepared, hash) = ReadPrepared(root, journal, intent.Id, ct);
            if (!string.Equals(hash, intent.PreparedFileSha256, StringComparison.Ordinal) ||
                ObserveDirectory(Path.Combine(root, StagingLeaf(intent.Id))) ||
                !HasExecutable(Path.Combine(root, InstalledLeaf(intent.Id)), prepared.RelativeExecutable))
                throw Unknown();
            Publish(CompletedPath(journal, intent.Id), new Finished(1, intent.Id, hash, registeredLibraryId), ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or ArgumentException or NotSupportedException or SecurityException)
        {
            // The installer may preserve its successful Add when this OPTIONAL
            // marker fails. Keep lower-level paths and JSON outside that surface.
            throw Unknown();
        }
    }

    internal static bool HasReviewJournal(string managedRoot) =>
        ObserveDirectory(Path.Combine(CheckRoot(managedRoot), JournalLeaf));

    /// <summary>Read only PaRuX's private intent envelope names, not game folders or source archives.</summary>
    internal static ReviewResult Review(string managedRoot, ManualGameLibrary library, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(library);
        return Review(managedRoot, library.List, ct);
    }

    internal static ReviewResult Review(string managedRoot, Func<IReadOnlyList<ManualGameDto>> readLibrary, CancellationToken ct)
    {
        const int maximumScanned = 256, maximumResults = 32;
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(readLibrary);
        // A fresh data root is normal. Denied/malformed roots are not represented as verified-empty.
        if (AttributesOrMissing(managedRoot) is null) return new([], false);
        string root = CheckRoot(managedRoot);
        string journal = Path.Combine(root, JournalLeaf);
        if (!ObserveDirectory(journal)) return new([], false);
        // Every unfinished operation uses the same library observation. Read
        // lazily so completion-only reviews need no library I/O, and keep a
        // read failure consistent until the next explicit review.
        var libraryObservation = new Lazy<IReadOnlyList<ManualGameDto>>(readLibrary);
        IReadOnlyList<ManualGameDto> ObserveLibrary() => libraryObservation.Value;
        var entries = new List<ReviewEntry>();
        var observed = new HashSet<Guid>();
        int scanned = 0;
        foreach (string file in Directory.EnumerateFileSystemEntries(journal))
        {
            ct.ThrowIfCancellationRequested();
            if (scanned++ >= maximumScanned || entries.Count >= maximumResults)
                return new(entries, true);
            string name = Path.GetFileName(file);
            if (name.Length <= 32 ||
                (!name.AsSpan(32).SequenceEqual(PreparedSuffix) && !name.AsSpan(32).SequenceEqual(CompletedSuffix)) ||
                !Guid.TryParseExact(name.AsSpan(0, 32), "N", out Guid id) ||
                id == Guid.Empty || !name.AsSpan(0, 32).SequenceEqual(id.ToString("N")) ||
                !observed.Add(id))
                continue;
            // An unpaired completion marker is incomplete evidence, not proof
            // of success or an empty journal. Inspect still requires both records
            // to validate completion and never uses their presence to modify files.
            var state = Inspect(root, id, ObserveLibrary, ct);
            if (state != RecoveryState.CompletedPreserve)
                entries.Add(new(id.ToString("N"), state.ToString()));
        }
        return new(entries, false);
    }

    /// <summary>Examine a known ID; do not enumerate candidate siblings, invoke software or modify files.</summary>
    internal static RecoveryState Inspect(string managedRoot, Guid operationId, ManualGameLibrary library, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(library);
        return Inspect(managedRoot, operationId, library.List, ct);
    }

    private static RecoveryState Inspect(string managedRoot, Guid operationId, Func<IReadOnlyList<ManualGameDto>> readLibrary, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (operationId == Guid.Empty) return RecoveryState.UnknownPreserve;
        try
        {
            string root = CheckRoot(managedRoot);
            string journal = JournalDirectory(root, create: false);
            var (prepared, hash) = ReadPrepared(root, journal, operationId, ct);
            string marker = CompletedPath(journal, operationId);
            if (AttributesOrMissing(marker).HasValue)
            {
                var (finished, _) = ReadRecord<Finished>(marker, ct);
                if (finished is not { Version: 1 } || finished.Id != operationId ||
                    !IsLibraryId(finished.LibraryId) || finished.PreparedFileSha256 != hash) throw Unknown();

                // Metadata can intentionally be removed after install; preserve regardless.
                return RecoveryState.CompletedPreserve;
            }

            string staged = Path.Combine(root, StagingLeaf(operationId));
            string installed = Path.Combine(root, InstalledLeaf(operationId));
            bool stagingExists = ObserveDirectory(staged), installedExists = ObserveDirectory(installed);
            if (stagingExists && installedExists) return RecoveryState.UnknownPreserve;

            ct.ThrowIfCancellationRequested();
            var known = readLibrary();
            foreach (var game in known)
            {
                ct.ThrowIfCancellationRequested();
                if (ReferencesCandidate(game.ExecutablePath, installed) ||
                    ReferencesCandidate(game.WorkingDirectory, installed) ||
                    ReferencesCandidate(game.GameFilePath, installed) ||
                    ReferencesCandidate(game.ExecutablePath, staged) ||
                    ReferencesCandidate(game.WorkingDirectory, staged) ||
                    ReferencesCandidate(game.GameFilePath, staged))
                    return RecoveryState.ReferencedPreserve;
            }

            if (installedExists)
                return HasExecutable(installed, prepared.RelativeExecutable)
                    ? RecoveryState.PublishedUnregisteredOrMetadataRemovedPreserve : RecoveryState.UnknownPreserve;
            return stagingExists ? RecoveryState.StagingObservedPreserve : RecoveryState.PreparedNoFilesystemObserved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
            JsonException or ArgumentException or NotSupportedException or SecurityException)
        {
            return RecoveryState.UnknownPreserve;
        }
    }

    private static bool ReferencesCandidate(string? value, string candidate)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        // Do not normalize a legacy relative path against an unrelated current directory.
        if (!Path.IsPathFullyQualified(value)) throw Unknown();
        string checkedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        return checkedPath.Equals(candidate, PathComparer) ||
            checkedPath.StartsWith(candidate + Path.DirectorySeparatorChar, PathComparer);
    }

    private static bool HasExecutable(string directory, string relative)
    {
        if (!ObserveDirectory(directory)) return false;
        string[] parts = relative.Split('/');
        for (int i = 0; i < parts.Length - 1; i++)
        {
            directory = Path.Combine(directory, parts[i]);
            if (!ObserveDirectory(directory)) return false;
        }
        FileAttributes? attributes = AttributesOrMissing(Path.Combine(directory, parts[^1]));
        return attributes is { } leaf && (leaf & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
    }

    private static string CheckRoot(string value)
    {
        if (!Path.IsPathFullyQualified(value) || value.StartsWith(@"\\", StringComparison.Ordinal) ||
            value.StartsWith("//", StringComparison.Ordinal) ||
            (OperatingSystem.IsWindows() && (value.Length < 3 || value[1] != ':' || value.AsSpan(2).Contains(':'))))
            throw Unknown();
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        string volume = Path.GetPathRoot(root)!;
        if (root.Equals(volume, PathComparer) || new DriveInfo(volume).DriveType is
            DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory) throw Unknown();
        string prefix = volume;
        foreach (string component in root[volume.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            prefix = Path.Combine(prefix, component);
            if (!ObserveDirectory(prefix)) throw Unknown();
        }
        return root;
    }

    private static string JournalDirectory(string root, bool create)
    {
        string journal = Path.Combine(root, JournalLeaf);
        if (!ObserveDirectory(journal))
        {
            if (!create) throw Unknown();
            Directory.CreateDirectory(journal);
            if (!ObserveDirectory(journal)) throw Unknown();
        }
        return journal;
    }

    private static FileAttributes? AttributesOrMissing(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static bool ObserveDirectory(string path)
    {
        FileAttributes? attributes = AttributesOrMissing(path);
        if (attributes is null) return false;
        if ((attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != FileAttributes.Directory)
            throw Unknown();
        return true;
    }

    private static (Prepared Record, string Sha256) ReadPrepared(string root, string journal, Guid id, CancellationToken ct)
    {
        var (prepared, hash) = ReadRecord<Prepared>(PreparedPath(journal, id), ct);
        ValidatePrepared(prepared, id, root);
        return (prepared, hash);
    }

    private static void ValidatePrepared(Prepared prepared, Guid id, string root)
    {
        if (id == Guid.Empty || prepared.Version != 1 || prepared.Id != id ||
            prepared.RootSha256 != RootDigest(root) || !IsDigest(prepared.ZipSha256) ||
            prepared.ZipBytes is <= 0 or > PortableGameInstallService.MaxArchiveBytes ||
            !PortableGameInstallService.ValidPortableEntryPoint(prepared.RelativeExecutable) ||
            prepared.RelativeExecutable.Contains('\\'))
            throw Unknown();
    }

    private static (T Record, string Sha256) ReadRecord<T>(string path, CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        if (AttributesOrMissing(path) is not { } attributes ||
            (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) throw Unknown();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > MaximumRecordBytes) throw Unknown();
        byte[] bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw Unknown();
        ct.ThrowIfCancellationRequested();
        T value = JsonSerializer.Deserialize<T>(bytes, Json) ?? throw Unknown();
        return (value, Digest(bytes));
    }

    // Create a private same-directory stage and publish without replacing any previous record.
    // Flush(true) protects the contents; this does not assert directory persistence on sudden power loss.
    private static string Publish<T>(string path, T record, CancellationToken ct)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(record, Json);
        if (bytes.Length is <= 0 or > MaximumRecordBytes) throw Unknown();
        string temp = Path.Combine(Path.GetDirectoryName(path)!, "." + Guid.NewGuid().ToString("N") + ".tmp");
        bool ownedTemp = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownedTemp = true;
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: false);
            ownedTemp = false;
            return Digest(bytes);
        }
        finally
        {
            if (ownedTemp)
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string RootDigest(string root) => Digest(Encoding.UTF8.GetBytes(
        OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root));
    private static StringComparison PathComparer => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);
    private static bool IsLibraryId(string? value) => Guid.TryParseExact(value, "N", out Guid id) && id != Guid.Empty;
    private static string PreparedPath(string journal, Guid id) => Path.Combine(journal, id.ToString("N") + PreparedSuffix);
    private static string CompletedPath(string journal, Guid id) => Path.Combine(journal, id.ToString("N") + CompletedSuffix);
    private static string StagingLeaf(Guid id) => ".parux-portable-" + id.ToString("N") + ".partial";
    private static string InstalledLeaf(Guid id) => "game-" + id.ToString("N");
    private static InvalidDataException Unknown() => new("Portable install intent is missing, changed, or cannot be safely verified.");
}
