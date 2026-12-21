using Microsoft.Data.Sqlite;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal sealed record WorkspacePinRegistration(string Id, string Folder, string AddedUtc);

public sealed partial class RagStore
{
    // The production Core uses a singleton RagStore. Update only on committed source
    // configuration changes under Gate, not on document/index writes.
    private long _enabledDocumentSourceGeneration;
    private sealed record EnabledRegistration(string Id, string Folder, string AddedUtc);

    internal T? WithEnabledDocumentSources<T>(Func<IReadOnlyList<string>, T> search, CancellationToken ct) where T : class
        => WithEnabledRegistrations(rows => search(rows.Select(source => source.Id).ToArray()), ct);

    internal T? WithEnabledDocumentPinBatch<T>(Func<IReadOnlyList<WorkspacePinRegistration>, Func<bool>, T?> read, CancellationToken ct)
        where T : class => WithEnabledRegistrations((rows, isCurrent) => read(rows.Select(
            source => new WorkspacePinRegistration(source.Id, source.Folder, source.AddedUtc)).ToArray(), isCurrent), ct);

    internal IReadOnlyList<Knowledge.KnowledgeHit>? WithEnabledDocumentSearch(
        Func<IReadOnlyList<string>, IReadOnlyList<Knowledge.KnowledgeHit>> search, CancellationToken ct, IReadOnlySet<string>? selected = null)
        => WithEnabledDocumentSearch((ids, _) => search(ids), ct, selected);

    internal IReadOnlyList<Knowledge.KnowledgeHit>? WithEnabledDocumentSearch(
        Func<IReadOnlyList<string>, IReadOnlyDictionary<string, string>, IReadOnlyList<Knowledge.KnowledgeHit>> search,
        CancellationToken ct, IReadOnlySet<string>? selected = null)
        => WithEnabledRegistrations(rows =>
        {
            var eligible = selected is null ? rows : rows.Where(row => selected.Contains(row.Id)).ToArray();
            var roots = eligible.ToDictionary(source => source.Id, source => source.Folder, StringComparer.Ordinal);
            var hits = search(eligible.Select(source => source.Id).ToArray(), roots);
            foreach (var hit in hits)
            {
                ct.ThrowIfCancellationRequested();
                if (hit.IndexedSourceId is not { } id || !roots.TryGetValue(id, out string? folder)
                    || !IsDocumentProjectionInside(folder, hit.FilePath)) return null;
            }
            return hits;
        }, ct);

    // Registration-root validation is lexical; it never opens or resolves links in the source.
    internal static bool IsDocumentProjectionInside(string folder, string path)
    {
        if (!Path.IsPathFullyQualified(folder) || !Path.IsPathFullyQualified(path)) return false;
        string relative = Path.GetRelativePath(folder, path);
        return relative is not ("." or "..") && !Path.IsPathRooted(relative)
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
    }

    private T? WithEnabledRegistrations<T>(Func<EnabledRegistration[], T?> search, CancellationToken ct) where T : class
        => WithEnabledRegistrations((rows, _) => search(rows), ct);

    private T? WithEnabledRegistrations<T>(Func<EnabledRegistration[], Func<bool>, T?> search,
        CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        EnabledRegistration[] before;
        long generation;
        lock (Gate)
        {
            generation = _enabledDocumentSourceGeneration;
            before = ReadEnabledRegistrations(ct);
        }

        bool StillCurrent()
        {
            ct.ThrowIfCancellationRequested();
            lock (Gate) return generation == _enabledDocumentSourceGeneration;
        }

        // Do not hold the registry lock/connection across indexing or inference.
        T? result = search(before, StillCurrent);
        ct.ThrowIfCancellationRequested();
        lock (Gate)
        {
            if (generation != _enabledDocumentSourceGeneration) return null;
            var after = ReadEnabledRegistrations(ct);
            ct.ThrowIfCancellationRequested();
            return before.SequenceEqual(after) ? result : null;
        }
    }

    private EnabledRegistration[] ReadEnabledRegistrations(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, folder_path, added_utc FROM rag_sources WHERE enabled <> 0 ORDER BY id COLLATE BINARY;";
        using var reader = command.ExecuteReader();
        var rows = new List<EnabledRegistration>();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }
        ct.ThrowIfCancellationRequested();
        return rows.ToArray();
    }

    // Folder maintenance also applies to an explicitly disabled search source. Hold
    // the registry gate across the short admission callback, not the indexing job.
    internal T? WithIndexFolderRegistration<T>(string sourceId,
        Func<string, string, long, T?> admit, CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        lock (Gate)
        {
            string folder;
            string registration;
            using (var connection = Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT folder_path, added_utc FROM rag_sources WHERE id = $id COLLATE BINARY;";
                command.Parameters.AddWithValue("$id", sourceId);
                using var reader = command.ExecuteReader();
                if (!reader.Read() || reader.IsDBNull(0) || reader.IsDBNull(1)) return null;
                folder = reader.GetString(0);
                if (!Path.IsPathFullyQualified(folder) || !DateTime.TryParseExact(reader.GetString(1), "O", System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind, out DateTime addedUtc)
                    || ReviewedDocumentSearchScope.Fingerprint(sourceId, folder, addedUtc) is not { } exact
                    || reader.Read()) return null;
                registration = exact;
            }
            ct.ThrowIfCancellationRequested();
            return admit(folder, registration, _indexSourceResetGeneration);
        }
    }

    /// <summary>
    /// Read one exact enabled registration without holding a SQLite transaction or the store gate
    /// during the search. Recheck on the same connection so even a disable/re-enable or
    /// remove/recreate committed by another connection cannot masquerade as an unchanged row.
    /// </summary>
    internal T? WithReviewedDocumentSource<T>(string sourceId, string fingerprint,
        Func<string, T?> search, CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        if (!ReviewedDocumentSearchScope.IsCanonicalFingerprint(fingerprint)) return null;
        return WithExactDocumentSource(sourceId, fingerprint, search, ct);
    }

    internal T? WithExactDocumentSource<T>(string sourceId, Func<string, T?> search, CancellationToken ct)
        where T : class => WithExactDocumentSource(sourceId, null, search, ct);

    private T? WithExactDocumentSource<T>(string sourceId, string? fingerprint,
        Func<string, T?> search, CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        using var connection = Open();
        long ReadVersion()
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA data_version;";
            return (long)command.ExecuteScalar()!;
        }
        EnabledRegistration? ReadRegistration()
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT folder_path, added_utc FROM rag_sources WHERE id = $id AND enabled <> 0;";
            command.Parameters.AddWithValue("$id", sourceId);
            using var reader = command.ExecuteReader();
            if (!reader.Read() || reader.IsDBNull(0) || reader.IsDBNull(1)) return null;
            var registration = new EnabledRegistration(sourceId, reader.GetString(0), reader.GetString(1));
            return reader.Read() ? null : registration;
        }

        long version = ReadVersion();
        EnabledRegistration? before = ReadRegistration();
        ct.ThrowIfCancellationRequested();
        if (before is null || ReadVersion() != version) return null;
        if (fingerprint is not null &&
            (!DateTime.TryParseExact(before.AddedUtc, "O", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out DateTime addedUtc) ||
            ReviewedDocumentSearchScope.Fingerprint(sourceId, before.Folder, addedUtc) != fingerprint))
            return null;

        T? result = search(before.Folder);
        ct.ThrowIfCancellationRequested();
        return result is not null && ReadVersion() == version && ReadRegistration() == before && ReadVersion() == version
            ? result : null;
    }
}
