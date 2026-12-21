using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal enum CorporateNamedOperatorAction { CheckMiniLm = 1, CheckChatStarter }

internal sealed record CorporateNamedOperatorAudit(long Sequence, DateTimeOffset EventUtc, string AccountId,
    long Generation, CorporateNamedOperatorAction Action);

internal sealed partial class CorporateHumanAccountVault
{
    private const int MaximumNamedOperatorRows = 256;
    private const int MaximumNamedOperatorPayload = 4096;

    // Recording a fixed observation must not invalidate account review stamps
    // or mutate the owner administration ledger. Existing installations acquire
    // this additive, vault-private table only on the first successful append.
    internal bool RecordNamedOperatorObservation(HttpContext owner, CorporateHumanCredentialWitness identity,
        CorporateNamedOperatorAction action, string observation, Func<Action, bool> commitWhileCurrent, CancellationToken ct)
    {
        if (!Authorized(owner) || identity.Installation != _installationId || identity.Role != CorporateHumanRole.Operator
            || !CorporateNamedEmbeddingAssetCheck.IsObservation(observation) || !Enum.IsDefined(action)
            || ct.IsCancellationRequested) return false;
        bool committed = false;
        try
        {
            using var db = OpenExisting(busyTimeoutSeconds: 1);
            using var write = db.BeginTransaction(deferred: false);
            var registry = ReadState(db, write).Registry;
            if (!registry.Accounts.TryGetValue(identity.AccountId, out var account) || !account.Enabled
                || account.Role != identity.Role || account.SessionGeneration != identity.Generation)
                return false;

            using var command = db.CreateCommand();
            command.Transaction = write;
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS named_operator_audit (
                    sequence INTEGER PRIMARY KEY CHECK(sequence>0),
                    payload TEXT NOT NULL CHECK(length(payload) BETWEEN 1 AND 4096));
                """;
            command.ExecuteNonQuery();
            command.CommandText = """
                SELECT COUNT(*), COALESCE(MIN(sequence), 0), COALESCE(MAX(sequence), 0)
                FROM (SELECT sequence FROM named_operator_audit ORDER BY sequence DESC LIMIT 257);
                """;
            long last;
            using (var observed = command.ExecuteReader())
            {
                if (!observed.Read()) return false;
                last = observed.GetInt64(2);
                long count = Math.Min(last, MaximumNamedOperatorRows);
                if (last is < 0 or long.MaxValue || observed.GetInt64(0) != count
                    || observed.GetInt64(1) != (last == 0 ? 0 : last - count + 1)) return false;
            }
            var entry = new CorporateNamedOperatorAudit(last + 1, _clock.GetUtcNow().ToUniversalTime(), account.Id,
                account.SessionGeneration, action);
            command.CommandText = """
                INSERT INTO named_operator_audit VALUES ($sequence, $payload);
                DELETE FROM named_operator_audit WHERE sequence <= $retired;
                """;
            command.Parameters.AddWithValue("$sequence", entry.Sequence);
            command.Parameters.AddWithValue("$retired", Math.Max(0, entry.Sequence - MaximumNamedOperatorRows));
            command.Parameters.AddWithValue("$payload", Protect(NamedOperatorPurpose(entry.Sequence),
                JsonSerializer.Serialize(entry, Wire), MaximumNamedOperatorPayload));

            int expected = entry.Sequence > MaximumNamedOperatorRows ? 2 : 1;
            if (command.ExecuteNonQuery() != expected || !Authorized(owner) || ct.IsCancellationRequested) return false;
            return commitWhileCurrent(() =>
            {
                if (ct.IsCancellationRequested) return;
                write.Commit();
                committed = true;
            }) && committed;
        }
        catch (Exception ex) when (Unavailable(ex)) { return committed; }
    }

    private List<CorporateNamedOperatorAudit>? ReadVerifiedNamedOperatorWindow(SqliteConnection db, SqliteTransaction read)
    {
        using var command = db.CreateCommand();
        command.Transaction = read;
        command.CommandText = "SELECT type FROM sqlite_master WHERE name='named_operator_audit';";
        object? type = command.ExecuteScalar();
        if (type is null) return []; // An installation without an attributed operation has no such table.
        if (type is not "table") return null;
        command.CommandText = """
            SELECT sequence, CASE WHEN length(payload) <= $cap THEN payload END
            FROM named_operator_audit ORDER BY sequence DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", MaximumNamedOperatorRows + 1);
        command.Parameters.AddWithValue("$cap", MaximumNamedOperatorPayload);
        using var rows = command.ExecuteReader();
        var result = new List<CorporateNamedOperatorAudit>();
        long newest = 0;
        while (rows.Read())
        {
            long sequence = rows.GetInt64(0);
            if (result.Count == 0) newest = sequence;
            if (rows.IsDBNull(1) || sequence <= 0 || sequence != newest - result.Count
                || result.Count == MaximumNamedOperatorRows) return null;
            string? json = _protector.Unprotect(NamedOperatorPurpose(sequence), rows.GetString(1));
            if (json is null || JsonSerializer.Deserialize<CorporateNamedOperatorAudit>(json, Wire) is not { } entry
                || entry.Sequence != sequence || entry.Generation < 1 || entry.EventUtc.Offset != TimeSpan.Zero
                || !Guid.TryParseExact(entry.AccountId, "N", out _) || !Enum.IsDefined(entry.Action)) return null;
            result.Add(entry);
        }
        return result.Count == Math.Min(newest, MaximumNamedOperatorRows) ? result : null;
    }

    private string NamedOperatorPurpose(long sequence) => StatePurpose + ":named-operator:"
        + sequence.ToString(CultureInfo.InvariantCulture);
}
