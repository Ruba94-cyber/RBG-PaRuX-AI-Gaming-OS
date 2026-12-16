using Microsoft.Data.Sqlite;
using PaRuX.Contracts;

namespace PaRuX.Server;

public sealed partial class RagStore
{
    /// <summary>
    /// Read one reviewed registration without holding a SQLite transaction or the store gate
    /// during the search. Recheck on the same connection so even a disable/re-enable or
    /// remove/recreate committed by another connection cannot masquerade as an unchanged row.
    /// </summary>
    internal T? WithReviewedDocumentSource<T>(string sourceId, string fingerprint,
        Func<string, T?> search, CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        if (!ReviewedDocumentSearchScope.IsCanonicalFingerprint(fingerprint)) return null;
        using var connection = Open();
        long ReadVersion()
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA data_version;";
            return (long)command.ExecuteScalar()!;
        }
        string? ReadFolder()
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT folder_path, added_utc FROM rag_sources WHERE id = $id AND enabled <> 0;";
            command.Parameters.AddWithValue("$id", sourceId);
            using var reader = command.ExecuteReader();
            if (!reader.Read() || reader.IsDBNull(0) || reader.IsDBNull(1)
                || !DateTime.TryParseExact(reader.GetString(1), "O", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out DateTime addedUtc)) return null;
            string folder = reader.GetString(0);
            return !reader.Read() && ReviewedDocumentSearchScope.Fingerprint(sourceId, folder, addedUtc) == fingerprint
                ? folder : null;
        }

        long version = ReadVersion();
        string? folder = ReadFolder();
        ct.ThrowIfCancellationRequested();
        if (folder is null || ReadVersion() != version) return null;
        T? result = search(folder);
        ct.ThrowIfCancellationRequested();
        return result is not null && ReadVersion() == version && ReadFolder() == folder && ReadVersion() == version
            ? result : null;
    }
}
