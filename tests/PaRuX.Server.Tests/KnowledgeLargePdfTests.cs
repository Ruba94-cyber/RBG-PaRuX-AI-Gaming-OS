using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Synthetic PDF fixtures exercise the real page staging, SQLite checkpoint,
/// atomic visibility, resume and cited retrieval without a local AI model.
/// 30,000-page memory/throughput remains a separate Windows benchmark gate.
/// </summary>
public sealed class KnowledgeLargePdfTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "parux-large-pdf-" + Guid.NewGuid().ToString("N"));
    private string Docs => Path.Combine(_root, "docs");
    private string Database => Path.Combine(_root, "knowledge.db");

    public KnowledgeLargePdfTests() => Directory.CreateDirectory(Docs);

    private KnowledgeIndex Index(IOcrEngine? ocr = null) => new(Database, new KnowledgeIndexOptions
    {
        LargePdfPageThreshold = 2,
        MaxFileBytes = 256, // Even a tiny Eco file cap must not silently truncate a big PDF.
        Limits = ExtractionLimits.Default with { MaxCharacters = 100, Ocr = ocr },
        EmbedChunks = false
    });

    private sealed class ControlledEmbedding(Action<IReadOnlyList<string>> observe) : IRetrievalEmbeddingProvider
    {
        public RetrievalEmbeddingIdentity Identity { get; } = new("local-fixture", "paged-test", "1", 2);
        public bool IsAvailable => true;
        public float RelevanceThreshold => 0.1f;
        public float[]? TryEmbed(string text) => [1f, 0f];
        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts)
        {
            observe(texts);
            return texts.Select(_ => (float[]?) [1f, 0f]).ToArray();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Paged_PDF_stops_after_the_current_embedding_batch_and_reuses_the_committed_prefix(bool providerThrows)
    {
        MakePdf("embedding-resume.pdf", 24, "LOCAL_BATCH");
        var options = new KnowledgeIndexOptions
        {
            LargePdfPageThreshold = 2,
            EmbedChunks = true,
            EmbedBatchSize = 2
        };
        using var cancel = new CancellationTokenSource();
        var attempted = new List<string>();
        var cancelled = new ControlledEmbedding(batch =>
        {
            attempted.AddRange(batch);
            if (!batch.Any(text => text.Contains("LOCAL_BATCH_PAGE_0017", StringComparison.Ordinal))) return;
            cancel.Cancel();
            if (providerThrows) throw new InvalidOperationException("Synthetic failure after cancellation.");
        });
        using (var first = new KnowledgeIndex(Database, options, cancelled))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                first.IndexFolderAsync("corporate", Docs, ct: cancel.Token));
            Assert.Equal(16, StagedRows(Database, "kn_pdf_staging"));
            Assert.Equal(1, StagedRows(Database, "kn_pdf_progress"));
            Assert.Equal(16, ExactVectorCount("kn_pdf_staging"));
            Assert.Empty(first.Search("LOCAL_BATCH_PAGE_0016", KnowledgeSearchMode.Exact));
        }

        Assert.Equal(18, attempted.Count);
        Assert.Contains("LOCAL_BATCH_PAGE_0018", attempted[^1], StringComparison.Ordinal);
        var resumedTexts = new List<string>();
        using var reopened = new KnowledgeIndex(Database, options, new ControlledEmbedding(resumedTexts.AddRange));
        IndexProgress status = await reopened.IndexFolderAsync("corporate", Docs);
        Assert.Equal(1, status.Indexed);
        Assert.Equal(8, resumedTexts.Count);
        Assert.Contains("LOCAL_BATCH_PAGE_0017", resumedTexts[0], StringComparison.Ordinal);
        Assert.Contains("LOCAL_BATCH_PAGE_0024", resumedTexts[^1], StringComparison.Ordinal);
        Assert.Equal((1, 25), reopened.Stats("corporate"));
        Assert.Equal(24, ExactVectorCount("kn_chunks"));
        for (int page = 1; page <= 24; page++)
            Assert.Equal(page, Assert.Single(reopened.Search("LOCAL_BATCH_PAGE_" + page.ToString("D4"),
                KnowledgeSearchMode.Exact)).Position.Page);
        Assert.Equal(0, StagedRows(Database, "kn_pdf_progress"));
        Assert.Equal(0, StagedRows(Database, "kn_pdf_staging"));

        int ExactVectorCount(string table)
        {
            using var db = new SqliteConnection("Data Source=" + Database);
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM " + table + " WHERE length(embedding)=8;";
            return Convert.ToInt32(command.ExecuteScalar());
        }
    }

    private sealed class ControlledOcr : IOcrEngine
    {
        public string Name => "synthetic-offline-ocr";
        public OcrAvailability CheckAvailability() =>
            new(true, null, Array.Empty<string>());
        public OcrPageResult RecognizeImage(string path, string? languageTag, CancellationToken ct) =>
            new(1, "SIMULATED_OCR", true);
        public IReadOnlyList<OcrPageResult> RecognizePdfPages(
            string path, IReadOnlyList<int> pages, string? languageTag, CancellationToken ct) =>
            pages.Select(p => new OcrPageResult(p, "OCR_SERVICE_PAGE_" + p.ToString("D4"), true)).ToArray();
    }

    private string MakePdf(string name, int pages, string prefix, int? blankPage = null, int? secondBlankPage = null, int? thirdBlankPage = null)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        for (int i = 1; i <= pages; i++)
        {
            var page = builder.AddPage(595, 842);
            if (i != blankPage && i != secondBlankPage && i != thirdBlankPage)
                page.AddText(prefix + "_PAGE_" + i.ToString("D4")
                    + " Diagnostic calibration procedure from page " + i, 12,
                    new PdfPoint(45, 740), font);
        }
        string path = Path.Combine(Docs, name);
        File.WriteAllBytes(path, builder.Build());
        return path;
    }

    private sealed class ImmediateProgress : IProgress<IndexProgress>
    {
        private readonly Action<IndexProgress> _callback;
        public ImmediateProgress(Action<IndexProgress> callback) => _callback = callback;
        public void Report(IndexProgress progress) => _callback(progress);
    }

    private static int StagedRows(string dbPath, string table)
    {
        using var db = new SqliteConnection("Data Source=" + dbPath);
        db.Open();
        using SqliteCommand cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM " + table + ";";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    [Fact]
    public async Task Paged_PDF_indexes_last_page_beyond_Eco_text_cap_with_exact_citation()
    {
        MakePdf("huge-manual.pdf", 48, "ECU_AA", blankPage: 7);
        using KnowledgeIndex index = Index();
        var seen = new List<IndexProgress>();
        IndexProgress status = await index.IndexFolderAsync("corporate", Docs,
            new ImmediateProgress(seen.Add));

        Assert.Equal(1, status.Indexed);
        Assert.True(index.Stats("corporate").chunks > 30);
        KnowledgeHit match = Assert.Single(index.Search("ECU_AA_PAGE_0048", KnowledgeSearchMode.Exact));
        Assert.Equal(48, match.Position.Page);
        Assert.Contains("p. 48", match.Citation);
        Assert.Contains(seen, p => p.CurrentPage == 16 && p.TotalPages == 48);
        Assert.Contains(seen, p => p.CurrentPage == 32);
        Assert.Contains(index.Problems("corporate"), p => p.Kind == "partial" && p.Reason.Contains("1 PDF page(s)"));
        Assert.Equal(0, StagedRows(Database, "kn_pdf_progress"));
        Assert.Equal(0, StagedRows(Database, "kn_pdf_staging"));
    }

    [Fact]
    public async Task Cancelled_large_PDF_resumes_without_exposing_partial_pages_to_search()
    {
        MakePdf("resume.pdf", 35, "CONTROL_OLD");
        using KnowledgeIndex index = Index();
        using var cancel = new CancellationTokenSource();
        var progress = new ImmediateProgress(p =>
        {
            if (p.CurrentPage == 16) cancel.Cancel();
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            index.IndexFolderAsync("corporate", Docs, progress, null, cancel.Token));
        Assert.Equal(1, StagedRows(Database, "kn_pdf_progress"));
        Assert.True(StagedRows(Database, "kn_pdf_staging") > 0);
        Assert.Empty(index.Search("CONTROL_OLD_PAGE_0016"));

        IndexProgress resumed = await index.IndexFolderAsync("corporate", Docs);
        Assert.Equal(1, resumed.Indexed);
        Assert.Equal(35, Assert.Single(index.Search("CONTROL_OLD_PAGE_0035")).Position.Page);
        Assert.Equal(0, StagedRows(Database, "kn_pdf_progress"));
    }

    [Fact]
    public async Task Reopened_pdf_requests_only_unstaged_pages_and_waits_before_loading_the_next_page()
    {
        MakePdf("exact-resume.pdf", 40, "PAGECHECK");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using (var interrupt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
        using (KnowledgeIndex first = Index())
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                first.IndexFolderAsync("corporate", Docs, new ImmediateProgress(p =>
                {
                    if (p.CurrentPage == 16) interrupt.Cancel();
                }), ct: interrupt.Token));
            Assert.Equal(16, StagedRows(Database, "kn_pdf_staging"));
            Assert.Empty(first.Search("PAGECHECK_PAGE_0001", KnowledgeSearchMode.Exact));
        }

        using KnowledgeIndex reopened = Index();
        var requested = new System.Collections.Concurrent.ConcurrentQueue<int>();
        reopened.PdfPageRequestedForTests = requested.Enqueue;
        int gaming = 0;
        var reachedPause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var control = new IndexControl(() =>
        {
            bool paused = Volatile.Read(ref gaming) != 0;
            if (paused) reachedPause.TrySetResult();
            return paused;
        });
        Task<IndexProgress> searchIndex = Task.Run(() => reopened.IndexFolderAsync("corporate", Docs,
            new ImmediateProgress(p =>
            {
                if (p.CurrentPage == 32) Volatile.Write(ref gaming, 1);
            }), control, deadline.Token));
        try
        {
            await reachedPause.Task.WaitAsync(deadline.Token);
            Assert.Equal(Enumerable.Range(17, 16), requested.ToArray());
            Assert.False(searchIndex.IsCompleted);
        }
        finally
        {
            Volatile.Write(ref gaming, 0);
            // Join the actual index worker before disposing SQLite even on assertion failure.
            await searchIndex;
        }
        Assert.Equal(1, (await searchIndex).Indexed);
        Assert.Equal(Enumerable.Range(17, 24), requested.ToArray());
        Assert.Equal((1, 41), reopened.Stats("corporate"));
        foreach (int page in Enumerable.Range(1, 40))
        {
            KnowledgeHit hit = Assert.Single(reopened.Search("PAGECHECK_PAGE_" + page.ToString("D4"),
                KnowledgeSearchMode.Exact, sourceIds: ["corporate"]));
            Assert.Equal(page, hit.Position.Page);
            Assert.Contains("p. " + page, hit.Citation);
        }
        Assert.Equal(0, StagedRows(Database, "kn_pdf_staging"));
        Assert.Equal(0, StagedRows(Database, "kn_pdf_progress"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Final_pdf_verification_or_publication_can_stop_and_resume_without_requesting_staged_pages(bool stopBeforePublication)
    {
        MakePdf("verify-resume.pdf", 40, "ORIGINAL");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using (KnowledgeIndex first = Index())
        {
            await first.IndexFolderAsync("corporate", Docs, ct: deadline.Token);
        }
        MakePdf("verify-resume.pdf", 40, "REPLACEMENT_TEXT");

        using (var interrupt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
        using (KnowledgeIndex stage = Index())
        {
            var reachedPause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int gaming = 0, verificationReads = 0, publicationNotifications = 0;
            var control = new IndexControl(() =>
            {
                bool paused = Volatile.Read(ref gaming) != 0;
                if (paused) reachedPause.TrySetResult();
                return paused;
            });
            stage.PdfVerificationReadForTests = () => Interlocked.Increment(ref verificationReads);
            Task<IndexProgress> processing = Task.Run(() => stage.IndexFolderAsync("corporate", Docs,
                new ImmediateProgress(p =>
                {
                    bool publishing = p.Current?.Contains("publishing verified search index", StringComparison.Ordinal) == true;
                    if (publishing) Interlocked.Increment(ref publicationNotifications);
                    if (stopBeforePublication ? publishing : p.CurrentPage == 40)
                        Volatile.Write(ref gaming, 1);
                }), control, interrupt.Token));
            try
            {
                await reachedPause.Task.WaitAsync(deadline.Token);
                if (stopBeforePublication)
                {
                    Assert.True(Volatile.Read(ref verificationReads) > 0);
                    Assert.Equal(1, Volatile.Read(ref publicationNotifications));
                }
                else
                {
                    Assert.Equal(0, Volatile.Read(ref verificationReads));
                    Assert.Equal(0, Volatile.Read(ref publicationNotifications));
                }

                Assert.Equal(40, StagedRows(Database, "kn_pdf_staging"));
                Assert.Single(stage.Search("ORIGINAL_PAGE_0040", KnowledgeSearchMode.Exact));
                Assert.Empty(stage.Search("REPLACEMENT_TEXT_PAGE_0040", KnowledgeSearchMode.Exact));
            }
            finally
            {
                interrupt.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing);
            }
        }

        using KnowledgeIndex reopened = Index();
        var pageRequests = new List<int>();
        int resumedReads = 0;
        reopened.PdfPageRequestedForTests = pageRequests.Add;
        reopened.PdfVerificationReadForTests = () => resumedReads++;
        IndexProgress completed = await reopened.IndexFolderAsync("corporate", Docs, ct: deadline.Token);
        Assert.Equal(1, completed.Indexed);
        Assert.Empty(pageRequests);
        Assert.True(resumedReads > 0);
        Assert.Empty(reopened.Search("ORIGINAL_PAGE_0040", KnowledgeSearchMode.Exact));
        Assert.Equal(40, Assert.Single(reopened.Search("REPLACEMENT_TEXT_PAGE_0040", KnowledgeSearchMode.Exact)).Position.Page);
        Assert.Equal((1, 41), reopened.Stats("corporate"));
        Assert.Equal(0, StagedRows(Database, "kn_pdf_staging"));
        Assert.Equal(0, StagedRows(Database, "kn_pdf_progress"));
    }

    [Fact]
    public async Task Enabling_opt_in_OCR_reindexes_only_missing_pages_with_exact_source_positions()
    {
        string path = MakePdf("mixed.pdf", 35, "MIXED_ECU", blankPage: 7);
        using (KnowledgeIndex initial = Index())
        {
            await initial.IndexFolderAsync("corporate", Docs);
            Assert.Empty(initial.Search("OCR_SERVICE_PAGE_0007"));
            Assert.Contains(initial.Problems("corporate"),
                p => p.Kind == "partial" && p.Reason.Contains("1 PDF page(s)"));
        }
        using KnowledgeIndex withOcr = Index(new ControlledOcr());
        IndexProgress updated = await withOcr.IndexFolderAsync("corporate", Docs);
        Assert.Equal(1, updated.Indexed);
        KnowledgeHit citation = Assert.Single(
            withOcr.Search("OCR_SERVICE_PAGE_0007", KnowledgeSearchMode.Exact));
        Assert.Equal(7, citation.Position.Page);
        Assert.DoesNotContain(withOcr.Problems("corporate"),
            p => p.Kind == "partial");
        Assert.True(File.Exists(path));
    }

    private sealed class RecoveringOcr : IOcrEngine
    {
        public bool Available { get; init; }
        public bool RecognizesText { get; init; }
        public IReadOnlySet<int>? DecodablePages { get; init; }
        public int ProbeCount { get; private set; }
        public List<int> Requested { get; } = [];
        public string Name => "synthetic-offline-ocr";
        public OcrAvailability CheckAvailability()
        {
            ProbeCount++;
            return new(Available, null, []);
        }

        public OcrPageResult RecognizeImage(string path, string? languageTag, CancellationToken ct) =>
            throw new InvalidOperationException("Only the PDF lane is expected.");

        public IReadOnlyList<OcrPageResult> RecognizePdfPages(string path, IReadOnlyList<int> pages,
            string? languageTag, CancellationToken ct)
        {
            Requested.AddRange(pages);
            return pages.Select(page =>
            {
                bool recognized = RecognizesText && (DecodablePages is null || DecodablePages.Contains(page));
                return new OcrPageResult(page,
                    recognized ? "RECOVERED_OCR_PAGE_" + page.ToString("D4") : string.Empty, recognized);
            }).ToArray();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restored_OCR_refreshes_an_unchanged_or_exact_renamed_paged_PDF(bool rename)
    {
        string path = MakePdf("recover.pdf", 18, "SYNTHETIC_LAYER", blankPage: 7);
        using (var initial = Index(new RecoveringOcr()))
        {
            Assert.Equal(1, (await initial.IndexFolderAsync("corporate", Docs)).Indexed);
            Assert.Empty(initial.Search("RECOVERED_OCR_PAGE_0007"));
            Assert.Contains(initial.Problems("corporate"), p => p.Kind == "partial");
        }

        if (rename) File.Move(path, Path.Combine(Docs, "renamed.pdf"));
        var ocr = new RecoveringOcr { Available = true, RecognizesText = true };
        using var recovered = Index(ocr);
        Assert.Equal(1, (await recovered.IndexFolderAsync("corporate", Docs)).Indexed);
        Assert.Equal(new[] { 7 }, ocr.Requested);
        Assert.Equal(7, Assert.Single(recovered.Search("RECOVERED_OCR_PAGE_0007", KnowledgeSearchMode.Exact)).Position.Page);
        Assert.Equal(18, Assert.Single(recovered.Search("SYNTHETIC_LAYER_PAGE_0018", KnowledgeSearchMode.Exact)).Position.Page);
        Assert.DoesNotContain(recovered.Problems("corporate"), p => p.Kind == "partial");
        Assert.Equal(1, ocr.ProbeCount);
        Assert.Equal(1, (await recovered.IndexFolderAsync("corporate", Docs)).Unchanged);
        Assert.Equal(1, ocr.ProbeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_OCR_recovery_retains_the_old_projection_under_the_live_name(bool rename)
    {
        string path = MakePdf("recover.pdf", 18, "SYNTHETIC_LAYER", blankPage: 7);
        long previousId;
        KnowledgeHit previousHit;
        using (var initial = Index(new RecoveringOcr()))
        {
            await initial.IndexFolderAsync("corporate", Docs);
            previousId = Assert.Single(initial.FindFiles("recover.pdf", ["corporate"])).Id;
            previousHit = Assert.Single(initial.Search("SYNTHETIC_LAYER_PAGE_0018", KnowledgeSearchMode.Exact));
        }

        string name = rename ? "renamed.pdf" : "recover.pdf";
        if (rename) File.Move(path, Path.Combine(Docs, name));
        var ocr = new RecoveringOcr { Available = true };
        using var recovered = Index(ocr);
        var result = await recovered.IndexFolderAsync("corporate", Docs);
        Assert.Equal(0, result.Indexed);
        Assert.Equal(new[] { 7 }, ocr.Requested);
        Assert.Equal(previousId, Assert.Single(recovered.FindFiles(name, ["corporate"])).Id);
        var after = Assert.Single(recovered.Search("SYNTHETIC_LAYER_PAGE_0018", KnowledgeSearchMode.Exact));
        Assert.Equal(previousHit.Position, after.Position);
        Assert.Equal(previousHit.Text, after.Text);
        Assert.Equal(previousHit.Citation.Replace("recover.pdf", name, StringComparison.Ordinal), after.Citation);
        Assert.Contains(recovered.Problems("corporate"), p => p.Kind == "partial" && p.RelativePath == name);
        Assert.Equal(0, StagedRows(Database, "kn_pdf_progress"));
    }

    [Fact]
    public async Task Legacy_unknown_OCR_witness_cannot_swap_an_existing_cited_page_for_other_pages()
    {
        MakePdf("recover.pdf", 18, "SYNTHETIC_LAYER", blankPage: 7, secondBlankPage: 8, thirdBlankPage: 9);
        using (var initial = Index(new RecoveringOcr
            { Available = true, RecognizesText = true, DecodablePages = new HashSet<int> { 7 } }))
        {
            await initial.IndexFolderAsync("corporate", Docs);
            Assert.Equal(7, Assert.Single(initial.Search("RECOVERED_OCR_PAGE_0007", KnowledgeSearchMode.Exact)).Position.Page);
        }
        using (var db = new SqliteConnection("Data Source=" + Database))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('kn_files') WHERE name='pdf_ocr_available';";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 1)
            {
                cmd.CommandText = "UPDATE kn_files SET pdf_ocr_available=NULL;";
                cmd.ExecuteNonQuery();
            }
        }

        var ocr = new RecoveringOcr
            { Available = true, RecognizesText = true, DecodablePages = new HashSet<int> { 8, 9 } };
        using var recovered = Index(ocr);
        Assert.Equal(1, (await recovered.IndexFolderAsync("corporate", Docs)).Unchanged);
        Assert.Equal(new[] { 7, 8, 9 }, ocr.Requested);
        Assert.Equal(7, Assert.Single(recovered.Search("RECOVERED_OCR_PAGE_0007", KnowledgeSearchMode.Exact)).Position.Page);
        Assert.Empty(recovered.Search("RECOVERED_OCR_PAGE_0008", KnowledgeSearchMode.Exact));
        Assert.Contains(recovered.Problems("corporate"), p => p.Kind == "partial" && p.Reason.Contains("2 PDF page(s)"));
    }

    [Fact]
    public async Task Watched_OCR_retry_cools_down_without_blocking_explicit_retry()
    {
        MakePdf("cooldown.pdf", 18, "SYNTHETIC_LAYER", blankPage: 7);
        using (var initial = Index(new RecoveringOcr()))
            await initial.IndexFolderAsync("corporate", Docs);

        using (var watched = Index(new RecoveringOcr { Available = true }))
        {
            Assert.Equal(1, (await watched.IndexWatchedFolderAsync("corporate", Docs)).Unchanged);
            Assert.Contains(watched.Problems("corporate"), p => p.Kind == "partial");
        }
        var ocr = new RecoveringOcr { Available = true, RecognizesText = true };
        using var reopened = Index(ocr);
        Assert.Equal(1, (await reopened.IndexWatchedFolderAsync("corporate", Docs)).Unchanged);
        Assert.Equal(0, ocr.ProbeCount);
        Assert.Empty(ocr.Requested);
        Assert.Equal(18, Assert.Single(reopened.Search("SYNTHETIC_LAYER_PAGE_0018", KnowledgeSearchMode.Exact)).Position.Page);
        Assert.Contains(reopened.Problems("corporate"), p => p.Kind == "partial");
        Assert.Equal(1, (await reopened.IndexFolderAsync("corporate", Docs)).Indexed);
        Assert.Equal(new[] { 7 }, ocr.Requested);
    }

    [Theory]
    [InlineData(-31)]
    [InlineData(60)]
    public async Task Watched_OCR_timestamp_expiry_and_future_clock_never_hold_a_partial_PDF_indefinitely(int minutes)
    {
        MakePdf("cooldown.pdf", 18, "SYNTHETIC_LAYER", blankPage: 7);
        using (var initial = Index(new RecoveringOcr()))
            await initial.IndexFolderAsync("corporate", Docs);
        using (var db = new SqliteConnection("Data Source=" + Database))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE kn_files SET pdf_ocr_last_unimproved_ticks=$ticks;";
            command.Parameters.AddWithValue("$ticks", DateTime.UtcNow.AddMinutes(minutes).Ticks);
            command.ExecuteNonQuery();
        }
        var ocr = new RecoveringOcr { Available = true, RecognizesText = true };
        using var reopened = Index(ocr);
        Assert.Equal(1, (await reopened.IndexWatchedFolderAsync("corporate", Docs)).Indexed);
        Assert.Equal(new[] { 7 }, ocr.Requested);
    }

    [Fact]
    public async Task Watched_OCR_cooldown_does_not_block_indexing_a_different_document_digest()
    {
        string path = MakePdf("cooldown.pdf", 18, "PREVIOUS_LAYER", blankPage: 7);
        using (var initial = Index(new RecoveringOcr()))
            await initial.IndexFolderAsync("corporate", Docs);
        using (var watched = Index(new RecoveringOcr { Available = true }))
            Assert.Equal(1, (await watched.IndexWatchedFolderAsync("corporate", Docs)).Unchanged);

        MakePdf("cooldown.pdf", 18, "REPLACED_LAYER", blankPage: 7);
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var ocr = new RecoveringOcr { Available = true, RecognizesText = true };
        using var reopened = Index(ocr);
        Assert.Equal(1, (await reopened.IndexWatchedFolderAsync("corporate", Docs)).Indexed);
        Assert.Equal(new[] { 7 }, ocr.Requested);
        Assert.Equal(18, Assert.Single(reopened.Search("REPLACED_LAYER_PAGE_0018", KnowledgeSearchMode.Exact)).Position.Page);
    }

    [Fact]
    public async Task An_available_but_genuinely_empty_PDF_page_does_not_force_each_rescan_to_retry()
    {
        MakePdf("recover.pdf", 18, "SYNTHETIC_LAYER", blankPage: 7);
        using (var initial = Index(new RecoveringOcr { Available = true }))
        {
            await initial.IndexFolderAsync("corporate", Docs);
        }
        var ocr = new RecoveringOcr { Available = true };
        using var after = Index(ocr);
        Assert.Equal(1, (await after.IndexFolderAsync("corporate", Docs)).Unchanged);
        Assert.Equal(0, ocr.ProbeCount);
        Assert.Empty(ocr.Requested);
    }

    [Fact]
    public async Task Paged_projection_keeps_the_exact_warning_on_reuse_touch_and_rename()
    {
        string path = MakePdf("mixed.pdf", 12, "PROJECTED_PDF", blankPage: 7);
        MakePdf("complete.pdf", 12, "COMPLETE_PDF");
        using KnowledgeIndex index = Index();
        await index.IndexFolderAsync("corporate", Docs);
        var original = Assert.Single(index.Problems("corporate"));
        var file = Assert.Single(index.FindFiles("mixed.pdf", ["corporate"]));
        Assert.Equal("partial", original.Kind);
        Assert.Equal(2, (await index.IndexFolderAsync("corporate", Docs)).Unchanged);
        Assert.Equal(original, Assert.Single(index.Problems("corporate")));

        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(2, (await index.IndexFolderAsync("corporate", Docs)).Unchanged);
        Assert.Equal(original, Assert.Single(index.Problems("corporate")));

        File.Move(path, Path.Combine(Docs, "renamed.pdf"));
        Assert.Equal(1, (await index.IndexFolderAsync("corporate", Docs)).Renamed);
        Assert.Equal(original with { RelativePath = "renamed.pdf" }, Assert.Single(index.Problems("corporate")));
        Assert.Equal(file.Id, Assert.Single(index.FindFiles("renamed.pdf", ["corporate"])).Id);
    }

    [Theory]
    [InlineData("12", "1", true)]
    [InlineData("12", "13", false)]
    [InlineData("12", "01", false)]
    [InlineData("12", "-1", false)]
    public async Task Legacy_paged_projection_requires_the_exact_prior_warning_format(string total, string empty, bool expected)
    {
        MakePdf("legacy.pdf", 12, "LEGACY_PROJECTION", blankPage: 7);
        using KnowledgeIndex index = Index();
        await index.IndexFolderAsync("corporate", Docs);
        using var db = new SqliteConnection("Data Source=" + Database);
        db.Open();
        using SqliteCommand cmd = db.CreateCommand();
        // Keep the fixture executable on the comparison commit, before the optional column existed.
        cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('kn_files') WHERE name='pdf_empty_pages';";
        bool hasTypedCount = Convert.ToInt32(cmd.ExecuteScalar()) == 1;
        cmd.CommandText = "UPDATE kn_files SET note=$note" + (hasTypedCount ? ",pdf_empty_pages=NULL;" : ";");
        cmd.Parameters.AddWithValue("$note", "PDF indexed across " + total + " pages, but " + empty
            + " page(s) have no readable text even after available opt-in OCR."
            + " Those pages are NOT searchable; no technical conclusion is inferred from them.");
        cmd.ExecuteNonQuery();

        Assert.Equal(1, (await index.IndexFolderAsync("corporate", Docs)).Unchanged);
        if (expected) Assert.Contains("1 PDF page(s)", Assert.Single(index.Problems("corporate")).Reason);
        else Assert.Empty(index.Problems("corporate"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Interrupted_folder_update_keeps_the_last_diagnostic_snapshot(bool cancel)
    {
        MakePdf("alpha.pdf", 4, "ALPHA_SOURCE", blankPage: 2);
        MakePdf("beta.pdf", 4, "BETA_SOURCE", blankPage: 3);
        using KnowledgeIndex index = Index();
        await index.IndexFolderAsync("corporate", Docs);
        await index.IndexFolderAsync("independent", Docs);
        var previous = index.Problems("corporate").OrderBy(p => p.RelativePath).ToArray();
        Assert.Equal(2, previous.Length);
        Assert.All(previous, p => Assert.Equal("partial", p.Kind));

        MakePdf("alpha.pdf", 5, "REPAIRED_ALPHA");
        MakePdf("beta.pdf", 5, "REPAIRED_BETA");
        using var cts = new CancellationTokenSource();
        var interrupt = new ImmediateProgress(p =>
        {
            if (p.State != "running" || p.FilesSeen != 2) return;
            if (cancel) cts.Cancel();
            else throw new SqliteException("synthetic full volume", 13);
        });
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => index.IndexFolderAsync("corporate", Docs, interrupt, ct: cts.Token));
        else
            Assert.True(KnowledgeIndex.IsIndexDiskFull(await Assert.ThrowsAsync<SqliteException>(
                () => index.IndexFolderAsync("corporate", Docs, interrupt, ct: cts.Token))));

        using KnowledgeIndex reopened = Index();
        Assert.Equal(previous, reopened.Problems("corporate").OrderBy(p => p.RelativePath).ToArray());
        Assert.Equal(1, (await reopened.IndexFolderAsync("corporate", Docs)).Unchanged);
        Assert.Empty(reopened.Problems("corporate"));
        Assert.Equal(previous, reopened.Problems("independent").OrderBy(p => p.RelativePath).ToArray());
    }

    [Fact]
    public async Task Failed_diagnostic_publication_rolls_back_the_source_replacement()
    {
        MakePdf("partial.pdf", 4, "BEFORE_REPAIR", blankPage: 2);
        using KnowledgeIndex index = Index();
        await index.IndexFolderAsync("corporate", Docs);
        var previous = Assert.Single(index.Problems("corporate"));
        MakePdf("partial.pdf", 5, "AFTER_REPAIR", blankPage: 2, secondBlankPage: 3);
        using var db = new SqliteConnection("Data Source=" + Database);
        db.Open();
        using SqliteCommand cmd = db.CreateCommand();
        cmd.CommandText = @"CREATE TRIGGER reject_second_snapshot BEFORE INSERT ON kn_problems
WHEN NEW.reason LIKE '2 PDF page(s)%'
BEGIN SELECT RAISE(ABORT, 'synthetic write refusal'); END;";
        cmd.ExecuteNonQuery();

        await Assert.ThrowsAsync<SqliteException>(() => index.IndexFolderAsync("corporate", Docs));
        using KnowledgeIndex reopened = Index();
        Assert.Equal(previous, Assert.Single(reopened.Problems("corporate")));
        Assert.NotEmpty(reopened.Search("AFTER_REPAIR_PAGE_0004", KnowledgeSearchMode.Exact));
    }

    private sealed class AmbiguousPageOcr : IOcrEngine
    {
        public string Name => "synthetic-ambiguous-page-ocr";
        public OcrAvailability CheckAvailability() => new(true, null, []);
        public OcrPageResult RecognizeImage(string path, string? languageTag, CancellationToken ct) =>
            throw new InvalidOperationException();
        public IReadOnlyList<OcrPageResult> RecognizePdfPages(
            string path, IReadOnlyList<int> pages, string? languageTag, CancellationToken ct)
        {
            Assert.Equal(new[] { 6, 7 }, pages);
            return
            [
                new(7, "UNIQUEORCHARD", true),
                new(6, "AMBIGUOUSREED", true),
                new(2, "UNREQUESTEDFERN", true),
                new(6, "", false)
            ];
        }
    }

    [Fact]
    public async Task Paged_OCR_keeps_exact_single_page_and_does_not_index_ambiguous_or_unrequested_results()
    {
        MakePdf("garden.pdf", 9, "SEED", blankPage: 6, secondBlankPage: 7);
        using var index = Index(new AmbiguousPageOcr());
        await index.IndexFolderAsync("corporate", Docs);
        Assert.Equal(7, Assert.Single(index.Search("UNIQUEORCHARD", KnowledgeSearchMode.Exact)).Position.Page);
        Assert.Empty(index.Search("AMBIGUOUSREED", KnowledgeSearchMode.Exact));
        Assert.Empty(index.Search("UNREQUESTEDFERN", KnowledgeSearchMode.Exact));
        Assert.Contains(index.Problems("corporate"),
            p => p.Kind == "partial" && p.Reason.Contains("1 PDF page(s)"));
    }

    private sealed class GamingProbeOcr : IOcrEngine
    {
        public string Name => "gaming-probe-ocr";
        public OcrAvailability CheckAvailability()
        {
            var refusal = new UnavailableDuringGamingException("Gaming Mode is active, so local ocr work is unavailable.");
            throw new OperationCanceledException(refusal.Message, refusal);
        }
        public OcrPageResult RecognizeImage(string path, string? languageTag, CancellationToken ct) => throw new InvalidOperationException();
        public IReadOnlyList<OcrPageResult> RecognizePdfPages(string path, IReadOnlyList<int> pages, string? languageTag, CancellationToken ct) =>
            throw new InvalidOperationException();
    }

    [Fact]
    public async Task A_Gaming_refused_OCR_probe_cancels_the_run_and_the_pdf_is_retried_with_OCR_afterwards()
    {
        MakePdf("probed-in-transition.pdf", 35, "GAME_ECU", blankPage: 7);
        using (KnowledgeIndex interrupted = Index(new GamingProbeOcr()))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => interrupted.IndexFolderAsync("corporate", Docs));
            // Never staged without OCR: no page was indexed as "no text" and the document is not reported complete.
            Assert.Empty(interrupted.Search("GAME_ECU_PAGE_0035"));
        }
        using KnowledgeIndex resumed = Index(new ControlledOcr());
        await resumed.IndexFolderAsync("corporate", Docs);
        Assert.Equal(7, Assert.Single(resumed.Search("OCR_SERVICE_PAGE_0007", KnowledgeSearchMode.Exact)).Position.Page);
    }

    [Fact]
    public void The_Windows_OCR_probe_is_refused_uncached_while_Gaming_is_active_and_the_refusal_is_recognised()
    {
        bool gaming = true;
        using var scope = new GamingChildScope("ocr", () => gaming, null);
        var engine = new WindowsOcrEngine();
        using (GamingChildGate.UseForCurrentFlow(scope))
        {
            OperationCanceledException first = Assert.Throws<OperationCanceledException>(() => engine.CheckAvailability());
            Assert.True(WindowsOcrEngine.IsGamingRefusal(first));
            Assert.IsType<UnavailableDuringGamingException>(first.InnerException);
            // Not cached as "unavailable": the next probe is refused for the same reason, not answered from a stale result.
            Assert.Throws<OperationCanceledException>(() => engine.CheckAvailability());
        }
        Assert.False(WindowsOcrEngine.IsGamingRefusal(new InvalidOperationException()));
    }

    [Fact]
    public async Task Changing_OCR_setting_discards_incompatible_incomplete_pdf_checkpoint()
    {
        MakePdf("mixed-pending.pdf", 35, "MIXED_ECU", blankPage: 7);
        using var cancel = new CancellationTokenSource();
        using (KnowledgeIndex initial = Index())
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                initial.IndexFolderAsync("corporate", Docs, new ImmediateProgress(p =>
                {
                    if (p.CurrentPage == 16) cancel.Cancel();
                }), null, cancel.Token));
        }
        Assert.Equal(1, StagedRows(Database, "kn_pdf_progress"));
        using KnowledgeIndex reconfigured = Index(new ControlledOcr());
        await reconfigured.IndexFolderAsync("corporate", Docs);
        Assert.Equal(7, Assert.Single(reconfigured.Search(
            "OCR_SERVICE_PAGE_0007", KnowledgeSearchMode.Exact)).Position.Page);
        Assert.Equal(0, StagedRows(Database, "kn_pdf_progress"));
    }

    [Fact]
    public async Task Existing_complete_corpus_stays_visible_until_modified_manual_is_committed()
    {
        string path = MakePdf("revision.pdf", 35, "OLD_DID");
        using KnowledgeIndex index = Index();
        await index.IndexFolderAsync("corporate", Docs);
        Assert.NotEmpty(index.Search("OLD_DID_PAGE_0035"));

        DateTime modified = File.GetLastWriteTimeUtc(path);
        MakePdf("revision.pdf", 35, "NEW_DID");
        File.SetLastWriteTimeUtc(path, modified.AddSeconds(5));

        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            index.IndexFolderAsync("corporate", Docs, new ImmediateProgress(p =>
            {
                if (p.CurrentPage == 16) cancellation.Cancel();
            }), null, cancellation.Token));
        Assert.NotEmpty(index.Search("OLD_DID_PAGE_0035"));
        Assert.Empty(index.Search("NEW_DID_PAGE_0035"));

        await index.IndexFolderAsync("corporate", Docs);
        Assert.Empty(index.Search("OLD_DID_PAGE_0035"));
        Assert.Equal(35, Assert.Single(index.Search("NEW_DID_PAGE_0035")).Position.Page);
    }

    [Fact]
    public async Task Source_removal_scrubs_incomplete_staged_PDF_text_without_touching_original()
    {
        string path = MakePdf("staged.pdf", 35, "PRIVATE_ECU");
        using KnowledgeIndex index = Index();
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            index.IndexFolderAsync("corporate", Docs, new ImmediateProgress(p =>
            {
                if (p.CurrentPage == 16) cancellation.Cancel();
            }), null, cancellation.Token));
        Assert.True(StagedRows(Database, "kn_pdf_staging") > 0);
        index.RemoveSource("corporate");
        Assert.Equal(0, StagedRows(Database, "kn_pdf_staging"));
        Assert.Equal(0, StagedRows(Database, "kn_pdf_progress"));
        Assert.True(File.Exists(path));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
