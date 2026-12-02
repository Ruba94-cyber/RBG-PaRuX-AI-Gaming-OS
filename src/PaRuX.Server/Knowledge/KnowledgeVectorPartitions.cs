using System.Globalization;

namespace PaRuX.Server.Knowledge;

/// <summary>Compact bounds for consecutive ranges of authoritative chunk IDs.
/// A range stores an enclosing coordinate box and an enclosing ball. Neither
/// contains document text. Bounds may be loose: in that case search visits
/// every range, never guesses which documents to exclude.</summary>
internal sealed class KnowledgeVectorPartitions
{
    internal const int RowsPerPartition = 1024;
    internal const int MaximumRows = 1_000_000;
    internal const int MaximumDimensions = 2048;
    internal const double MaximumNorm = 4;
    internal sealed record Range(long First, long Last, int Count, float[] Min, float[] Max,
        float[] Anchor, double Radius, double MaxNorm);

    private readonly List<Range> _ranges = new();
    private float[]? _min, _max, _anchor;
    private double _radius, _maxNorm;
    private long _first, _last;
    private int _count;
    private readonly int _dimensions;
    private readonly int _rangeLimit;
    private readonly int _rowsPerPartition;
    internal int Count { get; private set; }
    internal IReadOnlyList<Range> Ranges => _ranges;

    internal KnowledgeVectorPartitions(int dimensions, long budgetBytes, int rowsPerPartition = RowsPerPartition)
    {
        if (dimensions is < 1 or > MaximumDimensions) throw new ArgumentOutOfRangeException(nameof(dimensions));
        if (rowsPerPartition is < 1 or > RowsPerPartition) throw new ArgumentOutOfRangeException(nameof(rowsPerPartition));
        _dimensions = dimensions;
        _rowsPerPartition = rowsPerPartition;
        _rangeLimit = (int)Math.Min((MaximumRows + (long)rowsPerPartition - 1) / rowsPerPartition,
            Math.Max(0, budgetBytes / (12L * dimensions + 512)));
    }

    // Reject malformed, very large or out-of-order vectors instead of
    // publishing a bound that may not describe the complete corpus.
    internal bool Add(long id, ReadOnlySpan<float> vector)
    {
        if (id <= _last || vector.Length != _dimensions || Count >= MaximumRows ||
            (_count == 0 && _ranges.Count >= _rangeLimit)) return false;
        double norm = Norm(vector);
        if (!double.IsFinite(norm) || norm > MaximumNorm) return false;
        if (_count == 0)
        {
            _first = id;
            _anchor = vector.ToArray();
            _min = vector.ToArray();
            _max = vector.ToArray();
        }
        double distance2 = 0;
        for (int i = 0; i < vector.Length; i++)
        {
            _min![i] = Math.Min(_min[i], vector[i]);
            _max![i] = Math.Max(_max[i], vector[i]);
            double delta = (double)vector[i] - _anchor![i];
            distance2 += delta * delta;
        }
        _radius = Math.Max(_radius, Math.Sqrt(distance2));
        _maxNorm = Math.Max(_maxNorm, norm);
        _last = id;
        Count++;
        if (++_count == _rowsPerPartition) Seal();
        return true;
    }

    internal void Seal()
    {
        if (_count == 0) return;
        _ranges.Add(new Range(_first, _last, _count, _min!, _max!, _anchor!, _radius, _maxNorm));
        _min = _max = _anchor = null;
        _count = 0;
        _radius = _maxNorm = 0;
    }

    internal static double Norm(ReadOnlySpan<float> vector)
    {
        double sum = 0;
        foreach (float v in vector) sum += (double)v * v;
        return Math.Sqrt(sum);
    }

    internal static double UpperBound(Range range, ReadOnlySpan<float> query, double queryNorm)
    {
        double box = 0, center = 0;
        for (int i = 0; i < query.Length; i++)
        {
            double q = query[i];
            box += q * (q >= 0 ? range.Max[i] : range.Min[i]);
            center += q * range.Anchor[i];
        }
        double ball = center + queryNorm * range.Radius;
        // KnowledgeIndex.Dot uses single-precision SIMD accumulation. A
        // conservative error allowance covers <=2048 products/additions
        // (gamma_n < 0.00025), plus double-precision bound accumulation.
        // Norms are capped, and a strict inequality is used when pruning.
        double slack = .001 * queryNorm * range.MaxNorm + 1e-8;
        return Math.Min(box, ball) + slack;
    }

    internal IReadOnlyList<(Range Range, double Bound)>? Rank(float[] query)
    {
        if (_count != 0 || query.Length != _dimensions) return null;
        double norm = Norm(query);
        if (!double.IsFinite(norm) || norm > MaximumNorm) return null;
        return _ranges.Select(r => (Range: r, Bound: UpperBound(r, query, norm)))
            .OrderByDescending(x => x.Bound).ThenBy(x => x.Range.First).ToArray();
    }
}
