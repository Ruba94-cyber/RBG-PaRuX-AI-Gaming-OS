using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace PaRuX.Server;

public sealed record RagEvaluationChunk(
    string ChunkId,
    string DocumentId,
    string FilePath,
    string Content);

public sealed record RagEvaluationDocument(
    string DocumentId,
    string FilePath,
    int ChunkCount);

/// <summary>
/// Stable, bounded snapshot of the enabled RAG corpus used by provider evaluation. The total count
/// is retained even when the returned chunk set is truncated so evidence always records whether a
/// race covered the complete local corpus or a deterministic prefix.
/// </summary>
public sealed record RagEvaluationCorpus(
    IReadOnlyList<RagEvaluationChunk> Chunks,
    int TotalEnabledChunks,
    bool Truncated)
{
    /// <summary>Versioned digest of the indexed comparison inputs, not of the source files.
    /// Paths and unrelated settings are excluded; truncated results attest only the returned prefix.</summary>
    public string ComputeReceipt(CancellationToken cancellationToken = default)
    {
        const string version = "rag-corpus-v1";
        cancellationToken.ThrowIfCancellationRequested();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendText(version);
        AppendNumber(TotalEnabledChunks);
        AppendNumber(Chunks.Count);
        AppendNumber(Truncated ? 1 : 0);
        foreach (var chunk in Chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AppendText(chunk.DocumentId);
            AppendText(chunk.ChunkId);
            AppendText(chunk.Content);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return version + ":" + Convert.ToHexString(hash.GetHashAndReset());

        void AppendNumber(int value)
        {
            Span<byte> data = stackalloc byte[sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(data, value);
            hash.AppendData(data);
        }

        void AppendText(string value)
        {
            byte[] data = Encoding.UTF8.GetBytes(value);
            AppendNumber(data.Length);
            hash.AppendData(data);
        }
    }
}

public sealed partial class RagStore
{
    internal RagEvaluationCorpus GetEvaluationCorpus(int maximumChunks = 25_000, Action? afterCountForTests = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        maximumChunks = Math.Clamp(maximumChunks, 16, 50_000);
        var result = new List<RagEvaluationChunk>(maximumChunks);
        int total;
        lock (Gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using Microsoft.Data.Sqlite.SqliteConnection connection = Open();
            // The count and bounded rows must describe the same SQLite view.
            // Gate only serializes this Core; another WAL writer may commit
            // independently. Use a deferred read transaction, not a write lock.
            using var snapshot = connection.BeginTransaction(deferred: true);
            using (Microsoft.Data.Sqlite.SqliteCommand count = connection.CreateCommand())
            {
                count.Transaction = snapshot;
                count.CommandText = $@"
SELECT COUNT(*)
FROM rag_chunks c
JOIN rag_documents d ON d.id = c.document_id
JOIN rag_sources s ON s.id = d.source_id
WHERE s.enabled = 1 AND {ReadableDocumentSql};";
                total = Convert.ToInt32(count.ExecuteScalar());
            }

            afterCountForTests?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            using var command = CreateEvaluationRowsCommand(connection, snapshot, maximumChunks);
            using Microsoft.Data.Sqlite.SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                result.Add(new RagEvaluationChunk(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3)));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new RagEvaluationCorpus(result, total, total > result.Count);
    }

    private static Microsoft.Data.Sqlite.SqliteCommand CreateEvaluationRowsCommand(
        Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction? transaction,
        int maximumRows)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $@"
SELECT c.id, c.document_id, d.file_path, c.content
FROM rag_chunks c
JOIN rag_documents d ON d.id = c.document_id
JOIN rag_sources s ON s.id = d.source_id
WHERE s.enabled = 1 AND {ReadableDocumentSql}
ORDER BY d.id, c.chunk_index, c.id
LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", maximumRows);
        return command;
    }

    /// <summary>A bounded, point-in-time comparison; it never promises the
    /// corpus will stay unchanged after this read completes.</summary>
    internal bool IsEvaluationCorpusCurrent(RagEvaluationCorpus measured, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (Gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var connection = Open();
            return MatchesEvaluationCorpus(connection, null, measured, cancellationToken);
        }
    }

    private static bool MatchesEvaluationCorpus(Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction? transaction, RagEvaluationCorpus measured, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (measured.Truncated || measured.Chunks.Count != measured.TotalEnabledChunks
            || measured.Chunks.Count is < 1 or > 50_000)
            return false;

        using var command = CreateEvaluationRowsCommand(connection, transaction, measured.Chunks.Count + 1);
        using var reader = command.ExecuteReader(); // One SQLite view, including concurrent WAL readers.
        foreach (RagEvaluationChunk expected in measured.Chunks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!reader.Read() || expected.ChunkId != reader.GetString(0)
                || expected.DocumentId != reader.GetString(1) || expected.FilePath != reader.GetString(2)
                || expected.Content != reader.GetString(3))
                return false;
        }
        bool unchanged = !reader.Read(); // Equal prefix alone does not prove complete coverage.
        cancellationToken.ThrowIfCancellationRequested();
        return unchanged;
    }

    internal IReadOnlyList<RagEvaluationDocument> GetEvaluationDocuments()
    {
        var result = new List<RagEvaluationDocument>();
        lock (Gate)
        {
            using Microsoft.Data.Sqlite.SqliteConnection connection = Open();
            using Microsoft.Data.Sqlite.SqliteCommand command = connection.CreateCommand();
            command.CommandText = $@"
SELECT d.id, d.file_path, COUNT(c.id)
FROM rag_documents d
JOIN rag_sources s ON s.id = d.source_id
LEFT JOIN rag_chunks c ON c.document_id = d.id
WHERE s.enabled = 1 AND {ReadableDocumentSql}
GROUP BY d.id, d.file_path
ORDER BY d.file_path;";
            using Microsoft.Data.Sqlite.SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read())
                result.Add(new RagEvaluationDocument(reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
        }
        return result;
    }
}
