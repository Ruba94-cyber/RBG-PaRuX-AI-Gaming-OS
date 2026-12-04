namespace PaRuX.Server.ContextGraph;

public sealed partial class SemanticIndexV2Service
{
    internal ContextGraphStore.FreshRepoPublication? TryPublishReservedFreshGraph(BackupService backups,
        FreshIntent expected, RepoIndexStageEvidence.PreparedRepoProjection prepared, CancellationToken ct) =>
        FreshGraphAdmission.Run(this, backups, expected, prepared, ct);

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

        internal bool IsForStateDirectory(string directory) => _active && string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)),
            Path.TrimEndingDirectorySeparator(_stateDirectory),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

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
                if (persisted == null || persisted.PublicationId != expected.PublicationId ||
                    persisted.SnapshotSha256 != expected.SnapshotSha256 ||
                    persisted.ManifestSha256 != expected.ManifestSha256 ||
                    !persisted.Manifest.SequenceEqual(expected.Manifest) ||
                    prepared.Evidence.RepositoryRoot != persisted.Registration.Root ||
                    prepared.Evidence.SnapshotSha256 != persisted.SnapshotSha256 ||
                    !SourcesMatch(persisted.Manifest, prepared.Sources))
                    return null;

                ct.ThrowIfCancellationRequested();
                var admission = new FreshGraphAdmission(semantic._databaseDirectory, persisted.PublicationId, prepared);
                try { return backups.TryPublishReservedFreshGraph(admission, ct); }
                finally { admission._active = false; }
            }
        }

        private static bool SourcesMatch(IReadOnlyList<FreshManifestEntry> manifest,
            IReadOnlyList<RepoIndexStageEvidence.SourceFile> sources)
        {
            if (manifest.Count != sources.Count) return false;
            foreach (var (entry, source) in manifest.Zip(sources.OrderBy(x => x.RelativePath, StringComparer.Ordinal)))
            {
                if (entry.RelativePath != source.RelativePath || entry.LengthBytes != source.LengthBytes ||
                    !string.Equals(entry.Sha256, source.Sha256, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }
    }
}
