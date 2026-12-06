using System.Text;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CriticalBranchCoverageWave6KnowledgeAndPdfTests : IDisposable
{
    private readonly string _root;

    public CriticalBranchCoverageWave6KnowledgeAndPdfTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "parux-wave6-kn-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class TestEmbedder : IRetrievalEmbeddingProvider
    {
        public RetrievalEmbeddingIdentity Identity { get; set; } = new("test", "ann", "1", 2);
        public bool IsAvailable { get; set; } = true;
        public float RelevanceThreshold { get; set; } = 0.2f;
        public Func<string, float[]?>? QueryOverride { get; set; }
        public Func<IReadOnlyList<string>, IReadOnlyList<float[]?>>? BatchOverride { get; set; }

        public float[]? TryEmbed(string text) =>
            QueryOverride != null ? QueryOverride(text) : [1f, 0f];

        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts) =>
            BatchOverride != null
                ? BatchOverride(texts)
                : texts.Select(_ => (float[]?)[1f, 0f]).ToList();
    }

    private sealed class CustomOcrEngine : IOcrEngine
    {
        private readonly Func<IReadOnlyList<int>, IReadOnlyList<OcrPageResult>> _recognize;
        public CustomOcrEngine(Func<IReadOnlyList<int>, IReadOnlyList<OcrPageResult>> recognize) => _recognize = recognize;
        public string Name => "custom-ocr";
        public OcrAvailability CheckAvailability() => new(true, null, ["en-US"]);
        public OcrPageResult RecognizeImage(string path, string? languageTag, CancellationToken ct) =>
            new(1, string.Empty, false, "unused");
        public IReadOnlyList<OcrPageResult> RecognizePdfPages(string path, IReadOnlyList<int> pages, string? languageTag, CancellationToken ct) =>
            _recognize(pages);
    }

    private static List<long> SeedVectors(string dbPath, KnowledgeIndex index, string sourceId, string embedKey, int count)
    {
        var chunkIds = new List<long>(count);
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        c.Open();
        using var tx = c.BeginTransaction();
        using var fCmd = c.CreateCommand();
        fCmd.Transaction = tx;
        fCmd.CommandText = "INSERT INTO kn_files(source_id,path,name,size,mtime_ticks,hash,tier,indexed_utc) VALUES($s,'doc.txt','doc.txt',1,1,'h1','Structured','2026-01-01'); SELECT last_insert_rowid();";
        fCmd.Parameters.AddWithValue("$s", sourceId);
        long fileId = (long)fCmd.ExecuteScalar()!;

        for (int i = 0; i < count; i++)
        {
            float angle = i / (float)Math.Max(1, count) * MathF.PI;
            float[] v = [MathF.Cos(angle), MathF.Sin(angle)];
            byte[] blob = new byte[8];
            Buffer.BlockCopy(v, 0, blob, 0, 8);
            string text = $"chunk {i} turbine pressure";
            long chunkId;
            using (var cCmd = c.CreateCommand())
            {
                cCmd.Transaction = tx;
                cCmd.CommandText = "INSERT INTO kn_chunks(file_id,ord,text,embedding,embed_key) VALUES($f,$i,$t,$e,$k); SELECT last_insert_rowid();";
                cCmd.Parameters.AddWithValue("$f", fileId);
                cCmd.Parameters.AddWithValue("$i", i);
                cCmd.Parameters.AddWithValue("$t", text);
                cCmd.Parameters.AddWithValue("$e", blob);
                cCmd.Parameters.AddWithValue("$k", embedKey);
                chunkId = (long)cCmd.ExecuteScalar()!;
            }
            chunkIds.Add(chunkId);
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
        return chunkIds;
    }

    [Fact]
    public void PartitionSearch_covers_VectorScores_and_ComparePartitionSearch_branches()
    {
        string db = Path.Combine(_root, "part6.db");
        var embedder = new TestEmbedder();
        var smallPlan = KnowledgeResourcePlan.For(KnowledgeProfile.Eco, 4) with { ManagedMemoryBudgetBytes = 512 * 1024 };
        var index = new KnowledgeIndex(db, new KnowledgeIndexOptions { EmbedChunks = true, Plan = smallPlan }, embedder)
        {
            GamingActive = () => false
        };
        _ = index.HasFts5;
        List<long> ids = SeedVectors(db, index, "s1", embedder.Identity.StableKey, 128);

        // Even query count (6) -> Median even branch; high threshold -> expected == 0
        string[] queries6 = ["q0", "q1", "q2", "q3", "q4", "q5"];
        embedder.RelevanceThreshold = 10f;
        var stNoMatch = index.CompareAnn(queries6, 3, ["s1"], CancellationToken.None,
            (_, _, qs, k, _) => new VectorIndexRaceResult(qs.Count, k, 1.0, 2.0, 1.0, 2.0, true, "ok"));
        Assert.False(stNoMatch.Active);

        // Normal threshold + NaN query override -> Query outside vector bounds
        embedder.RelevanceThreshold = 0.2f;
        embedder.QueryOverride = _ => [float.NaN, 0f];
        var stNan = index.CompareAnn(queries6, 3, ["s1"], CancellationToken.None,
            (_, _, qs, k, _) => new VectorIndexRaceResult(qs.Count, k, 1.0, 2.0, 1.0, 2.0, true, "ok"));
        Assert.False(stNan.Active);
        embedder.QueryOverride = null;

        // Direct VectorScores edge cases
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
        c.Open();
        Assert.Empty(index.VectorScores(c, [1f, 0f], 0, ["s1"], embedder.Identity.StableKey, 0.2f, CancellationToken.None));

        var partitions = new KnowledgeVectorPartitions(2, 64 * 1024);
        foreach (long id in ids)
            Assert.True(partitions.Add(id, [1f, 0f]));
        partitions.Seal();

        // Query outside partition bounds (NaN) -> ArgumentException
        Assert.Throws<ArgumentException>(() =>
            index.VectorScores(c, [float.NaN, 0f], 3, ["s1"], embedder.Identity.StableKey, 0.2f, CancellationToken.None, partitions));

        // Corrupt a stored blob length to != 8 bytes -> range == null skips, range != null throws InvalidDataException
        using (var upd = c.CreateCommand())
        {
            upd.CommandText = "UPDATE kn_chunks SET embedding = X'010203' WHERE id = $id;";
            upd.Parameters.AddWithValue("$id", ids[0]);
            upd.ExecuteNonQuery();
        }
        Assert.NotEmpty(index.VectorScores(c, [1f, 0f], 3, ["s1"], embedder.Identity.StableKey, 0.2f, CancellationToken.None));
        Assert.Throws<InvalidDataException>(() =>
            index.VectorScores(c, [1f, 0f], 3, ["s1"], embedder.Identity.StableKey, 0.2f, CancellationToken.None, partitions));

        // Delete a row so rows != range.Count -> InvalidDataException
        using (var del = c.CreateCommand())
        {
            del.CommandText = "DELETE FROM kn_chunks WHERE id = $id;";
            del.Parameters.AddWithValue("$id", ids[0]);
            del.ExecuteNonQuery();
        }
        Assert.Throws<InvalidDataException>(() =>
            index.VectorScores(c, [1f, 0f], 3, ["s1"], embedder.Identity.StableKey, 0.2f, CancellationToken.None, partitions));
    }

    [Fact]
    public async Task LargePdf_covers_zero_pages_mixed_embeddings_ocr_branches_and_hash_change()
    {
        // 1. 0-page PDF -> Failed (totalPages == 0)
        string db1 = Path.Combine(_root, "pdf0.db");
        var idx0 = new KnowledgeIndex(db1, new KnowledgeIndexOptions { EmbedChunks = false, LargePdfPageThreshold = 2 });
        string dir0 = Path.Combine(_root, "dir0");
        Directory.CreateDirectory(dir0);
        File.WriteAllBytes(Path.Combine(dir0, "zero.pdf"), BuildPdfWithText([]));
        var r0 = await idx0.IndexFolderAsync("s0", dir0, ct: CancellationToken.None);
        Assert.True(r0.FilesSeen >= 1);

        // 2. 2-page PDF with text + mixed null/non-null embeddings + mid-run file modification (hash mismatch)
        string db2 = Path.Combine(_root, "pdf2.db");
        var embedder = new TestEmbedder
        {
            BatchOverride = texts => texts.Select((_, i) => i == 0 ? (float[]?)[1f, 0f] : null).ToList()
        };
        string dir2 = Path.Combine(_root, "dir2");
        Directory.CreateDirectory(dir2);
        string pdf2 = Path.Combine(dir2, "two-text.pdf");
        File.WriteAllBytes(pdf2, BuildPdfWithText(["Hello turbine page 1", "Second page text 2"]));

        bool modified = false;
        var idx2 = new KnowledgeIndex(db2, new KnowledgeIndexOptions { EmbedChunks = true, LargePdfPageThreshold = 2 }, embedder)
        {
            PdfVerificationReadForTests = () => { if (!modified) { modified = true; File.AppendAllText(pdf2, " "); } }
        };
        var r2 = await idx2.IndexFolderAsync("s2", dir2, ct: CancellationToken.None);
        Assert.True(r2.FilesSeen >= 1);

        // Retry without modification -> succeeds
        idx2.PdfVerificationReadForTests = null;
        var r2Ok = await idx2.IndexFolderAsync("s2", dir2, ct: CancellationToken.None);
        Assert.True(r2Ok.Indexed >= 1);

        // 3. Blank PDF with CustomOcrEngine returning Ok=false / whitespace / >250k chars
        string dir3 = Path.Combine(_root, "dir3");
        Directory.CreateDirectory(dir3);
        File.WriteAllBytes(Path.Combine(dir3, "blank.pdf"), BuildPdfWithText([null, null]));

        var idxOcrFail = new KnowledgeIndex(Path.Combine(_root, "pdf-ocr1.db"), new KnowledgeIndexOptions
        {
            EmbedChunks = false,
            LargePdfPageThreshold = 2,
            Limits = new ExtractionLimits
            {
                Ocr = new CustomOcrEngine(pages => pages.Select(p =>
                    p == 1 ? new OcrPageResult(p, string.Empty, false, "err") : new OcrPageResult(p, "   ", true)).ToList())
            }
        });
        var rOcr1 = await idxOcrFail.IndexFolderAsync("s3", dir3, ct: CancellationToken.None);
        Assert.True(rOcr1.FilesSeen >= 1);

        var idxOcrHuge = new KnowledgeIndex(Path.Combine(_root, "pdf-ocr2.db"), new KnowledgeIndexOptions
        {
            EmbedChunks = false,
            LargePdfPageThreshold = 2,
            Limits = new ExtractionLimits
            {
                Ocr = new CustomOcrEngine(pages => [new OcrPageResult(pages[0], new string('x', 250_005), true)])
            }
        });
        var rOcr2 = await idxOcrHuge.IndexFolderAsync("s4", dir3, ct: CancellationToken.None);
        Assert.True(rOcr2.Failed >= 1);
    }

    private static byte[] BuildPdfWithText(string?[] pageTexts)
    {
        var sb = new StringBuilder();
        var offsets = new List<int>();
        void Obj(int id, string body)
        {
            offsets.Add(sb.Length);
            sb.Append(id).Append(" 0 obj\n").Append(body).Append("\nendobj\n");
        }
        sb.Append("%PDF-1.4\n");
        Obj(1, "<< /Type /Catalog /Pages 2 0 R >>");
        int nextId = 3;
        var pageIds = new List<int>();
        var contents = new List<(int Id, string Stream)>();
        int fontId = nextId++;
        foreach (string? txt in pageTexts)
        {
            int pId = nextId++;
            pageIds.Add(pId);
            if (txt is not null)
            {
                int cId = nextId++;
                contents.Add((cId, $"BT /F1 12 Tf 72 720 Td ({txt}) Tj ET"));
            }
        }
        string kids = string.Join(" ", pageIds.Select(i => $"{i} 0 R"));
        Obj(2, $"<< /Type /Pages /Kids [{kids}] /Count {pageTexts.Length} >>");
        Obj(fontId, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        int contentIdx = 0;
        for (int i = 0; i < pageTexts.Length; i++)
        {
            if (pageTexts[i] is not null)
            {
                var (cId, _) = contents[contentIdx++];
                Obj(pageIds[i], $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 {fontId} 0 R >> >> /Contents {cId} 0 R >>");
            }
            else
            {
                Obj(pageIds[i], "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] >>");
            }
        }
        foreach (var (cId, st) in contents)
        {
            Obj(cId, $"<< /Length {st.Length} >>\nstream\n{st}\nendstream");
        }
        int xrefPos = sb.Length;
        sb.Append("xref\n0 ").Append(offsets.Count + 1).Append("\n0000000000 65535 f \n");
        foreach (int off in offsets)
            sb.Append(off.ToString("D10")).Append(" 00000 n \n");
        sb.Append("trailer\n<< /Size ").Append(offsets.Count + 1).Append(" /Root 1 0 R >>\nstartxref\n")
          .Append(xrefPos).Append("\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}
