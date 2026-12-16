using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace PaRuX.Server.Knowledge;

public sealed partial class KnowledgeIndex
{
    // One score implementation for the exact baseline, partition calibration,
    // and live retrieval. Tie-breaking by chunk ID is deterministic.
    internal IReadOnlyList<(long Id, double Score)> VectorScores(SqliteConnection c, float[] query,
        int topK, IReadOnlyCollection<string>? sources, string provider, float threshold,
        CancellationToken ct, KnowledgeVectorPartitions? partitions = null, NamedFileSelection? namedFile = null)
    {
        if (topK <= 0) return Array.Empty<(long, double)>();
        var heap = new PriorityQueue<(long Id, double Score), (double Score, long NegativeId)>();
        void Scan(KnowledgeVectorPartitions.Range? range)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"SELECT k.id,k.embedding FROM kn_chunks k
JOIN kn_searchable_files f ON f.id=k.file_id WHERE k.embedding IS NOT NULL AND k.embed_key=$embedKey"
                + (range == null ? "" : " AND k.id BETWEEN $first AND $last")
                + AppendSourceRestriction(cmd, sources, "f") + AppendNamedFileRestriction(cmd, namedFile, "f") + ";";
            cmd.Parameters.AddWithValue("$embedKey", provider);
            if (range != null)
            {
                cmd.Parameters.AddWithValue("$first", range.First);
                cmd.Parameters.AddWithValue("$last", range.Last);
            }
            using var reader = cmd.ExecuteReader();
            int rows = 0;
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                rows++;
                byte[] bytes = (byte[])reader.GetValue(1);
                if (bytes.Length != query.Length * sizeof(float))
                {
                    if (range != null) throw new InvalidDataException("Partition vector dimension changed.");
                    continue;
                }
                double score = Dot(query, MemoryMarshal.Cast<byte, float>(bytes.AsSpan()));
                if (!double.IsFinite(score) || score < threshold) continue;
                long id = reader.GetInt64(0);
                var priority = (score, -id);
                if (heap.Count < topK) heap.Enqueue((id, score), priority);
                else if (heap.TryPeek(out _, out var worst) && priority.CompareTo(worst) > 0)
                {
                    heap.Dequeue();
                    heap.Enqueue((id, score), priority);
                }
            }
            if (range != null && rows != range.Count)
                throw new InvalidDataException("Partition row count changed.");
        }

        if (partitions == null) Scan(null);
        else
        {
            var ranked = partitions.Rank(query) ?? throw new ArgumentException("Query outside partition bounds.");
            foreach (var item in ranked)
            {
                ct.ThrowIfCancellationRequested();
                // Strict comparison retains equal-score candidates and their
                // deterministic ID ordering. No fixed probe count or sampling.
                if (item.Bound < threshold) break;
                if (heap.Count == topK && heap.TryPeek(out _, out var worst) && item.Bound < worst.Score)
                    break;
                Scan(item.Range);
            }
        }
        return heap.UnorderedItems.Select(x => x.Element)
            .OrderByDescending(x => x.Score).ThenBy(x => x.Id).ToArray();
    }

    private KnowledgeAnnStatus ComparePartitionSearch(SqliteConnection c, string scope, string revision,
        IRetrievalEmbeddingProvider provider, IReadOnlyList<string> queries, int topK,
        IReadOnlyCollection<string>? sources, long budget, CancellationToken ct, Action check)
    {
        var identity = provider.Identity;
        var partitions = new KnowledgeVectorPartitions(identity.Dimensions, budget);
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = @"SELECT k.id,k.embedding FROM kn_chunks k
JOIN kn_searchable_files f ON f.id=k.file_id WHERE k.embedding IS NOT NULL AND k.embed_key=$embedKey"
                + AppendSourceRestriction(cmd, sources, "f") + " ORDER BY k.id;";
            cmd.Parameters.AddWithValue("$embedKey", identity.StableKey);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                check();
                byte[] blob = (byte[])reader.GetValue(1);
                if (blob.Length != identity.Dimensions * sizeof(float) ||
                    !partitions.Add(reader.GetInt64(0), MemoryMarshal.Cast<byte, float>(blob.AsSpan())))
                    return new(false, partitions.Count, topK, null, null,
                        "Partition metadata budget or vector bounds exceeded; exact search retained.");
            }
        }
        partitions.Seal();
        if (partitions.Ranges.Count < 2)
            return new(false, partitions.Count, topK, null, null, "Not enough partitions for comparison.");

        var exactTimes = new List<double>();
        var partitionTimes = new List<double>();
        bool identical = true;
        int matched = 0, expected = 0;
        foreach (string question in queries)
        {
            check();
            float[]? query = provider.TryEmbed(question);
            if (query == null || partitions.Rank(query) == null)
                return new(false, partitions.Count, topK, null, null, "Comparison query outside vector bounds.");
            IReadOnlyList<(long Id, double Score)> exact, candidate;
            var timer = Stopwatch.StartNew();
            // Alternate ordering to reduce a systematic warm-cache advantage.
            if (exactTimes.Count % 2 == 0)
            {
                exact = VectorScores(c, query, topK, sources, identity.StableKey, provider.RelevanceThreshold, ct);
                exactTimes.Add(timer.Elapsed.TotalMilliseconds);
                check();
                timer.Restart();
                candidate = VectorScores(c, query, topK, sources, identity.StableKey, provider.RelevanceThreshold, ct, partitions);
                partitionTimes.Add(timer.Elapsed.TotalMilliseconds);
            }
            else
            {
                candidate = VectorScores(c, query, topK, sources, identity.StableKey, provider.RelevanceThreshold, ct, partitions);
                partitionTimes.Add(timer.Elapsed.TotalMilliseconds);
                check();
                timer.Restart();
                exact = VectorScores(c, query, topK, sources, identity.StableKey, provider.RelevanceThreshold, ct);
                exactTimes.Add(timer.Elapsed.TotalMilliseconds);
            }
            identical &= exact.SequenceEqual(candidate);
            var ids = exact.Select(x => x.Id).ToHashSet();
            matched += candidate.Count(x => ids.Contains(x.Id));
            expected += ids.Count;
        }
        check();
        if (revision != AnnRevision(c))
            return new(false, partitions.Count, topK, null, null, "Corpus changed during comparison; retry.");
        static double Median(List<double> values)
        {
            values.Sort();
            int mid = values.Count / 2;
            return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2;
        }
        double exactMs = Median(exactTimes), candidateMs = Median(partitionTimes);
        double tick = 1000d / Stopwatch.Frequency;
        double speed = Math.Max(exactMs, tick) / Math.Max(candidateMs, tick);
        double recall = expected == 0 ? 0 : matched / (double)expected;
        bool promote = identical && expected > 0 && speed >= 1.10;
        string reason = !identical ? "Partition comparison did not match exact scores and ordering."
            : expected == 0 ? "Comparison had no qualifying exact hits."
            : !promote ? "Partition speedup below 1.10x; exact search retained."
            : "Partitioned exact search matched every sampled score and improved median SQL vector search latency.";
        var evidence = new VectorIndexRaceResult(queries.Count, topK, recall, exactMs, candidateMs, speed, promote, reason);
        _annReason = reason;
        if (promote)
            _ann = new(scope, identity.StableKey, identity.Dimensions, revision, null, evidence, partitions);
        return new(promote, partitions.Count, topK, recall, speed, reason, "partitioned-exact", partitions.Ranges.Count);
    }
}
