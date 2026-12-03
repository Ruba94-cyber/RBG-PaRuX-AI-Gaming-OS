using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;
using Xunit.Abstractions;

namespace PaRuX.Server.Tests;

// Run explicitly with PARUX_LARGE_PDF_BENCHMARK_PAGES=30000 and a detailed console logger.
// This is a local parser/index observation, not a Corporate package, OCR, hardware or SLA gate.
public sealed class KnowledgeLargePdfBenchmarkTests(ITestOutputHelper output)
{
    internal const string OptIn = "PARUX_LARGE_PDF_BENCHMARK_PAGES";
    private const int CheckpointPages = 16;
    private const long MinimumDiskBytes = 450L * 1024 * 1024;
    private const long MaxPdfBytes = 64L * 1024 * 1024;
    private const long MaxProcessWorkingSet = 1024L * 1024 * 1024;
    private const string SourceId = "synthetic-paged-pdf";

    [LargePdfBenchmarkFact, Trait("Category", "OptInLargeCorpus")]
    public async Task Text_layer_checkpoint_reopens_and_publishes_all_cited_pages_once()
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable(OptIn), NumberStyles.None, CultureInfo.InvariantCulture,
            out int pages) || pages is < 512 or > 30_000)
            throw new InvalidOperationException($"{OptIn} must be an integer from 512 to 30000.");

        using var machine = Process.GetCurrentProcess();
        string temp = Path.GetTempPath();
        void CheckResources()
        {
            if (new DriveInfo(Path.GetPathRoot(temp)!).AvailableFreeSpace < MinimumDiskBytes)
                throw new IOException("Synthetic large-PDF benchmark stopped: less than 450 MiB free.");
            machine.Refresh();
            if (machine.WorkingSet64 > MaxProcessWorkingSet)
                throw new InsufficientMemoryException("Synthetic large-PDF benchmark stopped: test process exceeds 1 GiB working set.");
        }
        CheckResources();
        string root = Directory.CreateTempSubdirectory("parux-paged-pdf-benchmark-").FullName;
        try
        {
            string docs = Directory.CreateDirectory(Path.Combine(root, "docs")).FullName;
            string pdf = Path.Combine(docs, "synthetic-manual.pdf");
            string db = Path.Combine(root, "knowledge.db");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var elapsed = Stopwatch.StartNew();
            Generate(pdf, pages, CheckResources);
            long generatedMs = elapsed.ElapsedMilliseconds;
            long fileBytes = new FileInfo(pdf).Length;
            Assert.InRange(fileBytes, 257, MaxPdfBytes);
            string hash = Hash(pdf);
            output.WriteLine($"input pages={pages} bytes={fileBytes} sha256={hash} generated_ms={generatedMs}");
            int interruptionPage = (pages / 2 / CheckpointPages) * CheckpointPages;
            int firstResumedPage = 0;
            long interruptedMs, resumedMs;
            var options = new KnowledgeIndexOptions
            {
                MaxFileBytes = 256,
                Limits = ExtractionLimits.Default with { MaxCharacters = 100, Ocr = null },
                EmbedChunks = false
            };

            using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
            using (var first = new KnowledgeIndex(db, options))
            {
                elapsed.Restart();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.IndexFolderAsync(SourceId, docs,
                    Progress(p =>
                    {
                        if (p.CurrentPage == interruptionPage) cancel.Cancel();
                    }), null, cancel.Token));
                interruptedMs = elapsed.ElapsedMilliseconds;
                Assert.Equal(interruptionPage + 1, Scalar(db, "SELECT next_page FROM kn_pdf_progress;"));
                Assert.Equal(interruptionPage, Scalar(db, "SELECT COUNT(*) FROM kn_pdf_staging;"));
                Assert.Empty(first.Search(Marker(1), KnowledgeSearchMode.Exact, sourceIds: [SourceId]));
            }
            output.WriteLine($"interrupted page={interruptionPage} next_page={interruptionPage + 1} stage_rows={interruptionPage} searchable=false elapsed_ms={interruptedMs}");

            using (var reopened = new KnowledgeIndex(db, options))
            {
                elapsed.Restart();
                IndexProgress result = await reopened.IndexFolderAsync(SourceId, docs, Progress(p =>
                {
                    if (p.CurrentPage is not int page) return;
                    Assert.Equal(pages, p.TotalPages);
                    if (firstResumedPage == 0) firstResumedPage = page;
                    if (page % 4096 == 0 || page == pages)
                        output.WriteLine($"resumed_commit page={page}/{pages} elapsed_ms={elapsed.ElapsedMilliseconds}");
                }), null, timeout.Token);
                resumedMs = elapsed.ElapsedMilliseconds;
                Assert.Equal(1, result.Indexed);
                Assert.Equal(interruptionPage + CheckpointPages, firstResumedPage);
                Assert.Equal((1, pages + 1), reopened.Stats(SourceId)); // One file-name chunk as well as one text chunk per page.
                Assert.Equal(pages, Scalar(db, "SELECT COUNT(*) FROM kn_chunks WHERE page IS NOT NULL;"));
                Assert.Equal(pages, Scalar(db, "SELECT COUNT(DISTINCT page) FROM kn_chunks;"));
                Assert.Equal(0, Scalar(db, "SELECT COUNT(*) FROM kn_pdf_progress;"));
                Assert.Equal(0, Scalar(db, "SELECT COUNT(*) FROM kn_pdf_staging;"));
                Assert.Equal(hash, Assert.Single(reopened.FindFiles(Path.GetFileName(pdf), [SourceId])).Hash,
                    ignoreCase: true);

                foreach (int page in new[] { 1, pages / 2, pages })
                {
                    KnowledgeHit hit = Assert.Single(reopened.Search(Marker(page), KnowledgeSearchMode.Exact, sourceIds: [SourceId]));
                    Assert.Equal(page, hit.Position.Page);
                    Assert.Equal(Path.GetFileName(pdf), hit.FileName);
                    Assert.Contains(Marker(page), hit.Text, StringComparison.Ordinal);
                    Assert.Contains("p. " + page.ToString(CultureInfo.InvariantCulture), hit.Citation, StringComparison.Ordinal);
                    output.WriteLine($"exact_match marker={Marker(page)} page={hit.Position.Page}");
                }

                IndexProgress unchanged = await reopened.IndexFolderAsync(SourceId, docs, ct: timeout.Token);
                Assert.Equal(1, unchanged.Unchanged);
                Assert.Equal((1, pages + 1), reopened.Stats(SourceId));
            }
            Assert.Equal(hash, Hash(pdf));
            machine.Refresh();
            output.WriteLine($"published pages={pages} chunks={pages + 1} first_resumed_page={firstResumedPage} " +
                $"index_before_cancel_ms={interruptedMs} index_resume_ms={resumedMs} " +
                $"process_peak_working_set_bytes={machine.PeakWorkingSet64} ocr=off embeddings=off native_corporate=not_run");

            void RequireCheckpointResources(IndexProgress p)
            {
                if (p.CurrentPage is int page && page % 512 == 0) CheckResources();
            }

            Milestone Progress(Action<IndexProgress> next) => new(p =>
            {
                RequireCheckpointResources(p);
                next(p);
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class Milestone(Action<IndexProgress> callback) : IProgress<IndexProgress>
    {
        public void Report(IndexProgress value) => callback(value);
    }

    private static void Generate(string path, int pages, Action checkResources)
    {
        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        for (int page = 1; page <= pages; page++)
        {
            if (page % 512 == 0) checkResources();
            builder.AddPage(595, 842).AddText(Marker(page) + " Synthetic archive calibration datum",
                12, new PdfPoint(45, 740), font);
        }
        checkResources();
        File.WriteAllBytes(path, builder.Build());
    }

    private static string Marker(int page) => "PARUX_PAGED_" + page.ToString("D5", CultureInfo.InvariantCulture);

    private static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private static int Scalar(string path, string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        using SqliteCommand command = db.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}

[AttributeUsage(AttributeTargets.Method)]
internal sealed class LargePdfBenchmarkFactAttribute : FactAttribute
{
    public LargePdfBenchmarkFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(KnowledgeLargePdfBenchmarkTests.OptIn)))
            Skip = $"Synthetic large-corpus benchmark is opt-in. Set {KnowledgeLargePdfBenchmarkTests.OptIn}=30000.";
    }
}
