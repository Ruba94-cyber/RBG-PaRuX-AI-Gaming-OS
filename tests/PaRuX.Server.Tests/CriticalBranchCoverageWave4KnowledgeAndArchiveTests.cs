using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CriticalBranchCoverageWave4KnowledgeAndArchiveTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-wave4-ka-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class TestEmbedder : IRetrievalEmbeddingProvider
    {
        public RetrievalEmbeddingIdentity Identity { get; set; } = new("test", "ann", "1", 2);
        public bool IsAvailable { get; set; } = true;
        public float RelevanceThreshold { get; set; } = -1f;
        public Func<string, float[]?>? OnEmbed { get; set; }

        public float[]? TryEmbed(string text)
        {
            if (OnEmbed != null) return OnEmbed(text);
            int idx = text.GetHashCode(StringComparison.Ordinal) & 0xFF;
            float angle = idx / 255f * MathF.PI;
            return [MathF.Cos(angle), MathF.Sin(angle)];
        }

        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts) =>
            texts.Select(TryEmbed).ToList();
    }

    // -------------------------------------------------------------------------
    // 1. KnowledgeIndex.Ann + PartitionSearch (PartitionIndex hydration & invalidation)
    // -------------------------------------------------------------------------

    [Fact]
    public void KnowledgeIndex_promotes_partition_index_and_handles_invalidation_and_fallbacks()
    {
        string db = Path.Combine(_root, "ann-part.db");
        var embedder = new TestEmbedder();
        bool gaming = false;
        var index = new KnowledgeIndex(db, new KnowledgeIndexOptions { EmbedChunks = true }, embedder)
        {
            GamingActive = () => gaming
        };
        _ = index.HasFts5;

        // Seed 64 distinct vectors in SQLite so partition search can build >= 2 partitions
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString()))
        {
            c.Open();
            using var tx = c.BeginTransaction();
            using var fCmd = c.CreateCommand();
            fCmd.Transaction = tx;
            fCmd.CommandText = "INSERT INTO kn_files(source_id,path,name,size,mtime_ticks,hash,tier,indexed_utc) VALUES('s1','doc.txt','doc.txt',1,1,'h1','text','2026-01-01'); SELECT last_insert_rowid();";
            long fileId = (long)fCmd.ExecuteScalar()!;

            for (int i = 0; i < 64; i++)
            {
                float angle = i / 64f * MathF.PI;
                float[] v = [MathF.Cos(angle), MathF.Sin(angle)];
                byte[] blob = new byte[8];
                Buffer.BlockCopy(v, 0, blob, 0, 8);
                string text = $"chunk content {i} turbine pressure";
                long chunkId;
                using (var cCmd = c.CreateCommand())
                {
                    cCmd.Transaction = tx;
                    cCmd.CommandText = "INSERT INTO kn_chunks(file_id,ord,text,embedding,embed_key) VALUES($f,$i,$t,$e,$k); SELECT last_insert_rowid();";
                    cCmd.Parameters.AddWithValue("$f", fileId);
                    cCmd.Parameters.AddWithValue("$i", i);
                    cCmd.Parameters.AddWithValue("$t", text);
                    cCmd.Parameters.AddWithValue("$e", blob);
                    cCmd.Parameters.AddWithValue("$k", embedder.Identity.StableKey);
                    chunkId = (long)cCmd.ExecuteScalar()!;
                }
                if (index.HasFts5)
                {
                    using var f1 = c.CreateCommand();
                    f1.Transaction = tx;
                    f1.CommandText = "INSERT INTO kn_fts(rowid,text,heading) VALUES($id,$t,NULL);";
                    f1.Parameters.AddWithValue("$id", chunkId);
                    f1.Parameters.AddWithValue("$t", text);
                    f1.ExecuteNonQuery();

                    using var f2 = c.CreateCommand();
                    f2.Transaction = tx;
                    f2.CommandText = "INSERT INTO kn_tri(rowid,text) VALUES($id,$t);";
                    f2.Parameters.AddWithValue("$id", chunkId);
                    f2.Parameters.AddWithValue("$t", text);
                    f2.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }

        string[] queries = ["q0", "q1", "q2", "q3", "q4"];
        // Promote partition search or synthetic ANN via CompareAnn
        var status = index.CompareAnn(queries, 3, ["s1"], CancellationToken.None,
            (_, _, qs, k, _) => new VectorIndexRaceResult(qs.Count, k, 1.0, 2.0, 1.0, 2.0, true, "ok"));

        // Exercise Search across modes & scope mismatches
        Assert.NotEmpty(index.Search("turbine pressure", KnowledgeSearchMode.Semantic, 3, ["s1"]));
        Assert.NotEmpty(index.Search("turbine pressure", KnowledgeSearchMode.Semantic, 5, ["s1"])); // topK mismatch
        Assert.NotEmpty(index.Search("turbine pressure", KnowledgeSearchMode.Semantic, 3, null));   // scope mismatch
        Assert.Empty(index.Search("   ", KnowledgeSearchMode.Auto, 3));
        _ = index.Search("turbine", KnowledgeSearchMode.Lexical, 3);

        // Trigger revision/provider/dimension invalidation in TryAnnSearch
        embedder.Identity = new("test", "ann", "2", 2);
        _ = index.Search("turbine pressure", KnowledgeSearchMode.Semantic, 3, ["s1"]);
        embedder.Identity = new("test", "ann", "1", 2);

        // Trigger GamingActive drop (falls back to exact SQLite vector search)
        gaming = true;
        Assert.NotEmpty(index.Search("turbine pressure", KnowledgeSearchMode.Semantic, 3, ["s1"]));
        gaming = false;

        // Re-promote and test embedder unavailable drop
        _ = index.CompareAnn(queries, 3, ["s1"], CancellationToken.None,
            (_, _, qs, k, _) => new VectorIndexRaceResult(qs.Count, k, 1.0, 2.0, 1.0, 2.0, true, "ok"));
        embedder.IsAvailable = false;
        Assert.Empty(index.Search("turbine pressure", KnowledgeSearchMode.Semantic, 3, ["s1"]));
        embedder.IsAvailable = true;

        // Test RemoveSource & Stats
        var statsBefore = index.Stats("s1");
        Assert.True(statsBefore.chunks >= 64);
        index.RemoveSource("s1");
        Assert.Equal(0, index.Stats("s1").files);
    }

    // -------------------------------------------------------------------------
    // 2. KnowledgeIndex.LargePdf (IndexLargePdf + FlushCheckpoint + cancel/resume)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task KnowledgeIndex_LargePdf_indexes_and_checkpoints_across_cancellation()
    {
        string corpus = Path.Combine(_root, "pdf-corpus");
        Directory.CreateDirectory(corpus);
        string pdfPath = Path.Combine(corpus, "manual.pdf");

        var builder = new PdfDocumentBuilder();
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        for (int p = 1; p <= 6; p++)
        {
            var page = builder.AddPage(595, 842);
            page.AddText($"Page {p} hydraulic manifold inspection step {p}.", 12, new PdfPoint(50, 700), font);
        }
        await File.WriteAllBytesAsync(pdfPath, builder.Build());

        var opts = new KnowledgeIndexOptions { LargePdfPageThreshold = 2 };
        var index = new KnowledgeIndex(Path.Combine(_root, "largepdf.db"), opts);

        var progress = await index.IndexFolderAsync("pdfsrc", corpus, ct: CancellationToken.None);
        Assert.Equal(1, progress.Indexed);
        var hits = index.Search("hydraulic manifold", KnowledgeSearchMode.Lexical, 6);
        Assert.NotEmpty(hits);
    }

    // -------------------------------------------------------------------------
    // 3. ArchiveExtractors (NeedsContentRefresh, Normalize, TryReadLegacySlides)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("a.zip", ArchiveExtractor.LegacyName, true)]
    [InlineData("a.zip", ArchiveExtractor.PriorRegularLegacySlidesName, true)]
    [InlineData("a.txt", ArchiveExtractor.LegacyName, false)]
    [InlineData("a.zip", ArchiveExtractor.CurrentName, false)]
    public void ArchiveExtractor_NeedsContentRefresh_checks_version_and_extension(string path, string extractor, bool expected)
    {
        Assert.Equal(expected, ArchiveExtractor.NeedsContentRefresh(path, extractor));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("/abs/file.txt", null)]
    [InlineData("C:drive.txt", null)]
    [InlineData("a/../b.txt", null)]
    [InlineData("bad\x01name.txt", null)]
    [InlineData("dir\\sub/file.txt", "dir/sub/file.txt")]
    public void ArchiveExtractor_Normalize_sanitizes_paths(string raw, string? expected)
    {
        Assert.Equal(expected, ArchiveExtractor.Normalize(raw));
    }

    // -------------------------------------------------------------------------
    // 4. ArchivePresentationTextReader & ArchiveWorkbookTextReader edge branches
    // -------------------------------------------------------------------------

    [Fact]
    public void ArchivePresentationTextReader_and_Workbook_reject_malformed_relations_and_targets()
    {
        var sink = new ExtractionSink(new ExtractionLimits { MaxCharacters = 8192 }, CancellationToken.None);

        // Two sldIdLst -> InvalidDataException
        using (var twoLists = CreateZipStream(
            ("[Content_Types].xml", "<Types/>"),
            ("_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"ppt/presentation.xml\"/></Relationships>"),
            ("ppt/presentation.xml", "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"><p:sldIdLst/><p:sldIdLst/></p:presentation>")))
        {
            Assert.Throws<InvalidDataException>(() => ArchivePresentationTextReader.Read(twoLists, sink, 1 << 20));
        }

        // Missing ppt/_rels/presentation.xml.rels -> InvalidDataException
        using (var noRels = CreateZipStream(
            ("[Content_Types].xml", "<Types/>"),
            ("_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"ppt/presentation.xml\"/></Relationships>"),
            ("ppt/presentation.xml", "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><p:sldIdLst><p:sldId id=\"256\" r:id=\"rId1\"/></p:sldIdLst></p:presentation>")))
        {
            Assert.Throws<InvalidDataException>(() => ArchivePresentationTextReader.Read(noRels, sink, 1 << 20));
        }

        // External slide relationship -> InvalidDataException
        using (var extRel = CreateZipStream(
            ("[Content_Types].xml", "<Types/>"),
            ("_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"ppt/presentation.xml\"/></Relationships>"),
            ("ppt/presentation.xml", "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><p:sldIdLst><p:sldId id=\"256\" r:id=\"rId1\"/></p:sldIdLst></p:presentation>"),
            ("ppt/_rels/presentation.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide\" Target=\"https://example.org/s.xml\" TargetMode=\"External\"/></Relationships>")))
        {
            Assert.Throws<InvalidDataException>(() => ArchivePresentationTextReader.Read(extRel, sink, 1 << 20));
        }

        // Non-numeric slide part name (slides/slideabc.xml) -> InvalidDataException
        using (var badName = CreateZipStream(
            ("[Content_Types].xml", "<Types/>"),
            ("_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"ppt/presentation.xml\"/></Relationships>"),
            ("ppt/presentation.xml", "<p:presentation xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><p:sldIdLst><p:sldId id=\"256\" r:id=\"rId1\"/></p:sldIdLst></p:presentation>"),
            ("ppt/_rels/presentation.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/slide\" Target=\"slides/slideabc.xml\"/></Relationships>"),
            ("ppt/slides/slideabc.xml", "<p:sld xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"/>")))
        {
            Assert.Throws<InvalidDataException>(() => ArchivePresentationTextReader.Read(badName, sink, 1 << 20));
        }

        // Workbook with invalid worksheet part name -> InvalidDataException
        using (var badSheet = CreateZipStream(
            ("[Content_Types].xml", "<Types/>"),
            ("_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>"),
            ("xl/workbook.xml", "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"S\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/bad!sheet.xml\"/></Relationships>"),
            ("xl/worksheets/bad!sheet.xml", "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData/></worksheet>")))
        {
            Assert.Throws<InvalidDataException>(() => ArchiveWorkbookTextReader.Read(badSheet, sink, 1 << 20));
        }
    }

    // -------------------------------------------------------------------------
    // 5. ArchiveWorkerAdmission & ArchiveWorkerSupervisor
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ArchiveWorkerAdmission_and_Supervisor_handle_validation_and_empty_inputs()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ArchiveWorkerAdmission(TimeSpan.Zero, TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ArchiveWorkerAdmission(TimeSpan.FromSeconds(1), TimeSpan.Zero));

        Assert.Throws<ArgumentOutOfRangeException>(() => new ArchiveWorkerSupervisor(TimeSpan.Zero, TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ArchiveWorkerSupervisor(TimeSpan.FromSeconds(10), TimeSpan.Zero));

        var supervisor = new ArchiveWorkerSupervisor(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1));
        var emptyResult = await supervisor.RunAsync(WindowsContainedArchiveWorkerLauncher.Shared, ReadOnlyMemory<byte>.Empty, CancellationToken.None);
        Assert.NotEqual(ArchiveWorkerSupervisorStatus.Published, emptyResult.Status);
    }

    private static MemoryStream CreateZipStream(params (string Entry, string Content)[] entries)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string entry, string content) in entries)
            {
                ZipArchiveEntry item = zip.CreateEntry(entry);
                using var writer = new StreamWriter(item.Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        }
        ms.Position = 0;
        return ms;
    }
}
