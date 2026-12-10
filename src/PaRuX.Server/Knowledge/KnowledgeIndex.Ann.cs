using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace PaRuX.Server.Knowledge;

public sealed record KnowledgeAnnStatus(bool Active, int Vectors, int TopK, double? RecallAtK, double? Speedup, string Reason,
    string Strategy = "exact", int Partitions = 0);

public sealed partial class KnowledgeIndex
{
    // One scoped, ephemeral acceleration snapshot per KnowledgeIndex:
    // HNSW for bounded corpora, conservative exact partitions for larger ones.
    // No disk sidecar, startup build, or global graph followed by post-filtering.
    private const int AnnMinimumVectors = 512;
    private const int AnnMaximumVectors = 20_000;
    private const int AnnMaximumDimensions = 2048;
    private const long AnnMaximumBuildBytes = 64L * 1024 * 1024;
    private sealed record AnnSnapshot(string Scope, string Provider, int Dimensions, string Revision,
        HnswVectorIndex? Graph, VectorIndexRaceResult Evidence, KnowledgeVectorPartitions? PartitionIndex = null)
    {
        public int Count => Graph?.Count ?? PartitionIndex?.Count ?? 0;
        public string Strategy => Graph != null ? "hnsw" : "partitioned-exact";
    }
    private AnnSnapshot? _ann;
    private string _annReason = "Exact search is the default until a local ANN comparison passes.";

    // Revision is authoritative across connections, including other instances
    // of KnowledgeIndex. A rolled-back transaction also rolls back its revision.
    private static void EnsureAnnRevision(SqliteConnection c) => Exec(c, @"
CREATE TABLE IF NOT EXISTS kn_vector_revision (id INTEGER PRIMARY KEY CHECK(id=1), epoch TEXT NOT NULL, revision INTEGER NOT NULL);
INSERT OR IGNORE INTO kn_vector_revision VALUES(1,lower(hex(randomblob(16))),0);
CREATE TRIGGER IF NOT EXISTS kn_ann_chunk_insert AFTER INSERT ON kn_chunks BEGIN
 UPDATE kn_vector_revision SET revision=revision+1 WHERE id=1; END;
CREATE TRIGGER IF NOT EXISTS kn_ann_chunk_delete AFTER DELETE ON kn_chunks BEGIN
 UPDATE kn_vector_revision SET revision=revision+1 WHERE id=1; END;
CREATE TRIGGER IF NOT EXISTS kn_ann_chunk_update AFTER UPDATE OF embedding,embed_key,file_id ON kn_chunks BEGIN
 UPDATE kn_vector_revision SET revision=revision+1 WHERE id=1; END;
CREATE TRIGGER IF NOT EXISTS kn_ann_file_delete AFTER DELETE ON kn_files BEGIN
 UPDATE kn_vector_revision SET revision=revision+1 WHERE id=1; END;
CREATE TRIGGER IF NOT EXISTS kn_ann_file_insert AFTER INSERT ON kn_files BEGIN
 UPDATE kn_vector_revision SET revision=revision+1 WHERE id=1; END;
CREATE TRIGGER IF NOT EXISTS kn_ann_file_scope AFTER UPDATE OF source_id ON kn_files BEGIN
 UPDATE kn_vector_revision SET revision=revision+1 WHERE id=1; END;");

    private static string AnnRevision(SqliteConnection c) =>
        Scalar(c, "SELECT epoch || ':' || revision FROM kn_vector_revision WHERE id=1;") as string ??
            throw new InvalidDataException("Knowledge ANN revision unavailable.");

    private static string AnnScope(IReadOnlyCollection<string>? sources) => sources == null ? "*"
        : JsonSerializer.Serialize(sources.Where(s => !string.IsNullOrWhiteSpace(s))
            .Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal));

    private void DropAnn(string reason)
    {
        _ann = null;
        _annReason = reason;
    }

    public bool ReleaseAnn()
    {
        lock (_gate)
        {
            bool had = _ann != null;
            DropAnn("ANN released; exact search remains available.");
            return had;
        }
    }

    public KnowledgeAnnStatus AnnStatus(IReadOnlyCollection<string>? sources)
    {
        lock (_gate)
        {
            if (_ann is not { } a) return new(false, 0, 0, null, null, _annReason);
            if (GamingActive() || _embedder is not { IsAvailable: true } ||
                a.Provider != _embedder.Identity.StableKey || a.Dimensions != _embedder.Identity.Dimensions)
            {
                DropAnn("Gaming or embedding provider changed; exact search retained.");
                return new(false, 0, 0, null, null, _annReason);
            }
            if (a.Scope != AnnScope(sources))
                return new(false, 0, 0, null, null, "This source scope has not been compared.");
            try
            {
                using SqliteConnection c = Open();
                if (a.Revision != AnnRevision(c))
                {
                    DropAnn("Document vectors changed; repeat the local comparison.");
                    return new(false, 0, 0, null, null, _annReason);
                }
            }
            catch (Exception ex) when (ex is SqliteException or InvalidDataException)
            {
                DropAnn("ANN revision could not be verified; exact search retained.");
                return new(false, 0, 0, null, null, _annReason);
            }
            return new(true, a.Count, a.Evidence.TopK, a.Evidence.RecallAtK, a.Evidence.Speedup, a.Evidence.Reason,
                a.Strategy, a.PartitionIndex?.Ranges.Count ?? 0);
        }
    }

    /// <summary>Explicit comparison using owner-supplied representative queries.
    /// No model-generated queries or sampled private passages are persisted.
    /// The graph is published only on passing recall and speed thresholds.</summary>
    public KnowledgeAnnStatus CompareAnn(IReadOnlyList<string> queries, int topK,
        IReadOnlyCollection<string>? sources, CancellationToken ct = default) =>
        CompareAnn(queries, topK, sources, ct, (exact, graph, probes, k, token) =>
            new VectorIndexRaceService().Compare(exact, graph, probes, k, Math.Max(128, k * 8),
                minimumRecallAtK: .95, minimumSpeedup: 1.10, ct: token));

    // Internal seam permits deterministic promotion-policy tests without pretending
    // synthetic timings are a real performance measurement.
    internal KnowledgeAnnStatus CompareAnn(IReadOnlyList<string> queries, int topK,
        IReadOnlyCollection<string>? sources, CancellationToken ct,
        Func<IVectorSimilarityIndex, IVectorSimilarityIndex, IReadOnlyList<VectorIndexRaceQuery>, int, CancellationToken, VectorIndexRaceResult> compare)
    {
        ct.ThrowIfCancellationRequested();
        if (queries == null || queries.Count is < 5 or > 24 ||
            queries.Any(q => string.IsNullOrWhiteSpace(q) || q.Length > 1000) ||
            queries.Select(q => q.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != queries.Count ||
            topK is < 1 or > 150)
            throw new ArgumentException("Supply 5–24 distinct representative queries (max 1000 characters) and topK 1–150.");
        lock (_gate)
        {
            // Stop that wins admission must not initialize the database or
            // discard a still-valid previous calibration.
            ct.ThrowIfCancellationRequested();
            KnowledgeAnnStatus RefuseComparison()
            {
                DropAnn("ANN comparison not completed.");
                return new(false, 0, topK, null, null, "Gaming active, no embedder, or empty source scope.");
            }

            if (GamingActive() || sources is { Count: 0 } || _embedder is not { IsAvailable: true })
                return RefuseComparison();

            EnsureSchema();
            ct.ThrowIfCancellationRequested();
            // Schema initialization may have taken time; recheck before reading vectors
            // or preparing a provider probe.
            if (GamingActive() || sources is { Count: 0 } || _embedder is not { IsAvailable: true })
                return RefuseComparison();
            DropAnn("ANN comparison not completed.");
            var provider = _embedder is SwitchableEmbedder sw ? sw.Inner : _embedder;
            var identity = provider.Identity;
            int dims = identity.Dimensions;
            if (dims is < 1 or > AnnMaximumDimensions)
                return new(false, 0, topK, null, null, "Embedding dimensions exceed the bounded ANN build.");
            string scope = AnnScope(sources);
            long budget = Math.Min(AnnMaximumBuildBytes, (_options.Plan?.ManagedMemoryBudgetBytes ?? AnnMaximumBuildBytes * 8) / 8);
            // Approximate graph+exact vector memory and per-node overhead; no unbounded build.
            int cap = (int)Math.Min(AnnMaximumVectors, Math.Max(0, budget / (8L * dims + 4096)));
            if (budget < 4096)
                return new(false, 0, topK, null, null, "Insufficient configured memory budget.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            using var gaming = new GamingHardOffWatch(GamingActive, timeout.Token);
            var timer = Stopwatch.StartNew();
            void Check()
            {
                gaming.Token.ThrowIfCancellationRequested();
                if (GamingActive() || timer.Elapsed > TimeSpan.FromSeconds(60) ||
                    !_embedder.IsAvailable || _embedder.Identity.StableKey != identity.StableKey)
                    throw new OperationCanceledException("ANN comparison stopped: Gaming, time budget or embedding provider changed.");
            }
            using SqliteConnection c = Open();
            string revision = AnnRevision(c);
            // Count only enough rows to choose a strategy. Do not construct a
            // large graph only to discover it exceeds the budget.
            int scopedCount;
            using (var count = c.CreateCommand())
            {
                count.CommandText = @"SELECT COUNT(*) FROM (SELECT k.id FROM kn_chunks k
JOIN kn_searchable_files f ON f.id=k.file_id WHERE k.embedding IS NOT NULL AND k.embed_key=$embedKey"
                    + AppendSourceRestriction(count, sources, "f") + " LIMIT $limit);";
                count.Parameters.AddWithValue("$embedKey", identity.StableKey);
                count.Parameters.AddWithValue("$limit", cap + 1);
                scopedCount = Convert.ToInt32(count.ExecuteScalar());
            }
            Check();
            if (scopedCount > cap)
                return ComparePartitionSearch(c, scope, revision, provider, queries, topK, sources,
                    budget, gaming.Token, Check);
            var exact = new BruteForceVectorIndex(dims);
            var graph = new HnswVectorIndex(dims);
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = @"SELECT k.id,k.embedding FROM kn_chunks k JOIN kn_searchable_files f ON f.id=k.file_id
WHERE k.embedding IS NOT NULL AND k.embed_key=$embedKey"
                    + AppendSourceRestriction(cmd, sources, "f") + " ORDER BY k.id LIMIT $limit;";
                cmd.Parameters.AddWithValue("$embedKey", identity.StableKey);
                cmd.Parameters.AddWithValue("$limit", cap + 1);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    Check();
                    if (graph.Count >= cap)
                        return new(false, graph.Count, topK, null, null, "Source corpus exceeds the bounded ANN build; exact search retained.");
                    var bytes = (byte[])reader.GetValue(1);
                    if (bytes.Length != dims * sizeof(float))
                        return new(false, graph.Count, topK, null, null, "Stored vector dimension mismatch; exact search retained.");
                    float[] vector = FromBlob(bytes);
                    if (!vector.All(float.IsFinite))
                        return new(false, graph.Count, topK, null, null, "Stored vector contains non-finite data; exact search retained.");
                    string id = reader.GetInt64(0).ToString(CultureInfo.InvariantCulture);
                    exact.Upsert(id, vector);
                    graph.Upsert(id, vector);
                }
            }
            if (graph.Count < Math.Max(AnnMinimumVectors, topK * 3))
                return new(false, graph.Count, topK, null, null, "Corpus too small for ANN promotion.");
            var probes = new List<VectorIndexRaceQuery>();
            foreach (string question in queries)
            {
                Check();
                float[]? vector = provider.TryEmbed(question);
                if (vector == null || vector.Length != dims || !vector.All(float.IsFinite))
                    return new(false, graph.Count, topK, null, null, "A comparison query could not be embedded.");
                probes.Add(new(probes.Count.ToString(CultureInfo.InvariantCulture), vector));
            }
            Check();
            var evidence = compare(exact, graph, probes, topK, gaming.Token);
            Check();
            if (revision != AnnRevision(c))
                return new(false, graph.Count, topK, null, null, "Corpus changed during comparison; retry.");
            bool promote = evidence.Promote && evidence.TopK == topK && evidence.QueryCount == probes.Count &&
                double.IsFinite(evidence.RecallAtK) && evidence.RecallAtK is >= .95 and <= 1 &&
                double.IsFinite(evidence.Speedup) && evidence.Speedup >= 1.10;
            _annReason = evidence.Reason;
            if (promote) _ann = new(scope, identity.StableKey, dims, revision, graph, evidence);
            return new(promote, graph.Count, topK, evidence.RecallAtK, evidence.Speedup, evidence.Reason, "hnsw");
        }
    }

    // A real SQLite writer can commit after graph hits were hydrated but before publication.
    internal Action? AfterGraphSemanticHydrationForTests { get; init; }

    // Only the exact calibrated K, scope, provider and revision can use ANN.
    // Hydration still comes from authoritative SQLite, with its source check.
    private IReadOnlyList<KnowledgeHit>? TryAnnSearch(SqliteConnection c, float[] query, int topK,
        IReadOnlyCollection<string>? sources, string provider, float relevanceThreshold, CancellationToken ct)
    {
        if (_ann is not { } a) return null;
        try
        {
            if (GamingActive() || _embedder is not { IsAvailable: true } ||
                _embedder.Identity.StableKey != provider || a.Provider != provider ||
                a.Dimensions != query.Length || a.Revision != AnnRevision(c))
            {
                DropAnn("Corpus, provider or Gaming state changed; exact search retained.");
                return null;
            }
            if (a.Scope != AnnScope(sources) || topK != a.Evidence.TopK) return null;
            ct.ThrowIfCancellationRequested();
            if (a.PartitionIndex is { } partitions)
            {
                var scores = VectorScores(c, query, topK, sources, provider, relevanceThreshold, ct, partitions);
                var exactHits = new Dictionary<long, KnowledgeHit>();
                foreach (var hit in scores)
                    Hydrate(c, hit.Id, hit.Score, "semantic", sources, exactHits, ct);
                if (exactHits.Count != scores.Count || a.Revision != AnnRevision(c) || GamingActive() ||
                    !_embedder.IsAvailable || _embedder.Identity.StableKey != provider) return null;
                return exactHits.Values.OrderByDescending(h => h.Score).ThenBy(h => h.ChunkId).ToList();
            }
            if (a.Graph == null) return null;
            var candidates = a.Graph.Search(query, topK, Math.Max(128, topK * 8));
            // Sparse/low-score results use exact search rather than guessing
            // whether the graph missed qualifying neighbors.
            if (candidates.Count != topK || candidates.Any(h => h.Similarity < relevanceThreshold)) return null;
            var hits = new Dictionary<long, KnowledgeHit>();
            foreach (var hit in candidates)
            {
                ct.ThrowIfCancellationRequested();
                if (!long.TryParse(hit.Id, NumberStyles.None, CultureInfo.InvariantCulture, out long id)) return null;
                Hydrate(c, id, hit.Similarity, "semantic", sources, hits, ct);
            }
            AfterGraphSemanticHydrationForTests?.Invoke();
            if (hits.Count != topK || a.Revision != AnnRevision(c) || GamingActive() ||
                !_embedder.IsAvailable || _embedder.Identity.StableKey != provider) return null;
            return hits.Values.OrderByDescending(h => h.Score).Take(topK).ToList();
        }
        catch (Exception ex) when (ex is ArgumentException or SqliteException or InvalidDataException)
        {
            DropAnn("ANN could not verify a candidate or revision; exact search retained.");
            return null;
        }
    }
}
