using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>Exact, read-only managed split-set admission. Not a runtime handoff: the consumer
/// must keep leases through its verified native file-open boundary to rely on this observation.</summary>
internal sealed class ManagedSplitSetAdmission : IDisposable
{
    private const int MaximumInspectedDirectoryEntries = 4096;
    private const int MaximumParts = 120; // Same maximum as reviewed publisher GGUF inventory.
    private const FileAttributes Unavailable = FileAttributes.ReparsePoint | FileAttributes.Offline
        | (FileAttributes)0x00040000 | (FileAttributes)0x00400000;
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private sealed record Pin(string FileName, string RepoId, string Revision, string RepoPath,
        string PinnedUrl, string Sha256, long Size, DateTime Stamp);
    private readonly record struct Snapshot(string State, Pin[]? Pins = null);

    private readonly string _directory;
    private readonly string _entryFile;
    private readonly Pin[] _pins;
    private readonly int _directoryEntryLimit;
    private readonly List<(string Path, FileStream Stream, Pin Pin)> _leases = [];
    private bool _disposed;

    private ManagedSplitSetAdmission(string directory, string entryFile, Pin[] pins, int directoryEntryLimit)
    {
        _directory = directory;
        _entryFile = entryFile;
        _pins = pins;
        _directoryEntryLimit = directoryEntryLimit;
    }

    internal sealed record Result(string State, ManagedSplitSetAdmission? Admission = null);

    internal static Task<Result> OpenAsync(string managedDirectory, string modelPath, CancellationToken ct,
        int directoryEntryLimit = MaximumInspectedDirectoryEntries) =>
        OpenAsync(managedDirectory, modelPath, ct, long.MaxValue, directoryEntryLimit);

    internal static async Task<Result> OpenAsync(string managedDirectory, string modelPath, CancellationToken ct,
        long maximumAggregateBytes, int directoryEntryLimit = MaximumInspectedDirectoryEntries,
        Func<ManagedSplitSetAdmission, bool>? beforeHash = null)
    {
        ct.ThrowIfCancellationRequested();
        if (directoryEntryLimit is < 1 or > MaximumInspectedDirectoryEntries) return new("ownership_unavailable");
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(managedDirectory));
        string path = Path.GetFullPath(modelPath);
        if (!string.Equals(Path.GetDirectoryName(path), directory, PathComparison)
            || !GgufFileNaming.TryParseSplitPart(Path.GetFileName(path), out _))
            return new("not_applicable");

        var snapshot = Observe(directory, Path.GetFileName(path), directoryEntryLimit);
        if (snapshot.Pins is not { } pins) return new(snapshot.State);
        foreach (Pin pin in pins)
        {
            if (pin.Size > maximumAggregateBytes) return new("managed_split_unverified");
            maximumAggregateBytes -= pin.Size;
        }

        ManagedSplitSetAdmission? admission = new(directory, Path.GetFileName(path), pins, directoryEntryLimit);
        try
        {
            // Open every shard before hashing any one of them. No already-verified shard is
            // released while later shards are read or while exact ownership is rechecked.
            foreach (var pin in pins)
            {
                ct.ThrowIfCancellationRequested();
                string expectedPath = Path.Combine(directory, pin.FileName);
                FileAttributes attributes = File.GetAttributes(expectedPath);
                if ((attributes & (Unavailable | FileAttributes.Directory)) != 0)
                    return new("managed_split_unverified");
                var stream = new FileStream(expectedPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                admission._leases.Add((expectedPath, stream, pin));
                if (stream.Length != pin.Size || File.GetLastWriteTimeUtc(stream.SafeFileHandle) != pin.Stamp)
                    return new("managed_split_unverified");
            }

            if (beforeHash is not null && !beforeHash(admission)) return new("managed_split_unverified");
            foreach (var lease in admission._leases)
            {
                var digest = await SHA256.HashDataAsync(lease.Stream, ct).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(digest, Convert.FromHexString(lease.Pin.Sha256)))
                    return new("managed_split_unverified");
            }
            if (!admission.RequireCurrent(ct)) return new("managed_split_unverified");
            var transferred = admission;
            admission = null;
            return new("verified", transferred);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return new("managed_split_unverified"); }
        finally { admission?.Dispose(); }
    }

    /// <summary>Rechecks exact ownership/set and currently named bytes under the open leases. It
    /// must not be used as a claim of current verification after the admission is disposed.</summary>
    internal bool RequireCurrent(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_disposed || (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
            || Observe(_directory, _entryFile, _directoryEntryLimit).Pins is not { } current || !_pins.SequenceEqual(current))
            return false;
        try
        {
            foreach (var (path, stream, pin) in _leases)
            {
                ct.ThrowIfCancellationRequested();
                var info = new FileInfo(path);
                if (!info.Exists || (info.Attributes & Unavailable) != 0 || info.Length != pin.Size
                    || info.LastWriteTimeUtc != pin.Stamp || stream.Length != pin.Size
                    || File.GetLastWriteTimeUtc(stream.SafeFileHandle) != pin.Stamp)
                    return false;
                if (OperatingSystem.IsLinux())
                {
                    string fd = "/proc/self/fd/" + stream.SafeFileHandle.DangerousGetHandle().ToInt64()
                        .ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (!string.Equals(new FileInfo(fd).LinkTarget, path, StringComparison.Ordinal)) return false;
                }
            }
            // Windows FileShare.Read prohibits ordinary writes and deletes through the held handles.
            // Native loader sharing compatibility remains a separate unverified boundary.
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return false; }
    }

    internal sealed record ReviewPart(string FileName, string PublisherPath, string Sha256, long Size, DateTime WriteUtc);
    internal sealed record ReviewSnapshot(string RepoId, string Revision, string License, ReviewPart[] Parts)
    {
        internal string Fingerprint() => Convert.ToHexStringLower(SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(this)));
    }

    // Shared projection for advisory inventory and the hashed held observation.
    // Extra per-shard provenance is never sent to Desktop.
    internal static ReviewSnapshot? CaptureRecordedUpdateReview(
        IReadOnlyList<ManagedProjectorAdvisory.Observation> observed)
    {
        if (observed.Count is < 2 or > MaximumParts || observed.Any(row => !row.CurrentOrdinaryFile)) return null;
        return CaptureHistoricalRoster(observed.Select(row => (row.Name, row.Record)).ToArray());
    }

    private static ReviewSnapshot? CaptureHistoricalRoster(IReadOnlyList<(string Name, ModelDownloadProvenance? Record)> observed)
    {
        if (observed.Count is < 2 or > MaximumParts) return null;
        string? repo = null, revision = null, license = null, folder = null, stem = null;
        var parts = new ReviewPart[observed.Count];
        for (int i = 0; i < parts.Length; ++i)
        {
            var item = observed[i];
            if (item.Record is not { } saved
                || !ModelDownloadProvenanceManifestStore.IsSafeFileName(item.Name)
                || !GgufFileNaming.TryParseSplitPart(item.Name, out var shard)
                || shard.Index != i + 1 || shard.Total != parts.Length
                || saved.LicenseMetadataStatus != ModelLicenseMetadataStatus.Declared
                || saved.PublisherDeclaredLicense is not { } declared
                || !ModelLicenseReviewRules.IsConservativePermissiveSpdx(declared)
                || !ModelDiscoveryIdentity.IsSafeRepoId(saved.RepoId)
                || ModelRevisionIdentity.Normalize(saved.Revision) is not { } pinRevision || pinRevision != saved.Revision
                || !CandidateUtilityReviewedPublisherPin.IsCanonical(saved.ExpectedSha256, saved.SizeBytes)
                || saved.ExpectedSha256 != saved.ComputedSha256 || saved.IntegrityStatus != "verified"
                || saved.RepoFilePath is not { } path || !ModelDiscoveryIdentity.IsSafeRepoFilePath(path)
                || path[(path.LastIndexOf('/') + 1)..] != item.Name
                || saved.FileLastWriteUtc.Kind != DateTimeKind.Utc || saved.FileLastWriteUtc == default
                || saved.PinnedSourceUrl != ModelDiscoveryIdentity.PinnedUrl(saved.RepoId, pinRevision, path))
                return null;
            string directory = path[..Math.Max(0, path.LastIndexOf('/'))];
            if (i == 0) (repo, revision, license, folder, stem) = (saved.RepoId, pinRevision, declared, directory, shard.SetKey);
            else if (repo != saved.RepoId || revision != pinRevision || license != declared
                || folder != directory || stem != shard.SetKey)
                return null;
            parts[i] = new(item.Name, path, saved.ExpectedSha256!, saved.SizeBytes, saved.FileLastWriteUtc);
        }
        return new(repo!, revision!, license!, parts);
    }

    internal static IReadOnlyList<ManagedModelInfo> ObserveMissingRecordedUpdateSets(
        string managedDirectory, IReadOnlyList<GgufSplitSetGrouper.SetGroup> groups)
    {
        const int maximumSummaries = 30;
        var result = new List<ManagedModelInfo>();
        if (groups.All(group => group.Complete || group.ConflictingPaths.Count != 0)) return result;
        try
        {
            for (DirectoryInfo? ancestor = new(managedDirectory); ancestor is not null; ancestor = ancestor.Parent)
            {
                var attributes = File.GetAttributes(ancestor.FullName);
                if ((attributes & Unavailable) != 0 || (attributes & FileAttributes.Directory) == 0) return [];
            }
            var directoryNames = Directory.EnumerateFileSystemEntries(managedDirectory)
                .Take(MaximumInspectedDirectoryEntries + 1).Select(Path.GetFileName).OfType<string>().ToArray();
            if (directoryNames.Length > MaximumInspectedDirectoryEntries
                || ModelDownloadProvenanceManifestStore.ReadForSplitAdmission(managedDirectory) is not { } manifest)
                return [];
            static string SplitFamily(string name) =>
                GgufFileNaming.TryParseSplitPart(name.ToLowerInvariant(), out var part) ? part.SetKey : string.Empty;
            var observed = directoryNames.ToLookup(SplitFamily, StringComparer.OrdinalIgnoreCase);
            var observedByName = directoryNames.ToLookup(name => name, StringComparer.OrdinalIgnoreCase);
            var recorded = manifest.Entries.ToLookup(row => SplitFamily(row.Key), StringComparer.OrdinalIgnoreCase);
            foreach (var group in groups)
            {
                if (group.PartCount is < 2 or > MaximumParts || group.SetName.Length > 200
                    || group.MissingPartIndexes.Count is 0
                    || group.Parts.Count == 0 || group.ConflictingPaths.Count != 0
                    || group.Parts.Count + group.MissingPartIndexes.Count != group.PartCount) continue;
                string[] expected = Enumerable.Range(1, group.PartCount).Select(index =>
                    FormattableString.Invariant($"{group.SetName}-{index:D5}-of-{group.PartCount:D5}{Path.GetExtension(group.Parts[0].Path)}"))
                    .ToArray();
                var present = group.Parts.Select(row => row.Path).ToHashSet(StringComparer.Ordinal);
                if (!present.SetEquals(observed[group.SetName]) || observed[group.SetName].Count() != present.Count
                    || !present.IsSubsetOf(expected)
                    || !Path.GetExtension(group.Parts[0].Path).Equals(".gguf", StringComparison.OrdinalIgnoreCase)) continue;
                if (expected.Any(name => present.Contains(name)
                        ? observedByName[name].Count() != 1
                        : observedByName[name].Any())) continue;
                var records = recorded[group.SetName].ToDictionary(row => row.Key, row => row.Value, StringComparer.Ordinal);
                if (records.Count != expected.Length || !expected.All(records.ContainsKey)
                    || CaptureHistoricalRoster(expected.Select(name => (name, (ModelDownloadProvenance?)records[name])).ToArray())
                        is not { } roster) continue;

                bool CheckExactPart(ReviewPart part)
                {
                    bool shouldExist = present.Contains(part.FileName);
                    string file = Path.Combine(managedDirectory, part.FileName);
                    try
                    {
                        var attributes = File.GetAttributes(file);
                        if (!shouldExist || (attributes & (Unavailable | FileAttributes.Directory | FileAttributes.Device)) != 0)
                            return false;
                        var info = new FileInfo(file);
                        return info.Length == part.Size && info.LastWriteTimeUtc == part.WriteUtc;
                    }
                    // Directory missing, permissions uncertainty and other errors are
                    // not evidence that a specific shard is missing from this set.
                    catch (FileNotFoundException) { return !shouldExist; }
                }

                if (!roster.Parts.All(CheckExactPart)) continue;
                result.Add(new ManagedModelInfo
                {
                    MissingSplitUpdateReview = new(group.SetName, group.PartCount, expected.Length - present.Count)
                });
                if (result.Count == maximumSummaries) break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return []; }
        return result;
    }

    internal ReviewSnapshot? CaptureUpdateReview(CancellationToken ct)
    {
        if (!RequireCurrent(ct)
            || ModelDownloadProvenanceManifestStore.ReadForSplitAdmission(_directory) is not { } manifest)
            return null;
        var rows = new ManagedProjectorAdvisory.Observation[_pins.Length];
        for (int i = 0; i < _pins.Length; ++i)
        {
            ct.ThrowIfCancellationRequested();
            Pin pin = _pins[i];
            if (!manifest.Entries.TryGetValue(pin.FileName, out var saved)
                || saved.RepoId != pin.RepoId || saved.Revision != pin.Revision || saved.RepoFilePath != pin.RepoPath
                || saved.PinnedSourceUrl != pin.PinnedUrl || saved.ExpectedSha256 != pin.Sha256
                || saved.SizeBytes != pin.Size || saved.FileLastWriteUtc != pin.Stamp)
                return null;
            rows[i] = new(pin.FileName, saved, true);
        }
        return CaptureRecordedUpdateReview(rows);
    }

    private static Snapshot Observe(string directory, string entry, int directoryEntryLimit)
    {
        try
        {
            for (DirectoryInfo? ancestor = new(directory); ancestor is not null; ancestor = ancestor.Parent)
            {
                var attributes = File.GetAttributes(ancestor.FullName);
                if ((attributes & Unavailable) != 0 || (attributes & FileAttributes.Directory) == 0)
                    return new("ownership_unavailable");
            }
            if (!GgufFileNaming.TryParseSplitPart(entry, out var selected)) return new("not_applicable");
            var manifest = ModelDownloadProvenanceManifestStore.ReadForSplitAdmission(directory);
            if (manifest is null) return new("ownership_unavailable");

            bool IsMember(string name) => GgufFileNaming.TryParseSplitPart(name, out var part)
                && string.Equals(selected.SetKey, part.SetKey, StringComparison.OrdinalIgnoreCase);
            // A partly known or mixed set cannot silently devolve into a user-managed one.
            if (!manifest.Entries.Any(pair => IsMember(pair.Key) && pair.Value.IntegrityStatus == "verified"))
                return new("legacy_untracked");
            if (selected.Index != 1 || selected.Total is < 2 or > MaximumParts)
                return new("managed_split_unverified");

            string extension = Path.GetExtension(entry);
            if (!extension.Equals(".gguf", StringComparison.OrdinalIgnoreCase)) return new("managed_split_unverified");
            string Name(int index) => FormattableString.Invariant($"{selected.SetKey}-{index:D5}-of-{selected.Total:D5}{extension}");
            if (!string.Equals(entry, Name(1), StringComparison.Ordinal))
                return new("managed_split_unverified");
            // Bound the full directory scan, including unrelated entries. Taking only
            // matching shards would still enumerate an unbounded directory when few match.
            var inspected = Directory.EnumerateFileSystemEntries(directory).Take(directoryEntryLimit + 1)
                .Select(Path.GetFileName).ToArray();
            if (inspected.Length > directoryEntryLimit) return new("managed_split_unverified");
            var onDisk = inspected.OfType<string>().Where(IsMember).Take(MaximumParts + 1).ToArray();
            if (onDisk.Length != selected.Total || !Enumerable.Range(1, selected.Total)
                .Select(Name).ToHashSet(StringComparer.Ordinal).SetEquals(onDisk))
                return new("managed_split_unverified");

            var pins = new Pin[selected.Total];
            string? sourceDirectory = null;
            for (int i = 0; i < pins.Length; i++)
            {
                string name = Name(i + 1);
                if (!manifest.Entries.TryGetValue(name, out var row) || row.IntegrityStatus != "verified"
                    || !CandidateUtilityReviewedPublisherPin.IsCanonical(row.ExpectedSha256, row.SizeBytes)
                    || row.ExpectedSha256 != row.ComputedSha256 || row.Revision is null
                    || ModelRevisionIdentity.Normalize(row.Revision) != row.Revision
                    || row.RepoFilePath is not { } repoPath || row.PinnedSourceUrl is not { } url
                    || repoPath.Split('/')[^1] != name)
                    return new("managed_split_unverified");
                string folder = repoPath[..^name.Length];
                if (i == 0) sourceDirectory = folder;
                else if (row.RepoId != pins[0].RepoId || row.Revision != pins[0].Revision || folder != sourceDirectory)
                    return new("managed_split_unverified");
                pins[i] = new(name, row.RepoId, row.Revision, repoPath, url, row.ExpectedSha256!, row.SizeBytes,
                    row.FileLastWriteUtc);
            }
            return new("managed", pins);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return new("ownership_unavailable"); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var lease in _leases) lease.Stream.Dispose();
        _leases.Clear();
    }
}
