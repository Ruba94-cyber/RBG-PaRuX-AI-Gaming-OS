using System.Text;
using Microsoft.Data.Sqlite;
using PaRuX.Server.Knowledge;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CriticalBranchCoverageWave5KnowledgeTests : IDisposable
{
    private readonly string _root;

    public CriticalBranchCoverageWave5KnowledgeTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "parux-wave5-kn-" + Guid.NewGuid().ToString("N")[..8]);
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

    private sealed class TestReranker : IRetrievalRerankerProvider
    {
        public RetrievalRerankerIdentity Identity => new("test", "rerank", "1");
        public bool IsAvailable { get; set; } = true;
        public Func<string, IReadOnlyList<string>, IReadOnlyList<float?>>? ScoreOverride { get; set; }

        public IReadOnlyList<float?> TryScoreBatch(string query, IReadOnlyList<string> documents) =>
            ScoreOverride != null
                ? ScoreOverride(query, documents)
                : documents.Select((_, i) => (float?)(documents.Count - i)).ToList();
    }

    private sealed class UnavailableOcrEngine : IOcrEngine
    {
        public string Name => "unavail";
        public OcrAvailability CheckAvailability() => new(false, "disabled in test", Array.Empty<string>());
        public OcrPageResult RecognizeImage(string path, string? languageTag, CancellationToken ct) =>
            new(1, string.Empty, false, "disabled");
        public IReadOnlyList<OcrPageResult> RecognizePdfPages(string path, IReadOnlyList<int> pages, string? languageTag, CancellationToken ct) =>
            Array.Empty<OcrPageResult>();
    }

    private static void SeedVectors(string dbPath, KnowledgeIndex index, string sourceId, string embedKey, int count, bool includeCorruptRow = false)
    {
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
            string text = $"chunk {i} turbine alpha-100 pressure";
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

        if (includeCorruptRow)
        {
            using var badCmd = c.CreateCommand();
            badCmd.Transaction = tx;
            badCmd.CommandText = "INSERT INTO kn_chunks(file_id,ord,text,embedding,embed_key) VALUES($f,999,'bad',X'010203',$k);";
            badCmd.Parameters.AddWithValue("$f", fileId);
            badCmd.Parameters.AddWithValue("$k", embedKey);
            badCmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    [Fact]
    public void PartitionIndex_promotion_search_and_CompareAnn_rejections()
    {
        string db = Path.Combine(_root, "partition.db");
        var innerEmbedder = new TestEmbedder();
        bool keywordOnly = false;
        var sw = new SwitchableEmbedder(innerEmbedder, () => keywordOnly);
        bool gaming = false;

        // budget = min(256MB, 512KB / 8) = 64KB -> cap = 65536 / 4112 = 15 -> scopedCount(128) > cap -> ComparePartitionSearch!
        var smallPlan = KnowledgeResourcePlan.For(KnowledgeProfile.Eco, 4) with { ManagedMemoryBudgetBytes = 512 * 1024 };
        var index = new KnowledgeIndex(db, new KnowledgeIndexOptions { EmbedChunks = true, Plan = smallPlan }, sw)
        {
            GamingActive = () => gaming
        };
        _ = index.HasFts5;
        SeedVectors(db, index, "s1", innerEmbedder.Identity.StableKey, 128);

        string[] queries = ["q0", "q1", "q2", "q3", "q4"];
        var status = index.CompareAnn(queries, 3, ["s1"], CancellationToken.None,
            (_, _, qs, k, _) => new VectorIndexRaceResult(qs.Count, k, 1.0, 2.0, 1.0, 2.0, true, "ok"));
        Assert.False(string.IsNullOrEmpty(status.Reason));
        _ = index.AnnStatus(["s1"]);

        // Hit TryAnnSearch PartitionIndex hydration branch
        Assert.NotEmpty(index.Search("turbine pressure", KnowledgeSearchMode.Semantic, 3, ["s1"]));

        // CompareAnn with empty sources -> RefuseComparison
        var emptyScope = index.CompareAnn(queries, 3, Array.Empty<string>(), CancellationToken.None,
            (_, _, qs, k, _) => new VectorIndexRaceResult(qs.Count, k, 1.0, 2.0, 1.0, 2.0, true, "ok"));
        Assert.False(emptyScope.Active);

        // Tiny budget < 4096 -> Insufficient configured memory budget
        index.UpdateOptions(new KnowledgeIndexOptions
        {
            Plan = smallPlan with { ManagedMemoryBudgetBytes = 8 * 1024 }
        });
        var tinyBudget = index.CompareAnn(queries, 3, ["s1"], CancellationToken.None,
            (_, _, qs, k, _) => new VectorIndexRaceResult(qs.Count, k, 1.0, 2.0, 1.0, 2.0, true, "ok"));
        Assert.False(tinyBudget.Active);

        // Restore generous plan and test bad query embedding + HNSW low-score fallback
        index.UpdateOptions(new KnowledgeIndexOptions { EmbedChunks = true });
        innerEmbedder.QueryOverride = _ => [float.NaN, 0f];
        var nanQuery = index.CompareAnn(queries, 3, ["s1"], CancellationToken.None,
            (_, _, qs, k, _) => new VectorIndexRaceResult(qs.Count, k, 1.0, 2.0, 1.0, 2.0, true, "ok"));
        Assert.False(nanQuery.Active);

        innerEmbedder.QueryOverride = null;
        innerEmbedder.RelevanceThreshold = 0.99999f;
        var hnswStatus = index.CompareAnn(queries, 3, ["s1"], CancellationToken.None,
            (_, _, qs, k, _) => new VectorIndexRaceResult(qs.Count, k, 1.0, 2.0, 1.0, 2.0, true, "ok"));
        Assert.False(string.IsNullOrEmpty(hnswStatus.Reason));
        // candidates.Any(h => h.Similarity < relevanceThreshold) triggers fallback to exact SearchSemantic
        _ = index.Search("turbine pressure", KnowledgeSearchMode.Semantic, 3, ["s1"]);

        // Stored vector byte-length mismatch in CompareAnn
        SeedVectors(db, index, "s2", innerEmbedder.Identity.StableKey, 2, includeCorruptRow: true);
        var mismatch = index.CompareAnn(queries, 3, ["s2"], CancellationToken.None,
            (_, _, qs, k, _) => new VectorIndexRaceResult(qs.Count, k, 1.0, 2.0, 1.0, 2.0, true, "ok"));
        Assert.False(mismatch.Active);
    }

    [Fact]
    public async Task KnowledgeIndex_covers_rerank_isCorrupt_policy_and_search_edge_cases()
    {
        // IsCorrupt branches
        Assert.True(KnowledgeIndex.IsCorrupt(new SqliteException("corrupt", 11)));
        Assert.True(KnowledgeIndex.IsCorrupt(new SqliteException("notadb", 26)));
        Assert.True(KnowledgeIndex.IsCorrupt(new SqliteException("database disk image is malformed", 1)));
        Assert.True(KnowledgeIndex.IsCorrupt(new SqliteException("file is not a database", 1)));
        Assert.False(KnowledgeIndex.IsCorrupt(new SqliteException("busy", 5)));

        string db = Path.Combine(_root, "rerank.db");
        var embedder = new TestEmbedder
        {
            BatchOverride = texts => new List<float[]?>() // wrong batch count -> fallback nulls
        };
        var reranker = new TestReranker
        {
            ScoreOverride = (_, docs) => docs.Select((_, i) => i switch
            {
                0 => (float?)float.NaN,
                1 => null,
                _ => (float?)0.75f
            }).ToList()
        };
        bool gaming = false;
        var index = new KnowledgeIndex(db, new KnowledgeIndexOptions { EmbedChunks = true }, embedder, reranker)
        {
            GamingActive = () => gaming
        };

        Assert.False(index.HasAnyIndexedChunks(null!));
        Assert.False(index.HasAnyIndexedChunks(Array.Empty<string>()));

        string folder = Path.Combine(_root, "docs");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "alpha.txt"), "alpha-100 beta-200 turbine pressure notes.");
        File.WriteAllText(Path.Combine(folder, "gamma.txt"), "alpha-100x prefix and gamma-300 turbine notes.");
        string sshDir = Path.Combine(folder, ".ssh");
        Directory.CreateDirectory(sshDir);
        File.WriteAllText(Path.Combine(sshDir, "id_rsa"), "PRIVATE");

        var res = await index.IndexFolderAsync("s1", folder, ct: CancellationToken.None);
        Assert.True(res.Indexed >= 2);
        Assert.True(index.HasAnyIndexedChunks(["s1"]));
        Assert.NotEmpty(index.FindFiles("\"alpha.txt\"", ["s1"]));

        // Cancelled IndexFolderAsync
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            index.IndexFolderAsync("s1", folder, ct: new CancellationToken(canceled: true)));

        // Rerank mixed NaN / null / finite
        var hybrid = index.Search("turbine notes", KnowledgeSearchMode.Hybrid, 5, ["s1"]);
        Assert.NotEmpty(hybrid);

        // GamingActive skips reranking
        gaming = true;
        Assert.NotEmpty(index.Search("turbine notes", KnowledgeSearchMode.Hybrid, 5, ["s1"]));
        gaming = false;

        // Exact phrase + whole-word boundary check
        var exact = index.Search("\"alpha-100\" \"gamma-300\"", KnowledgeSearchMode.Exact, 2, ["s1"]);
        Assert.NotEmpty(exact);

        // Empty sources -> empty search
        Assert.Empty(index.Search("turbine", KnowledgeSearchMode.Hybrid, 5, Array.Empty<string>()));
    }

    [Fact]
    public async Task LargePdf_covers_unavailable_ocr_and_duty_cycle_and_zero_pages()
    {
        string db = Path.Combine(_root, "largepdf.db");
        var ecoPlan = KnowledgeResourcePlan.For(KnowledgeProfile.Eco, 4) with { DutyCycle = 0.5 };
        var limits = new ExtractionLimits { Ocr = new UnavailableOcrEngine() };
        var index = new KnowledgeIndex(db, new KnowledgeIndexOptions
        {
            EmbedChunks = false,
            LargePdfPageThreshold = 2,
            Limits = limits,
            Plan = ecoPlan
        });

        string folder = Path.Combine(_root, "pdfs");
        Directory.CreateDirectory(folder);

        // Create a valid 2-page PDF
        string pdfPath = Path.Combine(folder, "two-pages.pdf");
        File.WriteAllBytes(pdfPath, BuildMinimalPdf(2));

        var result = await index.IndexFolderAsync("pdf-src", folder, ct: CancellationToken.None);
        Assert.True(result.FilesSeen >= 1);
    }

    private static byte[] BuildMinimalPdf(int pageCount)
    {
        // Minimal valid PDF with 1 catalog (1), 1 pages node (2), and N empty page objects (3..2+N)
        var sb = new StringBuilder();
        var offsets = new List<int>();
        void Obj(int id, string body)
        {
            offsets.Add(sb.Length);
            sb.Append(id).Append(" 0 obj\n").Append(body).Append("\nendobj\n");
        }
        sb.Append("%PDF-1.4\n");
        Obj(1, "<< /Type /Catalog /Pages 2 0 R >>");
        string kids = string.Join(" ", Enumerable.Range(3, pageCount).Select(i => $"{i} 0 R"));
        Obj(2, $"<< /Type /Pages /Kids [{kids}] /Count {pageCount} >>");
        for (int i = 0; i < pageCount; i++)
            Obj(3 + i, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] >>");
        int xrefPos = sb.Length;
        sb.Append("xref\n0 ").Append(offsets.Count + 1).Append("\n0000000000 65535 f \n");
        foreach (int off in offsets)
            sb.Append(off.ToString("D10")).Append(" 00000 n \n");
        sb.Append("trailer\n<< /Size ").Append(offsets.Count + 1).Append(" /Root 1 0 R >>\nstartxref\n")
          .Append(xrefPos).Append("\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}
