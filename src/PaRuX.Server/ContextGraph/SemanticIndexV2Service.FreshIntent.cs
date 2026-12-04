using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace PaRuX.Server.ContextGraph;

public sealed partial class SemanticIndexV2Service
{
    internal sealed record FreshRegistration(string Alias, string Root, string RegisteredUtc, string Epoch);
    internal sealed record FreshManifestEntry(string RelativePath, long LengthBytes, long LastWriteTicks, string Sha256);
    internal sealed record FreshIntent(FreshRegistration Registration, string PublicationId, string SnapshotSha256,
        string ManifestSha256, IReadOnlyList<FreshManifestEntry> Manifest);

    private const int FreshIntentLimit = 256;
    private const int FreshManifestJsonLimit = 64 * 1024;

    // Internal journal only: this neither marks a registration indexed nor grants graph publication.
    // Installing the journal does not alter the current manifest or pending paths.
    internal FreshRegistration? CaptureFreshRegistration(string alias, CancellationToken ct)
    {
        string normalized = NormalizeAlias(alias);
        ct.ThrowIfCancellationRequested();
        using ScopeLease lease = RetainScope(normalized);
        lock (lease.Scope)
        lock (Gate)
        {
            ct.ThrowIfCancellationRequested();
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            EnsureFreshIntentSchema(db, tx);
            using var insert = FreshCommand(db, tx, @"INSERT INTO semantic_fresh_epochs(alias,epoch)
SELECT r.alias,lower(hex(randomblob(16))) FROM semantic_repositories r WHERE r.alias=$alias
AND r.last_synced_utc IS NULL
AND NOT EXISTS (SELECT 1 FROM semantic_files f WHERE f.alias=r.alias)
AND NOT EXISTS (SELECT 1 FROM semantic_pending p WHERE p.alias=r.alias)
AND (SELECT COUNT(*) FROM semantic_fresh_epochs) < $limit
ON CONFLICT(alias) DO NOTHING;");
            insert.Parameters.AddWithValue("$alias", normalized);
            insert.Parameters.AddWithValue("$limit", FreshIntentLimit);
            insert.ExecuteNonQuery();
            var registration = ReadFreshRegistration(db, tx, normalized);
            ct.ThrowIfCancellationRequested();
            tx.Commit();
            return registration;
        }
    }

    internal FreshIntent? ReserveFreshIntent(FreshRegistration expected,
        RepoIndexStageEvidence.PreparedRepoProjection prepared, IReadOnlyList<FreshManifestEntry> manifest, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(prepared);
        ct.ThrowIfCancellationRequested();
        if (!string.Equals(prepared.Evidence.RepositoryRoot, expected.Root, StringComparison.Ordinal)) return null;
        var canonical = CanonicalFreshManifest(manifest);
        if (canonical.Rows.Length != prepared.Sources.Count) return null;
        foreach (var pair in canonical.Rows.Zip(prepared.Sources.OrderBy(row => row.RelativePath, StringComparer.Ordinal)))
        {
            ct.ThrowIfCancellationRequested();
            if (pair.First.RelativePath != pair.Second.RelativePath || pair.First.LengthBytes != pair.Second.LengthBytes ||
                !string.Equals(pair.First.Sha256, pair.Second.Sha256, StringComparison.OrdinalIgnoreCase)) return null;
        }

        using ScopeLease lease = RetainScope(expected.Alias);
        lock (lease.Scope)
        lock (Gate)
        {
            ct.ThrowIfCancellationRequested();
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            EnsureFreshIntentSchema(db, tx);
            if (ReadFreshRegistration(db, tx, expected.Alias) != expected) return null;
            var prior = ReadFreshIntent(db, tx, expected);
            if (prior != null)
                return prior.SnapshotSha256 == prepared.Evidence.SnapshotSha256 &&
                    prior.ManifestSha256 == canonical.Sha256 ? prior : null;

            // Never delete or replace an old/invalid intent; conflict remains inspectable in the database.
            using var reserve = FreshCommand(db, tx, @"INSERT INTO semantic_fresh_intents
(alias,root,registered_utc,epoch,publication_id,snapshot_sha256,manifest_sha256,manifest_json)
VALUES ($alias,$root,$registered,$epoch,$id,$snapshot,$sha,$json)
ON CONFLICT(alias) DO NOTHING;");
            string id = Guid.NewGuid().ToString("N");
            reserve.Parameters.AddWithValue("$alias", expected.Alias);
            reserve.Parameters.AddWithValue("$root", expected.Root);
            reserve.Parameters.AddWithValue("$registered", expected.RegisteredUtc);
            reserve.Parameters.AddWithValue("$epoch", expected.Epoch);
            reserve.Parameters.AddWithValue("$id", id);
            reserve.Parameters.AddWithValue("$snapshot", prepared.Evidence.SnapshotSha256);
            reserve.Parameters.AddWithValue("$sha", canonical.Sha256);
            reserve.Parameters.AddWithValue("$json", canonical.Json);
            if (reserve.ExecuteNonQuery() != 1) return null;
            ct.ThrowIfCancellationRequested();
            tx.Commit();
            return new(expected, id, prepared.Evidence.SnapshotSha256, canonical.Sha256, Array.AsReadOnly(canonical.Rows));
        }
    }

    internal FreshIntent? InspectFreshIntent(FreshRegistration expected, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ct.ThrowIfCancellationRequested();
        using ScopeLease lease = RetainScope(expected.Alias);
        lock (lease.Scope)
        lock (Gate)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
                }.ToString());
                db.Open();
                using var tx = db.BeginTransaction(deferred: true);
                if (ReadFreshRegistration(db, tx, expected.Alias) != expected) return null;
                var intent = ReadFreshIntent(db, tx, expected);
                ct.ThrowIfCancellationRequested();
                return intent;
            }
            catch (SqliteException)
            {
                ct.ThrowIfCancellationRequested();
                return null;
            }
        }
    }

    internal Action? BeforeFreshManifestCommitForTests { get; init; }

    private void FinalizeFreshManifest(SqliteConnection db, SqliteTransaction tx, FreshIntent expected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // All reads and writes use the same semantic transaction that was admitted
        // before acquiring the graph gate; do not re-open or call legacy publication.
        if (ReadFreshRegistration(db, tx, expected.Registration.Alias) != expected.Registration ||
            ReadFreshIntent(db, tx, expected.Registration) is not { } exact ||
            exact.PublicationId != expected.PublicationId || exact.SnapshotSha256 != expected.SnapshotSha256 ||
            exact.ManifestSha256 != expected.ManifestSha256 || !exact.Manifest.SequenceEqual(expected.Manifest))
            throw new InvalidDataException("The reserved fresh repository intent is no longer current.");

        using var insert = FreshCommand(db, tx, @"INSERT INTO semantic_files
(alias,relative_path,length_bytes,last_write_ticks,sha256) VALUES ($alias,$path,$bytes,$ticks,$sha);");
        insert.Parameters.AddWithValue("$alias", expected.Registration.Alias);
        var path = insert.Parameters.Add("$path", SqliteType.Text);
        var length = insert.Parameters.Add("$bytes", SqliteType.Integer);
        var ticks = insert.Parameters.Add("$ticks", SqliteType.Integer);
        var hash = insert.Parameters.Add("$sha", SqliteType.Text);
        foreach (var row in exact.Manifest)
        {
            ct.ThrowIfCancellationRequested();
            path.Value = row.RelativePath;
            length.Value = row.LengthBytes;
            ticks.Value = row.LastWriteTicks;
            hash.Value = row.Sha256;
            insert.ExecuteNonQuery();
        }

        using var marker = FreshCommand(db, tx, @"UPDATE semantic_repositories SET last_synced_utc=$synced
WHERE alias=$alias COLLATE BINARY AND repository_root=$root COLLATE BINARY
AND registered_utc=$registered COLLATE BINARY AND last_synced_utc IS NULL;");
        marker.Parameters.AddWithValue("$synced", DateTime.UtcNow.ToString("O"));
        marker.Parameters.AddWithValue("$alias", expected.Registration.Alias);
        marker.Parameters.AddWithValue("$root", expected.Registration.Root);
        marker.Parameters.AddWithValue("$registered", expected.Registration.RegisteredUtc);
        if (marker.ExecuteNonQuery() != 1)
            throw new InvalidDataException("The fresh repository registration changed before finalization.");
        // Keep the journal row as evidence. A new last_synced_utc retires the captured
        // epoch using the existing trigger, so this nonce cannot be finalized twice.
        BeforeFreshManifestCommitForTests?.Invoke();
        ct.ThrowIfCancellationRequested();
        tx.Commit();
    }

    private static FreshRegistration? ReadFreshRegistration(SqliteConnection db, SqliteTransaction tx, string alias)
    {
        using var read = FreshCommand(db, tx, @"SELECT r.alias,r.repository_root,r.registered_utc,e.epoch
FROM semantic_repositories r JOIN semantic_fresh_epochs e ON e.alias=r.alias WHERE r.alias=$alias
AND r.last_synced_utc IS NULL
AND NOT EXISTS (SELECT 1 FROM semantic_files f WHERE f.alias=r.alias)
AND NOT EXISTS (SELECT 1 FROM semantic_pending p WHERE p.alias=r.alias);");
        read.Parameters.AddWithValue("$alias", alias);
        using var row = read.ExecuteReader();
        return row.Read() ? new(row.GetString(0), row.GetString(1), row.GetString(2), row.GetString(3)) : null;
    }

    private static FreshIntent? ReadFreshIntent(SqliteConnection db, SqliteTransaction tx, FreshRegistration expected)
    {
        using var read = FreshCommand(db, tx, @"SELECT publication_id,snapshot_sha256,manifest_sha256,manifest_json
FROM semantic_fresh_intents WHERE alias=$alias COLLATE BINARY
AND root=$root COLLATE BINARY AND registered_utc=$registered COLLATE BINARY AND epoch=$epoch COLLATE BINARY
AND length(CAST(manifest_json AS BLOB)) <= $limit;");
        read.Parameters.AddWithValue("$alias", expected.Alias);
        read.Parameters.AddWithValue("$root", expected.Root);
        read.Parameters.AddWithValue("$registered", expected.RegisteredUtc);
        read.Parameters.AddWithValue("$epoch", expected.Epoch);
        read.Parameters.AddWithValue("$limit", FreshManifestJsonLimit);
        using var row = read.ExecuteReader();
        if (!row.Read()) return null;
        string id = row.GetString(0), snapshot = row.GetString(1), hash = row.GetString(2), json = row.GetString(3);
        if (!Guid.TryParseExact(id, "N", out _) || !IsFreshSha(snapshot) || !IsFreshSha(hash)) return null;
        try
        {
            var canonical = CanonicalFreshManifest(JsonSerializer.Deserialize<FreshManifestEntry[]>(json));
            return hash == canonical.Sha256 && json == canonical.Json
                ? new(expected, id, snapshot, hash, Array.AsReadOnly(canonical.Rows)) : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException) { return null; }
    }

    private static (FreshManifestEntry[] Rows, string Json, string Sha256) CanonicalFreshManifest(
        IReadOnlyList<FreshManifestEntry>? manifest)
    {
        if (manifest is not { Count: >= 1 and <= RepoIndexStageEvidence.MaxFiles })
            throw new InvalidDataException("Fresh repository manifest count is outside its bound.");
        var rows = new FreshManifestEntry[manifest.Count];
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < rows.Length; i++)
        {
            var row = manifest[i];
            if (row?.RelativePath is not { Length: >= 1 and <= 256 } path || !names.Add(path) ||
                path.Split('/').Any(part => !PortableLeafName.IsValid(part)) ||
                row.LengthBytes is < 0 or > RepoIndexStageEvidence.MaxFileBytes ||
                row.LastWriteTicks < 0 || row.LastWriteTicks > DateTime.MaxValue.Ticks || !IsFreshSha(row.Sha256))
                throw new InvalidDataException("Fresh repository manifest contains an unsupported entry.");
            rows[i] = row with { Sha256 = row.Sha256.ToUpperInvariant() };
        }
        Array.Sort(rows, (a, b) => StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath));
        string json = JsonSerializer.Serialize(rows);
        if (Encoding.UTF8.GetByteCount(json) > FreshManifestJsonLimit)
            throw new InvalidDataException("Fresh repository manifest exceeds its byte limit.");
        string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("parux-semantic-fresh-manifest-v1:" + json)));
        return (rows, json, digest);
    }

    private static bool IsFreshSha(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static SqliteCommand FreshCommand(SqliteConnection db, SqliteTransaction tx, string sql)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        return command;
    }

    private static void EnsureFreshIntentSchema(SqliteConnection db, SqliteTransaction tx)
    {
        using var command = FreshCommand(db, tx, @"CREATE TABLE IF NOT EXISTS semantic_fresh_epochs (
alias TEXT PRIMARY KEY COLLATE NOCASE, epoch TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS semantic_fresh_intents (
alias TEXT PRIMARY KEY COLLATE NOCASE, root TEXT NOT NULL, registered_utc TEXT NOT NULL, epoch TEXT NOT NULL,
publication_id TEXT NOT NULL UNIQUE, snapshot_sha256 TEXT NOT NULL, manifest_sha256 TEXT NOT NULL, manifest_json TEXT NOT NULL);
CREATE TRIGGER IF NOT EXISTS semantic_fresh_epoch_on_update
AFTER UPDATE OF repository_root,registered_utc,last_synced_utc ON semantic_repositories
WHEN OLD.repository_root IS NOT NEW.repository_root OR OLD.registered_utc IS NOT NEW.registered_utc
OR OLD.last_synced_utc IS NOT NEW.last_synced_utc
BEGIN
 UPDATE semantic_fresh_epochs SET epoch=lower(hex(randomblob(16))) WHERE alias=OLD.alias;
END;
CREATE TRIGGER IF NOT EXISTS semantic_fresh_epoch_on_delete
AFTER DELETE ON semantic_repositories
BEGIN
 UPDATE semantic_fresh_epochs SET epoch=lower(hex(randomblob(16))) WHERE alias=OLD.alias;
END;");
        command.ExecuteNonQuery();
    }
}
