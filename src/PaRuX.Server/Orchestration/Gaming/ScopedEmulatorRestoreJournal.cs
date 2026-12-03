using System.Security.Cryptography;
using System.Text.Json;
using Plan = PaRuX.Server.Orchestration.Gaming.ScopedEmulatorRestoreReviewedPlan;

namespace PaRuX.Server.Orchestration.Gaming;

/// <summary>
/// Internal checkpoint prerequisite for one reviewed emulator restore per trusted managed journal directory. This
/// journal never accesses the save directory, authorizes a write, or treats a checkpoint as a destination lease.
/// A future writer must hold exclusive admission, stage/verify backups and supply independent live observations.
/// </summary>
internal static class ScopedEmulatorRestoreJournal
{
    internal enum Phase { Prepared = 1, Applied, RollbackNeeded, RolledBack }
    internal enum DestinationState { Before, After, Both, MixedKnown, Conflict }
    internal sealed record Observation(string Name, Plan.Content? Actual);
    internal sealed record Checkpoint(Guid OperationId, Phase Stage, int Revision, string FileSha256,
        Plan Review, IReadOnlyList<Observation> Observed);

    private const int MaxRevisions = 4;
    private const int MaxJournalBytes = 2 * 1024 * 1024;
    private const string PublicationLeaseName = ".checkpoint-publication.lock";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        MaxDepth = 12,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true
    };

    private sealed record ReviewData(string GameId, string ArchiveId, string ArchiveSha256, string Destination,
        string Fingerprint, Plan.FileChange[] Files);
    private sealed record Record(int Version, Guid OperationId, int Revision, Phase Stage, string? PreviousSha256,
        ReviewData? Review, Observation[] Observed);

    internal static Checkpoint Prepare(string journalDirectory, Guid operationId, Plan review, string ownerReviewedFingerprint,
        IReadOnlyList<Observation> live, CancellationToken ct)
    {
        RequireOperation(operationId, ct);
        ArgumentNullException.ThrowIfNull(review);
        if (!review.MatchesReview(ownerReviewedFingerprint)) throw Changed();
        RequireScopedLimit(review);
        string root = ManagedJournalRoot(journalDirectory);
        RequireSeparateLocation(root, review.Destination);
        if (ReadCore(root, operationId, ct) is not null) throw Changed();
        Observation[] evidence = OrderObservations(review, live);
        if (ClassifyOrdered(review, evidence) is not (DestinationState.Before or DestinationState.Both))
            throw Changed();

        var record = new Record(1, operationId, 0, Phase.Prepared, null,
            new ReviewData(review.GameId, review.ArchiveId, review.ArchiveSha256, review.Destination,
                review.Fingerprint, review.Files.ToArray()), evidence);
        string hash = Publish(root, record, ct);
        return new(operationId, record.Stage, 0, hash, review, Array.AsReadOnly(evidence));
    }

    internal static Checkpoint? Read(string journalDirectory, Guid operationId, CancellationToken ct)
    {
        RequireOperation(operationId, ct);
        return ReadCore(ManagedJournalRoot(journalDirectory), operationId, ct);
    }

    internal static Checkpoint Advance(string journalDirectory, Guid operationId, string expectedCheckpointSha256,
        Phase next, IReadOnlyList<Observation> live, CancellationToken ct)
    {
        RequireOperation(operationId, ct);
        string root = ManagedJournalRoot(journalDirectory);
        Checkpoint? current = ReadCore(root, operationId, ct);
        if (current is null || current.Revision >= MaxRevisions - 1 ||
            !string.Equals(current.FileSha256, expectedCheckpointSha256, StringComparison.Ordinal))
            throw Changed();

        Observation[] evidence = OrderObservations(current.Review, live);
        if (!Allowed(current.Stage, next, ClassifyOrdered(current.Review, evidence))) throw Changed();
        var record = new Record(1, operationId, current.Revision + 1, next, current.FileSha256, null, evidence);
        string hash = Publish(root, record, ct);
        return new(operationId, next, record.Revision, hash, current.Review, Array.AsReadOnly(evidence));
    }

    // Called after a crash with fresh independently verified results, never to infer progress from a timestamp or path.
    internal static DestinationState Classify(Plan review, IReadOnlyList<Observation> live)
    {
        RequireScopedLimit(review);
        return ClassifyOrdered(review, OrderObservations(review, live));
    }

    private static DestinationState ClassifyOrdered(Plan review, Observation[] ordered)
    {
        bool allBefore = true, allAfter = true;
        for (int i = 0; i < review.Files.Count; i++)
        {
            bool before = review.Files[i].Before == ordered[i].Actual;
            bool after = review.Files[i].After == ordered[i].Actual;
            if (!before && !after) return DestinationState.Conflict;
            allBefore &= before;
            allAfter &= after;
        }
        if (allBefore && allAfter) return DestinationState.Both;
        if (allBefore) return DestinationState.Before;
        if (allAfter) return DestinationState.After;
        return DestinationState.MixedKnown;
    }

    private static bool Allowed(Phase previous, Phase next, DestinationState state) => (previous, next) switch
    {
        (Phase.Prepared, Phase.Applied) => state is DestinationState.After or DestinationState.Both,
        (Phase.Prepared or Phase.Applied, Phase.RollbackNeeded) => state is DestinationState.After or DestinationState.MixedKnown,
        (Phase.RollbackNeeded, Phase.RolledBack) => state is DestinationState.Before or DestinationState.Both,
        _ => false
    };

    private static Observation[] OrderObservations(Plan review, IReadOnlyList<Observation> live)
    {
        if (live is null || live.Count != review.Files.Count) throw Changed();
        var exact = new Dictionary<string, Observation>(StringComparer.Ordinal);
        foreach (Observation item in live)
        {
            if (exact.Count == review.Files.Count || item is null || item.Name is not { Length: > 0 and <= 512 } ||
                !exact.TryAdd(item.Name, item))
                throw Changed();
        }
        return review.Files.Select(change =>
        {
            if (!exact.TryGetValue(change.Name, out var observed)) throw Changed();
            if (observed.Actual is not { } actual) return observed;
            if (actual.Bytes < 0 || actual.Sha256 is not { Length: 64 } || !actual.Sha256.All(Uri.IsHexDigit))
                throw Changed();
            return observed with { Actual = new Plan.Content(actual.Bytes, actual.Sha256.ToLowerInvariant()) };
        }).ToArray();
    }

    private static Checkpoint? ReadCore(string root, Guid operationId, CancellationToken ct)
    {
        Checkpoint? current = null;
        bool gap = false;
        for (int revision = 0; revision < MaxRevisions; revision++)
        {
            ct.ThrowIfCancellationRequested();
            string file = RecordPath(root, revision);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(file); }
            catch (FileNotFoundException) { gap = true; continue; }
            if (gap || (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw Changed();

            byte[] bytes = ReadBounded(file, ct);
            Record record;
            try { record = JsonSerializer.Deserialize<Record>(bytes, Json) ?? throw Changed(); }
            catch (JsonException) { throw Changed(); }
            if (record.Version != 1 || record.OperationId != operationId || record.Revision != revision)
                throw Changed();

            Plan plan;
            Observation[] evidence;
            if (current is null)
            {
                if (revision != 0 || record is not { Stage: Phase.Prepared, PreviousSha256: null, Review: { } source }
                    || source.Files is null || source.Files.Length is < 1 or > GameSaveBackupService.ScopedReviewFiles)
                    throw Changed();
                plan = Plan.Build(source.GameId, source.ArchiveId, source.ArchiveSha256, source.Destination, source.Files);
                RequireScopedLimit(plan);
                RequireSeparateLocation(root, plan.Destination);
                if (!plan.MatchesReview(source.Fingerprint)) throw Changed();
                evidence = OrderObservations(plan, record.Observed);
                if (ClassifyOrdered(plan, evidence) is not (DestinationState.Before or DestinationState.Both))
                    throw Changed();
            }
            else
            {
                if (record.Review is not null ||
                    !string.Equals(record.PreviousSha256, current.FileSha256, StringComparison.Ordinal))
                    throw Changed();
                plan = current.Review;
                evidence = OrderObservations(plan, record.Observed);
                if (!Allowed(current.Stage, record.Stage, ClassifyOrdered(plan, evidence))) throw Changed();
            }
            current = new(operationId, record.Stage, revision, Digest(bytes), plan, Array.AsReadOnly(evidence));
        }
        ct.ThrowIfCancellationRequested();
        return current;
    }

    private static byte[] ReadBounded(string file, CancellationToken ct)
    {
        using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length is <= 0 or > MaxJournalBytes) throw Changed();
        byte[] bytes = new byte[checked((int)source.Length)];
        int offset = 0;
        while (offset < bytes.Length)
        {
            ct.ThrowIfCancellationRequested();
            int read = source.Read(bytes, offset, Math.Min(64 * 1024, bytes.Length - offset));
            if (read == 0) throw Changed();
            offset += read;
        }
        if (source.ReadByte() != -1) throw Changed();
        ct.ThrowIfCancellationRequested();
        return bytes;
    }

    private static string Publish(string root, Record record, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(record, Json);
        if (bytes.Length > MaxJournalBytes) throw Changed();
        string final = RecordPath(root, record.Revision);
        string temporary = Path.Combine(root, ".checkpoint-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var writer = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 64 * 1024, FileOptions.WriteThrough))
            {
                writer.Write(bytes);
                writer.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            // File.Move(overwrite: false) alone is not a reliable compare-and-publish across platforms.
            // Serialize cooperating publishers via a stable sidecar. Never delete it: two simultaneous
            // handles must not end up locking different files. This is not a game-save transaction lock.
            using var publicationLease = AcquirePublicationLease(root);
            ct.ThrowIfCancellationRequested();
            // The earlier read was outside the lease. Reject stale evidence even after acquiring it.
            Checkpoint? latest = ReadCore(root, record.OperationId, ct);
            if (latest is null ? record.Revision != 0
                : record.Revision != latest.Revision + 1 ||
                    !string.Equals(record.PreviousSha256, latest.FileSha256, StringComparison.Ordinal))
                throw Changed();
            try { File.Move(temporary, final, overwrite: false); }
            catch (IOException) when (File.Exists(final)) { throw Changed(); }
            return Digest(bytes);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static FileStream AcquirePublicationLease(string root)
    {
        string path = Path.Combine(root, PublicationLeaseName);
        try
        {
            try
            {
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw Changed();
            }
            catch (FileNotFoundException) { }
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            throw new InvalidDataException("Exclusive publication of the scoped restore checkpoint is unavailable.", ex);
        }
    }

    private static string RecordPath(string root, int revision) =>
        Path.Combine(root, "checkpoint-" + (char)('0' + revision) + ".json");

    private static string ManagedJournalRoot(string root)
    {
        if (!Path.IsPathFullyQualified(root) ||
            !string.Equals(root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.Ordinal) ||
            string.Equals(root, Path.GetPathRoot(root), StringComparison.OrdinalIgnoreCase) ||
            (File.GetAttributes(root) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw Changed();
        return root;
    }

    private static void RequireSeparateLocation(string journal, string destination)
    {
        if (string.Equals(journal, destination, StringComparison.OrdinalIgnoreCase) ||
            journal.StartsWith(destination + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            destination.StartsWith(journal + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw Changed();
    }

    private static void RequireScopedLimit(Plan plan)
    {
        if (plan.Files.Count > GameSaveBackupService.ScopedReviewFiles || plan.Files.Sum(file => file.Before?.Bytes ?? 0) > GameSaveBackupService.ScopedReviewBytes ||
            plan.Files.Sum(file => file.After.Bytes) > GameSaveBackupService.ScopedReviewBytes)
            throw Changed();
    }

    private static void RequireOperation(Guid operationId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (operationId == Guid.Empty) throw Changed();
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static InvalidDataException Changed() => new("The scoped restore checkpoint or observed destination changed.");
}
