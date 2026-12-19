using Microsoft.Data.Sqlite;
using PaRuX.Contracts;

namespace PaRuX.Server;

public sealed partial class RagStore
{
    // The production Core uses a singleton RagStore. Update only on committed source
    // configuration changes under Gate, not on document/index writes.
    private long _enabledDocumentSourceGeneration;
    private sealed record EnabledRegistration(string Id, string Folder, string AddedUtc);

    internal T? WithEnabledDocumentSources<T>(Func<IReadOnlyList<string>, T> search, CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        EnabledRegistration[] before;
        long generation;
        lock (Gate)
        {
            generation = _enabledDocumentSourceGeneration;
            before = ReadEnabledRegistrations(ct);
        }

        // Do not hold the registry lock/connection across inference. Pass only IDs;
        // registering another folder does not expand the in-flight search.
        T result = search(before.Select(source => source.Id).ToArray());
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
