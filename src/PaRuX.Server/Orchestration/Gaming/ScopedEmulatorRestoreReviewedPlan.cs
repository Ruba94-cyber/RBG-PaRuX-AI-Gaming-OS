using System.Security.Cryptography;
using System.Text;

namespace PaRuX.Server.Orchestration.Gaming;

/// <summary>
/// Immutable, versioned proof of exactly what an emulator restore review showed.
/// Input must come from independently verified archive and destination snapshots.
/// This is neither authorization to write nor a filesystem lease/transaction: a
/// future writer must rebuild it under its own write-admission guard and handle
/// races and rollback independently. This class never reads or writes file contents.
/// </summary>
internal sealed class ScopedEmulatorRestoreReviewedPlan
{
    internal const int MaxFiles = 512;
    internal const long MaxBytes = 512L * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // Missing is null; an empty file has a real digest and zero length.
    internal sealed record Content(long Bytes, string Sha256);
    internal sealed record FileChange(string Name, Content? Before, Content After);

    public string GameId { get; }
    public string ArchiveId { get; }
    public string ArchiveSha256 { get; }
    public string Destination { get; }
    public IReadOnlyList<FileChange> Files { get; }
    public string Fingerprint { get; }

    private ScopedEmulatorRestoreReviewedPlan(string gameId, string archiveId, string archiveSha256,
        string destination, FileChange[] files)
    {
        GameId = gameId;
        ArchiveId = archiveId;
        ArchiveSha256 = archiveSha256;
        Destination = destination;
        Files = Array.AsReadOnly(files);
        using var storage = new MemoryStream();
        using (var writer = new BinaryWriter(storage, StrictUtf8, leaveOpen: true))
        {
            writer.Write("PaRuX:scoped-emulator-restore-review:v1");
            writer.Write(GameId);
            writer.Write(ArchiveId);
            writer.Write(ArchiveSha256);
            writer.Write(Destination);
            writer.Write(files.Length);
            foreach (var entry in files)
            {
                writer.Write(entry.Name);
                writer.Write(entry.Before is not null);
                if (entry.Before is { } before) WriteContent(writer, before);
                WriteContent(writer, entry.After);
            }
        }
        Fingerprint = Convert.ToHexString(SHA256.HashData(storage.GetBuffer().AsSpan(0, checked((int)storage.Length))))
            .ToLowerInvariant();
    }

    public static ScopedEmulatorRestoreReviewedPlan Build(string gameId, string archiveId, string archiveSha256,
        string admittedDestination, IEnumerable<FileChange> files)
    {
        if (!CanonicalId(gameId) || !CanonicalId(archiveId) || !IsSha(archiveSha256))
            throw new InvalidDataException("The game or archive identity is invalid.");
        if (admittedDestination is not { Length: > 0 and <= 1024 } || admittedDestination.Any(char.IsControl) ||
            !Path.IsPathFullyQualified(admittedDestination) ||
            !string.Equals(admittedDestination, Path.TrimEndingDirectorySeparator(Path.GetFullPath(admittedDestination)),
                StringComparison.Ordinal) ||
            string.Equals(admittedDestination, Path.GetPathRoot(admittedDestination), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("An exact canonical selected destination is required.");
        ArgumentNullException.ThrowIfNull(files);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var captured = new List<FileChange>();
        long beforeTotal = 0;
        long afterTotal = 0;
        foreach (var entry in files)
        {
            if (captured.Count == MaxFiles)
                throw new InvalidDataException("The reviewed file count exceeds its safe limit.");
            if (entry is null || !GameSaveBackupService.TryResolveInside(admittedDestination, entry.Name, out _) ||
                !names.Add(entry.Name))
                throw new InvalidDataException("The plan contains an unsafe or duplicate destination name.");
            Content? before = entry.Before is null ? null : Normalize(entry.Before, ref beforeTotal);
            Content after = Normalize(entry.After, ref afterTotal);
            captured.Add(new(entry.Name, before, after));
        }
        if (captured.Count == 0) throw new InvalidDataException("The plan contains no files.");
        // A regular file cannot also be a parent of another regular file.
        foreach (var entry in captured)
            for (int end = entry.Name.IndexOf('/'); end >= 0; end = entry.Name.IndexOf('/', end + 1))
                if (names.Contains(entry.Name[..end]))
                    throw new InvalidDataException("The plan contains a file and directory collision.");

        return new(gameId, archiveId, archiveSha256.ToLowerInvariant(), admittedDestination,
            captured.OrderBy(entry => entry.Name, StringComparer.Ordinal).ToArray());
    }

    /// <summary>Compare a newly built plan against the digest from the explicit owner review.</summary>
    public bool MatchesReview(string? reviewedFingerprint) =>
        IsSha(reviewedFingerprint) &&
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(Fingerprint), Convert.FromHexString(reviewedFingerprint!));

    private static Content Normalize(Content? value, ref long total)
    {
        if (value is null || value.Bytes < 0 || value.Bytes > MaxBytes - total || !IsSha(value.Sha256))
            throw new InvalidDataException("The reviewed file length or digest is invalid or exceeds the safe limit.");
        total += value.Bytes;
        return new(value.Bytes, value.Sha256.ToLowerInvariant());
    }

    private static bool CanonicalId(string? value) =>
        value is { Length: 32 } && value.All(c => c is >= 'a' and <= 'f' or >= '0' and <= '9');

    private static bool IsSha(string? value) =>
        value is { Length: 64 } && value.All(c => c is >= 'a' and <= 'f' or >= 'A' and <= 'F' or >= '0' and <= '9');

    private static void WriteContent(BinaryWriter writer, Content content)
    {
        writer.Write(content.Bytes);
        writer.Write(content.Sha256);
    }
}
