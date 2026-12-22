using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace PaRuX.Server.Knowledge;

/// <summary>
/// Out-of-core, checkpointed text-layer PDF ingestion for giant technical manuals.
/// A small page batch is committed to a private SQLite staging area; it is never
/// visible to search. When every page has been read and the file identity is
/// unchanged, staged content atomically replaces the previous searchable index.
/// On cancellation or crash, the next scan resumes at the last committed page.
/// The user's PDF is always read-only; scanned pages need a separate OCR pass.
/// </summary>
public sealed partial class KnowledgeIndex
{
    // Observes only explicit page requests from this loop, not PdfPig's internal page-tree work.
    internal Action<int>? PdfPageRequestedForTests { get; set; }
    internal Action? PdfVerificationReadForTests { get; set; }

    private const int PdfPagesPerCheckpoint = 16;
    private const int PdfChunksPerPromotion = 256;
    private const int PdfMaximumCharactersPerPage = 250_000;

    private sealed record PdfStagedChunk(int Ordinal, int Page, long Offset, string Text, float[]? Vector);
    private sealed record LargePdfIndexResult(int TotalPages, int EmptyPages, bool Promoted);

    private static bool IsLargePdf(string file, FileInfo info, int pageThreshold)
    {
        if (!Path.GetExtension(file).Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return false;
        if (info.Length > 64L * 1024 * 1024) return true;
        try
        {
            using PdfDocument pdf = PdfDocument.Open(file);
            return pdf.NumberOfPages >= Math.Max(2, pageThreshold);
        }
        catch { return false; } // Let the usual extractor report an unreadable PDF.
    }

    private PdfCheckpoint StagePdfPages(string sourceId, string path,
        PdfCheckpoint previous, int nextPage, int emptyInBatch, List<(int page, long offset, string text)> passages,
        IRetrievalEmbeddingProvider? provider, RetrievalEmbeddingIdentity? identity, string hash,
        int totalPages, bool ocrMode, string recipe, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (provider?.Identity != identity) throw PdfRecipeChanged();
        IReadOnlyList<float[]?> vectors = Embed(passages.Select(p => p.text).ToList(), provider, ct);
        if (provider?.Identity != identity) throw PdfRecipeChanged();
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            using SqliteConnection db = Open();
            using SqliteTransaction tx = db.BeginTransaction();
            if (!PdfCheckpointIsCurrent(db, tx, sourceId, path, hash, totalPages, ocrMode, recipe, previous))
                throw PdfRecipeChanged();
            using SqliteCommand insert = db.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = @"INSERT INTO kn_pdf_staging
(source_id,path,ord,text,page,char_offset,embedding)
VALUES($s,$p,$o,$t,$pg,$co,$e);";
            insert.Parameters.AddWithValue("$s", sourceId);
            insert.Parameters.AddWithValue("$p", path);
            var ord = insert.Parameters.Add("$o", SqliteType.Integer);
            var text = insert.Parameters.Add("$t", SqliteType.Text);
            var page = insert.Parameters.Add("$pg", SqliteType.Integer);
            var offset = insert.Parameters.Add("$co", SqliteType.Integer);
            var embedding = insert.Parameters.Add("$e", SqliteType.Blob);
            for (int i = 0; i < passages.Count; i++)
            {
                ord.Value = previous.NextOrdinal + i;
                text.Value = passages[i].text;
                page.Value = passages[i].page;
                offset.Value = passages[i].offset;
                embedding.Value = i < vectors.Count && vectors[i] != null
                    ? ToBlob(vectors[i]!) : DBNull.Value;
                insert.ExecuteNonQuery();
            }
            using SqliteCommand advance = db.CreateCommand();
            advance.Transaction = tx;
            advance.CommandText = @"UPDATE kn_pdf_progress SET next_page=$n,next_ord=$o,empty_pages=$e
WHERE source_id=$s AND path=$p;";
            advance.Parameters.AddWithValue("$n", nextPage);
            advance.Parameters.AddWithValue("$o", previous.NextOrdinal + passages.Count);
            advance.Parameters.AddWithValue("$e", previous.EmptyPages + emptyInBatch);
            advance.Parameters.AddWithValue("$s", sourceId);
            advance.Parameters.AddWithValue("$p", path);
            if (advance.ExecuteNonQuery() != 1)
                throw new InvalidDataException("Large PDF staging identity disappeared while indexing.");
            ct.ThrowIfCancellationRequested();
            tx.Commit();
            return new PdfCheckpoint(nextPage, previous.NextOrdinal + passages.Count,
                previous.EmptyPages + emptyInBatch);
        }
    }

    private LargePdfIndexResult IndexLargePdf(
        string sourceId, string path, FileInfo info, long ticks, string hash,
        long? duplicateOf, long? existingId, IndexControl? control,
        IProgress<IndexProgress>? progress, Func<string, string?, IndexProgress> snap,
        ExtractionLimits limits, bool ocrMode, IOcrEngine? observedOcr, int? previousEmptyPages, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using PdfDocument pdf = PdfDocument.Open(path);
        int totalPages = pdf.NumberOfPages;
        if (totalPages == 0)
            throw new InvalidDataException("Large PDF contains no pages.");
        var pending = new List<(int page, long offset, string text)>();
        var blankPages = new List<int>();

        // OCR stays strictly opt-in. Only pages whose embedded text layer is
        // empty are rendered and recognised; each Windows OCR call is bounded
        // to at most 16 pages and a documented timeout. No 30k-page list or
        // per-page bitmap is ever retained in managed memory.
        IOcrEngine? ocr = observedOcr ?? ObserveLargePdfOcr(limits.Ocr, ct);
        IRetrievalEmbeddingProvider? ObserveProvider() => !_options.EmbedChunks ? null
            : _embedder is SwitchableEmbedder switchable ? switchable.AvailablePinnedProvider()
            : _embedder is { IsAvailable: true } available ? available : null;

        var extractionOptions = _options;
        int chunkChars = extractionOptions.ChunkChars, chunkOverlap = extractionOptions.ChunkOverlap;
        var pinnedProvider = ObserveProvider();
        RetrievalEmbeddingIdentity? pinnedIdentity = pinnedProvider?.Identity;
        string recipe = PdfCheckpointRecipe(chunkChars, chunkOverlap, ocr?.Name,
            limits.OcrLanguage, pinnedIdentity);
        PdfCheckpoint state = GetOrCreatePdfCheckpoint(sourceId, path, hash, totalPages, ocrMode, recipe, ct);
        int processed = 0, currentPage = state.NextPage - 1;

        void CheckProvider()
        {
            if (ObserveProvider()?.Identity != pinnedIdentity)
                throw PdfRecipeChanged();
        }

        KnowledgeResourcePlan? resourcePlan = _options.Plan;
        var memoryBudget = resourcePlan == null ? null
            : new MemoryBudgetGuard(resourcePlan.ManagedMemoryBudgetBytes);
        long batchStarted = Stopwatch.GetTimestamp();

        void FlushCheckpoint()
        {
            ct.ThrowIfCancellationRequested();
            int stillBlank = blankPages.Count;
            if (ocr != null && blankPages.Count > 0)
            {
                int firstOcrPassage = pending.Count;
                try
                {
                    IReadOnlyList<OcrPageResult> recognized = ocr.RecognizePdfPages(
                        path, blankPages, limits.OcrLanguage, ct);
                    // A page is exact only when the OCR engine reports it once.
                    // Even a failed duplicate makes it unclear which result belongs to that page.
                    var byPage = new Dictionary<int, OcrPageResult?>(blankPages.Count);
                    if (recognized.Count <= PdfPagesPerCheckpoint * 2)
                    {
                        foreach (var result in recognized)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (result is null || !blankPages.Contains(result.Page)) continue;
                            if (!byPage.TryAdd(result.Page, result)) byPage[result.Page] = null;
                        }
                    }
                    foreach (int number in blankPages)
                    {
                        if (!byPage.TryGetValue(number, out var result) || result is null || !result.Ok
                            || string.IsNullOrWhiteSpace(result.Text)) continue;
                        string text = result.Text.Trim();
                        if (text.Length > PdfMaximumCharactersPerPage)
                            throw new InvalidDataException("OCR text of PDF page " + number
                                + " is larger than the per-page memory limit.");
                        foreach ((string chunk, long offset) in Split(text, chunkChars, chunkOverlap))
                            pending.Add((number, offset, chunk));
                        stillBlank--;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (InvalidDataException) { throw; }
                catch (Exception)
                {
                    // The index must never invent OCR content or report a page
                    // as covered if Windows OCR crashed or timed out. Every
                    // affected page contributes to the documented gap count.
                    pending.RemoveRange(firstOcrPassage, pending.Count - firstOcrPassage);
                    stillBlank = blankPages.Count;
                }
            }
            pending.Sort((a, b) => a.page != b.page
                ? a.page.CompareTo(b.page) : a.offset.CompareTo(b.offset));
            CheckProvider();
            state = StagePdfPages(sourceId, path, state, currentPage + 1, stillBlank, pending, pinnedProvider, pinnedIdentity,
                hash, totalPages, ocrMode, recipe, ct);
            pending.Clear();
            blankPages.Clear();
            processed = 0;
            progress?.Report(snap(control?.IsPaused == true ? "paused" : "running",
                Path.GetFileName(path) + " · PDF page " + currentPage + "/" + totalPages)
                with { CurrentPage = currentPage, TotalPages = totalPages });
            // A 30k-page PDF is effectively thousands of small jobs. Apply the
            // Corporate Eco/Balanced duty cycle AND memory headroom between
            // checkpoints, not merely between different filenames.
            if (resourcePlan is { DutyCycle: > 0 and < 1 })
            {
                double usedMs = Stopwatch.GetElapsedTime(batchStarted).TotalMilliseconds;
                int restMs = (int)Math.Min(2000,
                    usedMs * (1.0 / resourcePlan.DutyCycle - 1.0));
                if (restMs > 0) Task.Delay(restMs, ct).GetAwaiter().GetResult();
            }
            memoryBudget?.WaitForHeadroomAsync(ct).GetAwaiter().GetResult();
            batchStarted = Stopwatch.GetTimestamp();
        }

        // Avoid decoding the already staged prefix and ask PdfPig for the next
        // page only after cancellation and the composed manual/Gaming pause gate.
        for (int pageNumber = state.NextPage; pageNumber <= totalPages; pageNumber++)
        {
            ct.ThrowIfCancellationRequested();
            control?.WaitIfPausedAsync(ct).GetAwaiter().GetResult();
            ct.ThrowIfCancellationRequested();
            PdfPageRequestedForTests?.Invoke(pageNumber);
            var page = pdf.GetPage(pageNumber);
            currentPage = pageNumber;
            string extracted;
            try { extracted = ContentOrderTextExtractor.GetText(page).Trim(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                try { extracted = page.Text.Trim(); }
                catch { extracted = string.Empty; }
            }
            if (extracted.Length > PdfMaximumCharactersPerPage)
                throw new InvalidDataException("PDF page " + currentPage
                    + " has more than 250,000 extracted characters. Content was not silently truncated.");
            if (extracted.Length == 0) blankPages.Add(currentPage);
            else
                foreach ((string text, long offset) in Split(extracted, chunkChars, chunkOverlap))
                    pending.Add((currentPage, offset, text));
            processed++;
            if (processed == PdfPagesPerCheckpoint) FlushCheckpoint();
        }
        if (processed > 0) FlushCheckpoint();
        if (state.NextPage != totalPages + 1)
            throw new InvalidDataException("PDF page extraction stopped before the final page. The checkpoint was retained.");
        WaitForPdfWork(control, ct);

        // Compare the full file again before replacing previously searchable content.
        // A checkpoint includes staged text, not permission to keep reading while paused.
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var verification = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            byte[] buffer = new byte[64 * 1024];
            while (true)
            {
                WaitForPdfWork(control, ct);
                PdfVerificationReadForTests?.Invoke();
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                verification.AppendData(buffer, 0, read);
            }

            string after = Convert.ToHexString(verification.GetHashAndReset());
            if (!string.Equals(hash, after, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("PDF changed during indexing. Restart to discard stale page checkpoints.");
        }
        WaitForPdfWork(control, ct);
        // The document is read, but SQLite FTS/trigram publication can still
        // take time for millions of chunks. A 100% page bar is NOT the same
        // as a fully searchable index: show a truthful indeterminate phase.
        progress?.Report(snap("running", Path.GetFileName(path)
            + " · publishing verified search index (previous complete version remains searchable)"));
        WaitForPdfWork(control, ct);
        CheckProvider();
        bool promoted = PromotePdf(sourceId, path, info, ticks, hash, duplicateOf, existingId, state, totalPages, ocrMode,
            ocr is not null, previousEmptyPages, recipe, pinnedIdentity?.StableKey, ct);
        return new LargePdfIndexResult(totalPages, promoted ? state.EmptyPages : previousEmptyPages!.Value, promoted);
    }

    private static IOcrEngine? ObserveLargePdfOcr(IOcrEngine? ocr, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (ocr != null && !ocr.CheckAvailability().Available) ocr = null;
        }
        catch (Exception ex) when (WindowsOcrEngine.IsGamingRefusal(ex))
        {
            // Gaming interrupted the probe: end the run as a cancellation so the checkpoint stays resumable and the
            // blank pages are retried later, instead of staging the document without OCR.
            if (ex is OperationCanceledException) throw;
            throw new OperationCanceledException(ex.Message, ex, ct);
        }
        catch (Exception) { ocr = null; } // Bad OCR availability cannot block readable PDF text.
        return ocr;
    }

    private static InvalidDataException PdfRecipeChanged() =>
        new("The PDF checkpoint or its embedding settings changed. Restart indexing to use the current settings.");

    private static void WaitForPdfWork(IndexControl? control, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        control?.WaitIfPausedAsync(ct).GetAwaiter().GetResult();
        ct.ThrowIfCancellationRequested();
    }

    private bool PromotePdf(string sourceId, string path, FileInfo info, long ticks,
        string hash, long? duplicateOf, long? existingId, PdfCheckpoint state,
        int totalPages, bool ocrMode, bool ocrAvailable, int? previousEmptyPages, string recipe, string? embeddingKey, CancellationToken ct)
    {
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            using SqliteConnection db = Open();
            using SqliteTransaction tx = db.BeginTransaction();
            if (!PdfCheckpointIsCurrent(db, tx, sourceId, path, hash, totalPages, ocrMode, recipe, state))
                throw PdfRecipeChanged();
            if (state.NextPage - 1 != totalPages
                || !PdfStagingPrefixIsComplete(db, tx, sourceId, path, totalPages, state, ct))
                throw new InvalidDataException("Large PDF staging prefix was incomplete; retry indexing this file.");
            if (previousEmptyPages is int prior && existingId is long existing
                && (state.EmptyPages >= prior || !PreservesIndexedPdfPages(db, tx, sourceId, path, existing)))
            {
                // A completed attempt with no safe improvement is not
                // resumable work. Keep the published projection and allow a
                // later explicit scan to re-observe OCR availability.
                ExecPdf(db, tx, "DELETE FROM kn_pdf_staging WHERE source_id=$s AND path=$p;", sourceId, path);
                ExecPdf(db, tx, "DELETE FROM kn_pdf_progress WHERE source_id=$s AND path=$p;", sourceId, path);
                using var coolDown = db.CreateCommand();
                coolDown.Transaction = tx;
                coolDown.CommandText = """
                    UPDATE kn_files SET pdf_ocr_last_unimproved_ticks=$when
                    WHERE id=$id AND source_id=$s AND path=$p AND hash=$hash;
                    """;
                coolDown.Parameters.AddWithValue("$when", DateTime.UtcNow.Ticks);
                coolDown.Parameters.AddWithValue("$id", existing);
                coolDown.Parameters.AddWithValue("$s", sourceId);
                coolDown.Parameters.AddWithValue("$p", path);
                coolDown.Parameters.AddWithValue("$hash", hash);
                coolDown.ExecuteNonQuery();
                ct.ThrowIfCancellationRequested();
                tx.Commit();
                return false;
            }
            // This single commit keeps old content searchable until the complete
            // replacement (chunks AND FTS) is durable.
            if (existingId.HasValue)
            {
                DeleteChunks(db, tx, existingId.Value);
                using SqliteCommand del = db.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM kn_files WHERE id=$i;";
                del.Parameters.AddWithValue("$i", existingId.Value);
                del.ExecuteNonQuery();
            }
            string note = state.EmptyPages == 0
                ? "All " + totalPages + " page(s) have an extracted text layer or verified local OCR text."
                : "PDF indexed across " + totalPages + " pages, but " + state.EmptyPages
                    + " page(s) have no readable text even after available opt-in OCR."
                    + " Those pages are NOT searchable; no technical conclusion is inferred from them.";
            using SqliteCommand insertFile = db.CreateCommand();
            insertFile.Transaction = tx;
            insertFile.CommandText = @"INSERT INTO kn_files
(source_id,path,name,size,mtime_ticks,hash,tier,extractor,note,duplicate_of,indexed_utc,ocr_mode,pdf_empty_pages,pdf_ocr_available)
VALUES($s,$p,$n,$z,$m,$h,$t,'pdf-paged',$o,$d,$u,$ocr,$empty,$available);
SELECT last_insert_rowid();";
            insertFile.Parameters.AddWithValue("$s", sourceId);
            insertFile.Parameters.AddWithValue("$p", path);
            insertFile.Parameters.AddWithValue("$n", Path.GetFileName(path));
            insertFile.Parameters.AddWithValue("$z", info.Length);
            insertFile.Parameters.AddWithValue("$m", ticks);
            insertFile.Parameters.AddWithValue("$h", hash);
            insertFile.Parameters.AddWithValue("$t", state.NextOrdinal > 0 ? "Structured" : "MetadataOnly");
            insertFile.Parameters.AddWithValue("$o", note);
            insertFile.Parameters.AddWithValue("$d", (object?)duplicateOf ?? DBNull.Value);
            insertFile.Parameters.AddWithValue("$u", DateTime.UtcNow.ToString("O"));
            insertFile.Parameters.AddWithValue("$ocr", ocrMode ? 1 : 0);
            insertFile.Parameters.AddWithValue("$empty", state.EmptyPages);
            insertFile.Parameters.AddWithValue("$available", ocrMode ? (ocrAvailable ? 1 : 0) : DBNull.Value);
            long fileId = (long)insertFile.ExecuteScalar()!;
            int ord = 0;
            InsertPdfIndexedChunk(db, tx, fileId, ord++, "File: " + Path.GetFileName(path),
                new DocumentPosition(Heading: "file name"), null, null);
            int last = -1;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var slice = new List<PdfStagedChunk>(PdfChunksPerPromotion);
                using (SqliteCommand select = db.CreateCommand())
                {
                    select.Transaction = tx;
                    select.CommandText = @"SELECT ord,text,page,char_offset,embedding FROM kn_pdf_staging
WHERE source_id=$s AND path=$p AND ord>$last ORDER BY ord LIMIT $n;";
                    select.Parameters.AddWithValue("$s", sourceId);
                    select.Parameters.AddWithValue("$p", path);
                    select.Parameters.AddWithValue("$last", last);
                    select.Parameters.AddWithValue("$n", PdfChunksPerPromotion);
                    using SqliteDataReader reader = select.ExecuteReader();
                    while (reader.Read())
                        slice.Add(new PdfStagedChunk(reader.GetInt32(0), reader.GetInt32(2),
                            reader.GetInt64(3), reader.GetString(1),
                            reader.IsDBNull(4) ? null : FromBlob((byte[])reader.GetValue(4))));
                }
                if (slice.Count == 0) break;
                foreach (PdfStagedChunk chunk in slice)
                {
                    ct.ThrowIfCancellationRequested();
                    InsertPdfIndexedChunk(db, tx, fileId, ord++, chunk.Text,
                        new DocumentPosition(Page: chunk.Page, CharOffset: chunk.Offset),
                        chunk.Vector, embeddingKey);
                    last = chunk.Ordinal;
                }
            }
            ExecPdf(db, tx, "DELETE FROM kn_pdf_staging WHERE source_id=$s AND path=$p;", sourceId, path);
            ExecPdf(db, tx, "DELETE FROM kn_pdf_progress WHERE source_id=$s AND path=$p;", sourceId, path);
            ct.ThrowIfCancellationRequested();
            tx.Commit();
            return true;
        }
    }

    private static bool PreservesIndexedPdfPages(SqliteConnection db, SqliteTransaction tx,
        string sourceId, string path, long existingId)
    {
        using var check = db.CreateCommand();
        check.Transaction = tx;
        check.CommandText = """
            SELECT page FROM kn_chunks WHERE file_id=$file AND page IS NOT NULL
            EXCEPT
            SELECT page FROM kn_pdf_staging WHERE source_id=$s AND path=$p
            LIMIT 1;
            """;
        check.Parameters.AddWithValue("$file", existingId);
        check.Parameters.AddWithValue("$s", sourceId);
        check.Parameters.AddWithValue("$p", path);
        return check.ExecuteScalar() is null;
    }

    private void InsertPdfIndexedChunk(SqliteConnection db, SqliteTransaction tx,
        long fileId, int ordinal, string text, DocumentPosition pos, float[]? vector, string? embeddingKey)
    {
        using SqliteCommand command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = @"INSERT INTO kn_chunks
(file_id,ord,text,heading,page,sheet,cell_range,slide,char_offset,embedding,embed_key)
VALUES($f,$o,$t,$h,$pg,NULL,NULL,NULL,$offset,$v,$ek);
SELECT last_insert_rowid();";
        command.Parameters.AddWithValue("$f", fileId);
        command.Parameters.AddWithValue("$o", ordinal);
        command.Parameters.AddWithValue("$t", text);
        command.Parameters.AddWithValue("$h", (object?)pos.Heading ?? DBNull.Value);
        command.Parameters.AddWithValue("$pg", (object?)pos.Page ?? DBNull.Value);
        command.Parameters.AddWithValue("$offset", pos.CharOffset);
        command.Parameters.AddWithValue("$v", vector == null ? DBNull.Value : ToBlob(vector));
        command.Parameters.AddWithValue("$ek", vector == null || embeddingKey is null ? DBNull.Value : embeddingKey);
        long id = (long)command.ExecuteScalar()!;
        if (!_hasFts5) return;
        using SqliteCommand lex = db.CreateCommand();
        lex.Transaction = tx;
        lex.CommandText = "INSERT INTO kn_fts(rowid,text,heading) VALUES($i,$t,$h);";
        lex.Parameters.AddWithValue("$i", id);
        lex.Parameters.AddWithValue("$t", text);
        lex.Parameters.AddWithValue("$h", (object?)pos.Heading ?? DBNull.Value);
        lex.ExecuteNonQuery();
        using SqliteCommand trigram = db.CreateCommand();
        trigram.Transaction = tx;
        trigram.CommandText = "INSERT INTO kn_tri(rowid,text) VALUES($i,$t);";
        trigram.Parameters.AddWithValue("$i", id);
        trigram.Parameters.AddWithValue("$t", text);
        trigram.ExecuteNonQuery();
    }
}
