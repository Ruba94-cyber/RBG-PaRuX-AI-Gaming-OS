using Microsoft.Data.Sqlite;

namespace PaRuX.Server.ContextGraph;

public sealed partial class SemanticIndexV2Service
{
    internal ContextGraphStore.FreshRepoPublication? TryPublishReservedFreshGraph(BackupService backups,
        FreshIntent expected, RepoIndexStageEvidence.PreparedRepoProjection prepared, CancellationToken ct) =>
        FreshGraphAdmission.Run(this, backups, expected, prepared, ct);

    internal bool TryFinalizeReservedFreshManifest(BackupService backups, FreshIntent expected,
        RepoIndexStageEvidence.PreparedRepoProjection prepared, CancellationToken ct) =>
        FreshFinalizationAdmission.Run(this, backups, expected, prepared, ct);

    internal sealed class FreshFinalizationAdmission
    {
        private readonly SemanticIndexV2Service _service;
        private readonly SqliteConnection _db;
        private readonly SqliteTransaction _tx;
        private readonly FreshIntent _persisted;
        internal RepoIndexStageEvidence.PreparedRepoProjection Prepared { get; }
        internal string PublicationId => _persisted.PublicationId;
        private bool _active = true;

        private FreshFinalizationAdmission(SemanticIndexV2Service service, SqliteConnection db, SqliteTransaction tx,
            FreshIntent persisted, RepoIndexStageEvidence.PreparedRepoProjection prepared)
        {
            _service = service;
            _db = db;
            _tx = tx;
            _persisted = persisted;
            Prepared = prepared;
        }

        internal bool IsForStateDirectory(string directory) => _active &&
            SameFreshStateDirectory(directory, _service._databaseDirectory);

        internal void CommitVerifiedManifest(CancellationToken ct)
        {
            if (!_active) throw new InvalidOperationException("Fresh manifest admission is not active.");
            ct.ThrowIfCancellationRequested();
            _service.FinalizeFreshManifest(_db, _tx, _persisted, ct);
        }

        internal static bool Run(SemanticIndexV2Service semantic, BackupService backups,
            FreshIntent expected, RepoIndexStageEvidence.PreparedRepoProjection prepared, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(backups);
            ArgumentNullException.ThrowIfNull(expected);
            ArgumentNullException.ThrowIfNull(prepared);
            ct.ThrowIfCancellationRequested();
            using var alias = semantic.RetainScope(expected.Registration.Alias);
            lock (alias.Scope)
            lock (Gate)
            {
                // Existing Register/Unregister acquire alias -> semantic Gate -> graph.
                // Take semantic write admission here, before restore/graph, and retain it
                // until the verified graph callback commits. No graph->semantic wait.
                ct.ThrowIfCancellationRequested();
                using var db = semantic.Open();
                using var tx = db.BeginTransaction(deferred: false);
                using var schema = FreshCommand(db, tx, @"SELECT COUNT(*) FROM sqlite_master WHERE type='table'
AND name IN ('semantic_fresh_epochs','semantic_fresh_intents');");
                if (!Equals(schema.ExecuteScalar(), 2L) ||
                    ReadFreshRegistration(db, tx, expected.Registration.Alias) != expected.Registration)
                    return false;
                FreshIntent? persisted = ReadFreshIntent(db, tx, expected.Registration);
                if (!FreshIntentMatches(persisted, expected, prepared)) return false;

                var admission = new FreshFinalizationAdmission(semantic, db, tx, persisted!, prepared);
                try { return backups.TryFinalizeReservedFreshManifest(admission, ct); }
                finally { admission._active = false; }
            }
        }
    }

    private static bool SameFreshStateDirectory(string left, string right) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool FreshIntentMatches(FreshIntent? persisted, FreshIntent expected,
        RepoIndexStageEvidence.PreparedRepoProjection prepared)
    {
        if (persisted == null || persisted.PublicationId != expected.PublicationId ||
            persisted.SnapshotSha256 != expected.SnapshotSha256 ||
            persisted.ManifestSha256 != expected.ManifestSha256 ||
            !persisted.Manifest.SequenceEqual(expected.Manifest) ||
            prepared.Evidence.RepositoryRoot != persisted.Registration.Root ||
            prepared.Evidence.SnapshotSha256 != persisted.SnapshotSha256 ||
            persisted.Manifest.Count != prepared.Sources.Count)
            return false;

        foreach (var (entry, source) in persisted.Manifest.Zip(prepared.Sources.OrderBy(x => x.RelativePath, StringComparer.Ordinal)))
        {
            if (entry.RelativePath != source.RelativePath || entry.LengthBytes != source.LengthBytes ||
                !string.Equals(entry.Sha256, source.Sha256, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    // Unconstructible by other callers. Synchronous, single admission under this Core's
    // exact alias lease; no promise concerning another process or post-commit ownership.
    internal sealed class FreshGraphAdmission
    {
        private readonly string _stateDirectory;
        internal string PublicationId { get; }
        internal RepoIndexStageEvidence.PreparedRepoProjection Prepared { get; }
        private bool _active = true;

        private FreshGraphAdmission(string stateDirectory, string publicationId,
            RepoIndexStageEvidence.PreparedRepoProjection prepared)
        {
            _stateDirectory = stateDirectory;
            PublicationId = publicationId;
            Prepared = prepared;
        }

        internal bool IsForStateDirectory(string directory) => _active &&
            SameFreshStateDirectory(directory, _stateDirectory);

        internal static ContextGraphStore.FreshRepoPublication? Run(SemanticIndexV2Service semantic, BackupService backups,
            FreshIntent expected, RepoIndexStageEvidence.PreparedRepoProjection prepared, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(backups);
            ArgumentNullException.ThrowIfNull(expected);
            ArgumentNullException.ThrowIfNull(prepared);
            ct.ThrowIfCancellationRequested();
            using var alias = semantic.RetainScope(expected.Registration.Alias);
            lock (alias.Scope)
            {
                // Order: alias -> (short semantic Gate/read transaction) then, only
                // after that read releases Gate, alias -> backup exclusion -> graph gate.
                FreshIntent? persisted = semantic.InspectFreshIntent(expected.Registration, ct);
                if (!FreshIntentMatches(persisted, expected, prepared)) return null;

                ct.ThrowIfCancellationRequested();
                var admission = new FreshGraphAdmission(semantic._databaseDirectory, persisted!.PublicationId, prepared);
                try { return backups.TryPublishReservedFreshGraph(admission, ct); }
                finally { admission._active = false; }
            }
        }

    }
}
