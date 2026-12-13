using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace PaRuX.Server.Knowledge;

public sealed partial class KnowledgeIndex
{
    internal sealed record PdfCheckpoint(int NextPage, int NextOrdinal, int EmptyPages);

    internal static string PdfCheckpointRecipe(int chunkChars, int chunkOverlap, string? ocrEngine,
        string? ocrLanguage, RetrievalEmbeddingIdentity? embedding)
    {
        // Keep only a versioned digest of the local extraction recipe; old rows with no
        // recipe cannot be assumed compatible with a reopened owner's configuration.
        // Version 2 changes OCR page admission only. Preserve existing non-OCR checkpoints.
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = ocrEngine is null ? 1 : 2, ChunkChars = chunkChars, ChunkOverlap = chunkOverlap,
            OcrEngine = ocrEngine, OcrLanguage = ocrEngine is null ? null : ocrLanguage,
            Embedding = embedding
        });
        return Convert.ToHexString(SHA256.HashData(manifest));
    }

    internal static void EnsurePdfCheckpointRecipeColumn(SqliteConnection db)
    {
        using var migrate = db.CreateCommand();
        migrate.CommandText = "ALTER TABLE kn_pdf_progress ADD COLUMN recipe_key TEXT;";
        try { migrate.ExecuteNonQuery(); }
        catch (SqliteException ex) when (ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase)) { }
    }

    internal PdfCheckpoint GetOrCreatePdfCheckpoint(string sourceId, string path, string hash, int pages, bool ocrMode, string recipe, CancellationToken ct)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            using SqliteConnection db = Open();
            using SqliteTransaction tx = db.BeginTransaction();
            using SqliteCommand read = db.CreateCommand();
            read.Transaction = tx;
            read.CommandText = @"SELECT hash,total_pages,next_page,next_ord,empty_pages,ocr_mode,recipe_key
FROM kn_pdf_progress WHERE source_id=$s AND path=$p;";
            read.Parameters.AddWithValue("$s", sourceId);
            read.Parameters.AddWithValue("$p", path);
            string? previousHash = null;
            int previousTotal = 0;
            PdfCheckpoint? checkpoint = null;
            string? previousRecipe = null;
            bool previousOcr = false;
            using (SqliteDataReader cursor = read.ExecuteReader())
            {
                if (cursor.Read())
                {
                    previousHash = cursor.GetString(0);
                    previousTotal = cursor.GetInt32(1);
                    previousOcr = cursor.GetInt32(5) != 0;
                    previousRecipe = cursor.IsDBNull(6) ? null : cursor.GetString(6);
                    long nextPage = cursor.GetInt64(2), nextOrdinal = cursor.GetInt64(3), emptyPages = cursor.GetInt64(4);
                    if (nextPage is >= 1 and <= int.MaxValue && nextOrdinal is >= 0 and <= int.MaxValue
                        && emptyPages is >= 0 and <= int.MaxValue)
                        checkpoint = new PdfCheckpoint((int)nextPage, (int)nextOrdinal, (int)emptyPages);
                }
            }
            if (checkpoint != null && previousHash == hash && previousTotal == pages
                && previousOcr == ocrMode && string.Equals(previousRecipe, recipe, StringComparison.Ordinal)
                && PdfStagingPrefixIsComplete(db, tx, sourceId, path, pages, checkpoint, ct))
            {
                ct.ThrowIfCancellationRequested();
                tx.Commit();
                return checkpoint;
            }
            // A changed PDF or unproven staged prefix invalidates private staging,
            // never the previously published version in kn_files.
            ExecPdf(db, tx, "DELETE FROM kn_pdf_staging WHERE source_id=$s AND path=$p;", sourceId, path);
            ExecPdf(db, tx, "DELETE FROM kn_pdf_progress WHERE source_id=$s AND path=$p;", sourceId, path);
            using var create = db.CreateCommand();
            create.Transaction = tx;
            create.CommandText = @"INSERT INTO kn_pdf_progress
(source_id,path,hash,total_pages,next_page,next_ord,empty_pages,ocr_mode,recipe_key)
VALUES($s,$p,$h,$n,1,0,0,$ocr,$recipe);";
            create.Parameters.AddWithValue("$s", sourceId);
            create.Parameters.AddWithValue("$p", path);
            create.Parameters.AddWithValue("$h", hash);
            create.Parameters.AddWithValue("$n", pages);
            create.Parameters.AddWithValue("$ocr", ocrMode ? 1 : 0);
            create.Parameters.AddWithValue("$recipe", recipe);
            create.ExecuteNonQuery();
            ct.ThrowIfCancellationRequested();
            tx.Commit();
            return new PdfCheckpoint(1, 0, 0);
        }
    }

    // Check once at warm reopen and once at final promotion, not at every batch.
    // The staging primary key makes 0..N-1 plus count N proof of contiguous ordinals.
    // The distinct staged pages and recorded blank pages must account for the entire prefix.
    private static bool PdfStagingPrefixIsComplete(SqliteConnection db, SqliteTransaction tx,
        string sourceId, string path, int totalPages, PdfCheckpoint checkpoint, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (checkpoint.NextPage < 1 || checkpoint.NextPage - 1 > totalPages || checkpoint.NextOrdinal < 0
            || checkpoint.EmptyPages < 0 || checkpoint.EmptyPages >= checkpoint.NextPage)
            return false;
        using var check = db.CreateCommand();
        check.Transaction = tx;
        check.CommandText = @"SELECT COUNT(*),MIN(ord),MAX(ord),MIN(page),MAX(page),COUNT(DISTINCT page)
FROM kn_pdf_staging WHERE source_id=$s AND path=$p;";
        check.Parameters.AddWithValue("$s", sourceId);
        check.Parameters.AddWithValue("$p", path);
        using var cursor = check.ExecuteReader();
        if (!cursor.Read()) return false;
        ct.ThrowIfCancellationRequested();
        if (cursor.GetInt64(0) != checkpoint.NextOrdinal
            || cursor.GetInt64(5) != checkpoint.NextPage - 1 - checkpoint.EmptyPages) return false;
        return checkpoint.NextOrdinal == 0 || cursor.GetInt64(1) == 0
            && cursor.GetInt64(2) == checkpoint.NextOrdinal - 1
            && cursor.GetInt64(3) >= 1 && cursor.GetInt64(4) < checkpoint.NextPage;
    }

    internal static bool PdfCheckpointIsCurrent(SqliteConnection db, SqliteTransaction tx,
        string sourceId, string path, string hash, int totalPages, bool ocrMode, string recipe, PdfCheckpoint expected)
    {
        using var check = db.CreateCommand();
        check.Transaction = tx;
        check.CommandText = @"SELECT 1 FROM kn_pdf_progress
WHERE source_id=$s AND path=$p AND hash=$h AND total_pages=$total AND ocr_mode=$ocr AND recipe_key=$recipe
AND next_page=$n AND next_ord=$o AND empty_pages=$e;";
        check.Parameters.AddWithValue("$s", sourceId);
        check.Parameters.AddWithValue("$p", path);
        check.Parameters.AddWithValue("$h", hash);
        check.Parameters.AddWithValue("$total", totalPages);
        check.Parameters.AddWithValue("$ocr", ocrMode ? 1 : 0);
        check.Parameters.AddWithValue("$recipe", recipe);
        check.Parameters.AddWithValue("$n", expected.NextPage);
        check.Parameters.AddWithValue("$o", expected.NextOrdinal);
        check.Parameters.AddWithValue("$e", expected.EmptyPages);
        return check.ExecuteScalar() is not null;
    }

    private static void ExecPdf(SqliteConnection db, SqliteTransaction tx, string sql,
        string sourceId, string path)
    {
        using SqliteCommand command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$s", sourceId);
        command.Parameters.AddWithValue("$p", path);
        command.ExecuteNonQuery();
    }
}
