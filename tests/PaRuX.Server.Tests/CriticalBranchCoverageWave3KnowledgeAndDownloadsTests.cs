using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using PaRuX.Contracts;
using PaRuX.Server.Knowledge;
using PaRuX.Server.Orchestration.Gaming;
using PaRuX.Server.Orchestration.Gaming.Downloads;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CriticalBranchCoverageWave3KnowledgeAndDownloadsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-wave3-kd-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class ConfigurableEmbedder : IRetrievalEmbeddingProvider
    {
        public RetrievalEmbeddingIdentity Identity { get; set; } = new("test", "v1", "1", 2);
        public bool IsAvailable { get; set; } = true;
        public float RelevanceThreshold { get; set; } = -1f;
        public Func<string, float[]?>? OnTryEmbed { get; set; }

        public float[]? TryEmbed(string text)
        {
            if (OnTryEmbed != null) return OnTryEmbed(text);
            float angle = text.Length / 10f;
            return [MathF.Cos(angle), MathF.Sin(angle)];
        }

        public IReadOnlyList<float[]?> TryEmbedBatch(IReadOnlyList<string> texts) =>
            texts.Select(TryEmbed).ToList();
    }

    private sealed class ConfigurableReranker : IRetrievalRerankerProvider
    {
        public RetrievalRerankerIdentity Identity { get; } = new("test", "rerank", "1");
        public bool IsAvailable { get; set; } = true;
        public Func<string, IReadOnlyList<string>, IReadOnlyList<float?>>? OnScore { get; set; }
        public IReadOnlyList<float?> TryScoreBatch(string query, IReadOnlyList<string> documents) =>
            OnScore != null ? OnScore(query, documents) : documents.Select((_, i) => (float?)(0.9f - i * 0.1f)).ToArray();
    }

    // -------------------------------------------------------------------------
    // 1. KnowledgeIndex.Ann (CompareAnn, ComparePartitionSearch, TryAnnSearch)
    // -------------------------------------------------------------------------

    [Fact]
    public void CompareAnn_and_ComparePartitionSearch_reject_invalid_arguments_and_guards()
    {
        string db = Path.Combine(_root, "ann-guards.db");
        var embedder = new ConfigurableEmbedder();
        bool gaming = false;
        var index = new KnowledgeIndex(db, options: new KnowledgeIndexOptions(), embedder: embedder)
        {
            GamingActive = () => gaming
        };
        _ = index.HasFts5;

        string[] valid5 = ["alpha", "bravo", "charlie", "delta", "echo"];
        Assert.Throws<ArgumentException>(() => index.CompareAnn(null!, 5, null, CancellationToken.None, (_, _, _, _, _) => throw new NotImplementedException()));
        Assert.Throws<ArgumentException>(() => index.CompareAnn(["a", "b"], 5, null, CancellationToken.None, (_, _, _, _, _) => throw new NotImplementedException()));
        Assert.Throws<ArgumentException>(() => index.CompareAnn(Enumerable.Range(0, 25).Select(i => "q" + i).ToArray(), 5, null, CancellationToken.None, (_, _, _, _, _) => throw new NotImplementedException()));
        Assert.Throws<ArgumentException>(() => index.CompareAnn(["a", " ", "c", "d", "e"], 5, null, CancellationToken.None, (_, _, _, _, _) => throw new NotImplementedException()));
        Assert.Throws<ArgumentException>(() => index.CompareAnn(["a", new string('x', 1001), "c", "d", "e"], 5, null, CancellationToken.None, (_, _, _, _, _) => throw new NotImplementedException()));
        Assert.Throws<ArgumentException>(() => index.CompareAnn(["Alpha", "alpha", "c", "d", "e"], 5, null, CancellationToken.None, (_, _, _, _, _) => throw new NotImplementedException()));
        Assert.Throws<ArgumentException>(() => index.CompareAnn(valid5, 0, null, CancellationToken.None, (_, _, _, _, _) => throw new NotImplementedException()));
        Assert.Throws<ArgumentException>(() => index.CompareAnn(valid5, 151, null, CancellationToken.None, (_, _, _, _, _) => throw new NotImplementedException()));

        // Empty source scope, Gaming active, embedder unavailable
        Assert.False(index.CompareAnn(valid5, 5, Array.Empty<string>(), CancellationToken.None, (_, _, _, _, _) => throw new NotImplementedException()).Active);
        gaming = true;
        Assert.False(index.CompareAnn(valid5, 5, null, CancellationToken.None, (_, _, _, _, _) => throw new NotImplementedException()).Active);
        gaming = false;
        embedder.IsAvailable = false;
        Assert.False(index.CompareAnn(valid5, 5, null, CancellationToken.None, (_, _, _, _, _) => throw new NotImplementedException()).Active);
        embedder.IsAvailable = true;

        // Invalid dimensions and insufficient budget
        embedder.Identity = new("test", "v1", "1", 0);
        Assert.False(index.CompareAnn(valid5, 5, null, CancellationToken.None, (_, _, _, _, _) => throw new NotImplementedException()).Active);
        embedder.Identity = new("test", "v1", "1", 2);

        // Public CompareAnn (which exercises partition/ANN entry guards) on small/empty corpus
        Assert.Throws<ArgumentException>(() => index.CompareAnn(["only1"], 5, null, CancellationToken.None));
        Assert.False(index.CompareAnn(valid5, 5, Array.Empty<string>(), CancellationToken.None).Active);
        Assert.False(index.CompareAnn(valid5, 5, null, CancellationToken.None).Active);
    }

    [Fact]
    public async Task KnowledgeIndex_WalkAsync_IsProtectedFolder_and_Rerank_cover_edge_branches()
    {
        string corpus = Path.Combine(_root, "corpus");
        string protectedDir = Path.Combine(corpus, "parux-protected");
        string excludedDir = Path.Combine(corpus, ".git");
        Directory.CreateDirectory(corpus);
        Directory.CreateDirectory(protectedDir);
        Directory.CreateDirectory(excludedDir);
        await File.WriteAllTextAsync(Path.Combine(protectedDir, "secret.txt"), "should not index protected");
        await File.WriteAllTextAsync(Path.Combine(excludedDir, "config"), "should not index excluded");
        await File.WriteAllTextAsync(Path.Combine(corpus, "~$lock.docx"), "office lock");
        await File.WriteAllTextAsync(Path.Combine(corpus, ".env"), "SECRET=1");
        string doc1 = Path.Combine(corpus, "alpha.txt");
        string doc2 = Path.Combine(corpus, "beta.txt");
        await File.WriteAllTextAsync(doc1, "Alpha hydraulic pump maintenance checklist and pressure calibration.");
        await File.WriteAllTextAsync(doc2, "Beta hydraulic pump valve inspection and coolant temperature.");

        var embedder = new ConfigurableEmbedder();
        var reranker = new ConfigurableReranker();
        bool gaming = false;
        var opts = new KnowledgeIndexOptions
        {
            ProtectedFolders = [protectedDir],
            EmbedChunks = true,
            EmbedBatchSize = 1
        };
        var index = new KnowledgeIndex(Path.Combine(_root, "walk.db"), opts, embedder, reranker)
        {
            GamingActive = () => gaming
        };

        var r1 = await index.IndexFolderAsync("src1", corpus, ct: CancellationToken.None);
        Assert.Equal(2, r1.Indexed);

        // Second pass unchanged + deleted file cleanup
        File.Delete(doc2);
        var r2 = await index.IndexFolderAsync("src1", corpus, ct: CancellationToken.None);
        Assert.Equal(1, r2.Removed);

        // Rerank normal + NaN + wrong count + exception + Gaming active fallback
        await File.WriteAllTextAsync(doc2, "Beta hydraulic pump valve inspection and coolant temperature.");
        await index.IndexFolderAsync("src1", corpus, ct: CancellationToken.None);

        var hits1 = index.Search("hydraulic pump", KnowledgeSearchMode.Hybrid, 5);
        Assert.Equal(2, hits1.Count);

        reranker.OnScore = (_, docs) => [float.NaN, 0.5f];
        Assert.Equal(2, index.Search("hydraulic pump", KnowledgeSearchMode.Hybrid, 5).Count);

        reranker.OnScore = (_, _) => [0.5f]; // length mismatch
        Assert.Equal(2, index.Search("hydraulic pump", KnowledgeSearchMode.Hybrid, 5).Count);

        reranker.OnScore = (_, _) => throw new InvalidOperationException("rerank fault");
        Assert.Equal(2, index.Search("hydraulic pump", KnowledgeSearchMode.Hybrid, 5).Count);

        reranker.OnScore = (_, docs) => { gaming = true; return docs.Select(_ => (float?)0.8f).ToArray(); };
        Assert.Equal(2, index.Search("hydraulic pump", KnowledgeSearchMode.Hybrid, 5).Count);
        gaming = false;

        // Embedder returning wrong batch size and non-finite vectors
        embedder.OnTryEmbed = _ => [float.NaN, 0f];
        await File.WriteAllTextAsync(Path.Combine(corpus, "gamma.txt"), "Gamma turbine bearing inspection.");
        var r3 = await index.IndexFolderAsync("src1", corpus, ct: CancellationToken.None);
        Assert.True(r3.Indexed >= 1);
    }

    // -------------------------------------------------------------------------
    // 2. GameDownloadManager (SaveNativeTorrentRecovery & RestoreDecodedNativeTorrentJobs)
    // -------------------------------------------------------------------------

    [Fact]
    public void GameDownloadManager_saves_and_restores_native_torrent_jobs_and_validates_entries()
    {
        string dir = Path.Combine(_root, "dl-mgr");
        Directory.CreateDirectory(dir);
        string historyPath = Path.Combine(dir, "downloads.json");
        var native = new EmbeddedTorrentTransport(() => false, Path.Combine(dir, "native-cache"));
        bool gaming = false;
        using var http = new HttpClient();
        using var mgr = new GameDownloadManager(
            http,
            () => gaming,
            _ => 50L * 1024 * 1024 * 1024,
            historyPath,
            [TimeSpan.FromMilliseconds(10)],
            null,
            native);

        string h1 = new('a', 40);
        string h2 = new('b', 40);
        string magnet1 = "magnet:?xt=urn:btih:" + h1 + "&dn=pack1.zip";
        string torrentPath = Path.Combine(dir, "sample.torrent");
        File.WriteAllBytes(torrentPath, Encoding.ASCII.GetBytes("d8:announce19:http://127.0.0.1/14:creation datei1e4:infod6:lengthi10e4:name8:item.bin12:piece lengthi16384e6:pieces20:01234567890123456789ee"));

        // Enqueue magnet + cancel -> exercises SaveNativeTorrentRecovery branches
        var mJob = mgr.Enqueue(new GameDownloadRequest(magnet1, dir, "pack1.zip", Kind: GameDownloadKinds.Magnet));
        gaming = true;
        if (OperatingSystem.IsWindows())
        {
            Assert.True(File.Exists(historyPath + ".torrent.dpapi"));
        }
        mgr.CancelOrRemove(mJob.Id);

        // Exercise RestoreDecodedNativeTorrentJobs validation branches
        string validId1 = Guid.NewGuid().ToString("N");
        string validId2 = Guid.NewGuid().ToString("N");
        string validId3 = Guid.NewGuid().ToString("N");
        string validMagnet2 = "magnet:?xt=urn:btih:" + h2 + "&dn=pack2.zip";
        var entries = new List<NativeTorrentRecoveryStore.Entry>
        {
            new("short-id", GameDownloadKinds.Magnet, validMagnet2, "s", "ok.zip", dir, h2, null, 0, DateTime.UtcNow, 0, 10),
            new(new string('z', 32), GameDownloadKinds.Magnet, validMagnet2, "s", "ok.zip", dir, h2, null, 0, DateTime.UtcNow, 0, 10),
            new(Guid.NewGuid().ToString("N"), GameDownloadKinds.Magnet, validMagnet2, "s", "ok.zip", dir, "badhash", null, 0, DateTime.UtcNow, 0, 10),
            new(Guid.NewGuid().ToString("N"), GameDownloadKinds.Http, "http://127.0.0.1/a.zip", "s", "ok.zip", dir, h2, null, 0, DateTime.UtcNow, 0, 10),
            new(Guid.NewGuid().ToString("N"), GameDownloadKinds.Magnet, validMagnet2, "s", "../evil.zip", dir, h2, null, 0, DateTime.UtcNow, 0, 10),
            new(Guid.NewGuid().ToString("N"), GameDownloadKinds.Magnet, new string('x', 4097), "s", "ok.zip", dir, h2, null, 0, DateTime.UtcNow, 0, 10),
            new(Guid.NewGuid().ToString("N"), GameDownloadKinds.Magnet, validMagnet2, "s", "ok.zip", dir, h2, "bad-sha", 0, DateTime.UtcNow, 0, 10),
            new(Guid.NewGuid().ToString("N"), GameDownloadKinds.Magnet, "not-a-magnet", "s", "ok.zip", dir, h2, null, 0, DateTime.UtcNow, 0, 10),
            new(Guid.NewGuid().ToString("N"), GameDownloadKinds.Magnet, magnet1, "s", "ok.zip", dir, h2, null, 0, DateTime.UtcNow, 0, 10), // hash mismatch
            new(Guid.NewGuid().ToString("N"), GameDownloadKinds.TorrentFile, "relative.torrent", "s", "ok.zip", dir, h2, null, 0, DateTime.UtcNow, 0, 10),
            new(Guid.NewGuid().ToString("N"), GameDownloadKinds.TorrentFile, Path.Combine(dir, "wrong.bin"), "s", "ok.zip", dir, h2, null, 0, DateTime.UtcNow, 0, 10),
            new(Guid.NewGuid().ToString("N"), GameDownloadKinds.TorrentFile, torrentPath, "s", "ok.zip", @"\\unc\share\dir", h2, null, 0, DateTime.UtcNow, 0, 10),
            // Valid Magnet
            new(validId1, GameDownloadKinds.Magnet, validMagnet2, "s", "pack2.zip", dir, h2, null, 2, DateTime.UtcNow, 10, 100),
            // Duplicate ID (skipped)
            new(validId1, GameDownloadKinds.Magnet, validMagnet2, "s", "pack2b.zip", dir, h2, null, 2, DateTime.UtcNow, 10, 100),
            // Colliding PartPath (skipped)
            new(validId2, GameDownloadKinds.Magnet, validMagnet2, "s", "pack2.zip", dir, h2, null, 2, DateTime.UtcNow, 10, 100),
            // Valid TorrentFile
            new(validId3, GameDownloadKinds.TorrentFile, torrentPath, "s", "pack3.zip", dir, h2, null, 1, DateTime.UtcNow, 0, 50)
        };

        mgr.RestoreDecodedNativeTorrentJobs(entries);
        var list = mgr.List();
        Assert.Contains(list, j => j.Id == validId1 && j.State == GameDownloadStates.Paused);
        Assert.Contains(list, j => j.Id == validId3 && j.State == GameDownloadStates.Paused);
        Assert.DoesNotContain(list, j => j.Id == validId2);
    }
}
